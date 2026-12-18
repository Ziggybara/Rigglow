using System.Drawing.Imaging;
using System.IO.Ports;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ThermalLcd.Device;

/// <summary>
/// Turing Smart Screen 3.5" ("revision A", USB serial 1A86:5722, serial number USB35INCHIPSV2), and the
/// "UsbMonitor" 3.5/5/7" screens that answer the same protocol. Also what LcdMonitor / GPULCD drives.
///
/// Protocol (as documented by the open-source turing-smart-screen-python project): a serial port at 115200 with
/// RTS/CTS. Every command is 6 bytes: four 10-bit numbers (x, y, ex, ey) packed big-endian, then the command byte.
/// DISPLAY_BITMAP (197) is followed by the rectangle's pixels as little-endian RGB565, row by row.
///
/// The link is slow (a full 320×480 frame is 300 KB), so only the parts of the picture that changed are sent.
/// </summary>
public sealed class TuringDevice : IScreenDevice
{
    public const int VendorId = 0x1A86, ProductId = 0x5722;

    private const byte CmdScreenOn = 109, CmdBrightness = 110,
        CmdOrientation = 121, CmdBitmap = 197, CmdHello = 69;

    private const int Tile = 16; // change detection granularity

    private readonly SerialPort _port;
    private ushort[]? _shown;      // what the screen shows now (RGB565), as prepared for sending
    private int _backlight = -1;   // last backlight level sent

    public Size NativeSize { get; }
    public string PortName { get; }
    public string Model { get; }
    public string Description => $"{NativeSize.Width}×{NativeSize.Height} {Model} on {PortName}";

    private TuringDevice(SerialPort port, Size size, string model)
    {
        _port = port;
        PortName = port.PortName;
        NativeSize = size;
        Model = model;
    }

    // ---------- connecting ----------

    public static Task<IScreenDevice> OpenAsync(CancellationToken ct) => Task.Run<IScreenDevice>(() =>
    {
        var ports = FindPorts();
        if (ports.Count == 0) throw new IOException("3.5\" screen (USB 1A86:5722) not found");

        Exception? last = null;
        foreach (var name in ports)
        {
            ct.ThrowIfCancellationRequested();
            var port = new SerialPort(name, 115200)
            {
                // No RTS/CTS: this screen never raises CTS, so flow control would block every write.
                // It's a USB serial link, so nothing is lost without it.
                Handshake = Handshake.None,
                DtrEnable = true,
                RtsEnable = true,
                ReadTimeout = 1000,
                WriteTimeout = 10000,
                WriteBufferSize = 1 << 20,
            };
            try { port.Open(); }
            catch (UnauthorizedAccessException)
            {
                port.Dispose();
                last = new IOException($"{name} is in use by another program (close LcdMonitor / GPULCD)");
                continue;
            }
            catch (Exception ex) { port.Dispose(); last = ex; continue; }

            try
            {
                var (size, model) = Hello(port);
                var dev = new TuringDevice(port, size, model);
                dev.ScreenOn();
                dev.SetOrientationPortrait();
                return dev;
            }
            catch (Exception ex) { port.Dispose(); last = ex; }
        }
        throw last ?? new IOException("3.5\" screen not usable");
    }, ct);

    /// <summary>COM ports of every connected 1A86:5722 device, from the registry (no WMI needed).</summary>
    internal static List<string> FindPorts()
    {
        var present = SerialPort.GetPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        using var usb = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\USB\VID_{VendorId:X4}&PID_{ProductId:X4}");
        if (usb == null) return found;
        foreach (var instance in usb.GetSubKeyNames())
        {
            using var parameters = usb.OpenSubKey($@"{instance}\Device Parameters");
            if (parameters?.GetValue("PortName") is string port && present.Contains(port) && !found.Contains(port))
                found.Add(port);
        }
        return found;
    }

    /// <summary>
    /// Ask the screen what it is. "UsbMonitor" models answer six bytes of 1, 2 or 3 (3.5", 5", 7");
    /// the original Turing 3.5" doesn't answer at all.
    /// </summary>
    private static (Size, string) Hello(SerialPort port)
    {
        port.DiscardInBuffer();
        port.Write([CmdHello, CmdHello, CmdHello, CmdHello, CmdHello, CmdHello], 0, 6);
        var reply = new byte[6];
        int got = 0;
        try
        {
            while (got < 6) got += port.Read(reply, got, 6 - got);
        }
        catch (TimeoutException) { /* no answer: original Turing 3.5" */ }
        port.DiscardInBuffer();

        if (got == 6 && reply.All(b => b == reply[0]))
            switch (reply[0])
            {
                case 1: return (new Size(320, 480), "UsbMonitor 3.5\"");
                case 2: return (new Size(480, 800), "UsbMonitor 5\"");
                case 3: return (new Size(600, 1024), "UsbMonitor 7\"");
            }
        return (new Size(320, 480), "Turing 3.5\"");
    }

    // ---------- commands ----------

    /// <summary>The 6-byte command header: x, y, ex, ey as 10-bit numbers packed big-endian, then the command.</summary>
    internal static void Header(Span<byte> b, byte cmd, int x, int y, int ex, int ey)
    {
        b[0] = (byte)(x >> 2);
        b[1] = (byte)(((x & 3) << 6) + (y >> 4));
        b[2] = (byte)(((y & 15) << 4) + (ex >> 6));
        b[3] = (byte)(((ex & 63) << 2) + (ey >> 8));
        b[4] = (byte)(ey & 255);
        b[5] = cmd;
    }

    private static byte[] Command(byte cmd, int x = 0, int y = 0, int ex = 0, int ey = 0)
    {
        var b = new byte[6];
        Header(b, cmd, x, y, ex, ey);
        return b;
    }

    /// <summary>Portrait, the panel's natural way up. Rotation is done in software like on the other screen.</summary>
    private void SetOrientationPortrait()
    {
        var b = new byte[16];
        Header(b, CmdOrientation, 0, 0, 0, 0);
        b[6] = 100; // portrait
        b[7] = (byte)(NativeSize.Width >> 8);
        b[8] = (byte)NativeSize.Width;
        b[9] = (byte)(NativeSize.Height >> 8);
        b[10] = (byte)NativeSize.Height;
        _port.Write(b, 0, b.Length);
    }

    /// <summary>Wake the panel: whatever ran before (LcdMonitor) may have switched it off when it closed.</summary>
    private void ScreenOn() => _port.Write(Command(CmdScreenOn), 0, 6);

    // ---------- frames ----------

    private sealed class TuringFrame(byte[] data) : ScreenFrame
    {
        public byte[] Data { get; } = data;
        public override int Bytes => Data.Length;
    }

    public ScreenFrame? Prepare(Bitmap native, FrameOptions options)
    {
        int w = NativeSize.Width, h = NativeSize.Height;
        if (native.Width != w || native.Height != h) return null;
        var now = ToRgb565(native);

        using var output = new MemoryStream();
        // The screen's backlight: 0 = brightest, 255 = darkest.
        int backlight = Math.Clamp(options.Backlight, 0, 100);
        if (backlight != _backlight)
        {
            output.Write(Command(CmdBrightness, (int)(255 - backlight / 100.0 * 255)));
            _backlight = backlight;
        }

        var rects = _shown == null ? [new Rectangle(0, 0, w, h)] : ChangedAreas(_shown, now, w, h);
        foreach (var r in rects)
        {
            var header = new byte[6];
            Header(header, CmdBitmap, r.X, r.Y, r.Right - 1, r.Bottom - 1);
            output.Write(header);
            var row = new byte[r.Width * 2];
            for (int y = r.Y; y < r.Bottom; y++)
            {
                MemoryMarshal.AsBytes(now.AsSpan(y * w + r.X, r.Width)).CopyTo(row); // little-endian RGB565
                output.Write(row);
            }
        }
        _shown = now;
        return output.Length == 0 ? null : new TuringFrame(output.ToArray());
    }

    public Task SendAsync(ScreenFrame frame, CancellationToken ct)
    {
        var data = ((TuringFrame)frame).Data;
        return Task.Run(() =>
        {
            // Modest writes so a stop request is noticed between them.
            const int chunk = 16 * 1024;
            for (int off = 0; off < data.Length; off += chunk)
            {
                ct.ThrowIfCancellationRequested();
                _port.Write(data, off, Math.Min(chunk, data.Length - off));
            }
        }, ct);
    }

    private static ushort[] ToRgb565(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        var result = new ushort[w * h];
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[w * 3];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                int o = y * w;
                for (int x = 0, i = 0; x < w; x++, i += 3)
                    result[o + x] = (ushort)(((row[i + 2] >> 3) << 11) | ((row[i + 1] >> 2) << 5) | (row[i] >> 3)); // BGR in memory
            }
        }
        finally { bmp.UnlockBits(data); }
        return result;
    }

    /// <summary>
    /// Rectangles covering every pixel that changed: changed 16×16 tiles are joined into runs along each tile row,
    /// runs with the same span on following rows are stacked, and if most of the screen changed it's one rectangle.
    /// </summary>
    private static List<Rectangle> ChangedAreas(ushort[] before, ushort[] after, int w, int h)
    {
        int cols = (w + Tile - 1) / Tile, rows = (h + Tile - 1) / Tile;
        var changed = new bool[rows, cols];
        int changedTiles = 0;
        for (int ty = 0; ty < rows; ty++)
            for (int tx = 0; tx < cols; tx++)
            {
                int x0 = tx * Tile, y0 = ty * Tile, x1 = Math.Min(w, x0 + Tile), y1 = Math.Min(h, y0 + Tile);
                for (int y = y0; y < y1 && !changed[ty, tx]; y++)
                    if (!before.AsSpan(y * w + x0, x1 - x0).SequenceEqual(after.AsSpan(y * w + x0, x1 - x0)))
                        changed[ty, tx] = true;
                if (changed[ty, tx]) changedTiles++;
            }

        if (changedTiles == 0) return [];
        if (changedTiles > cols * rows * 6 / 10) return [new Rectangle(0, 0, w, h)];

        // Runs per tile row; a gap of one unchanged tile is bridged (cheaper than another command).
        var open = new List<Rectangle>();   // rectangles still growing downwards, in tile units
        var done = new List<Rectangle>();
        for (int ty = 0; ty < rows; ty++)
        {
            var runs = new List<(int From, int To)>();
            for (int tx = 0; tx < cols; tx++)
            {
                if (!changed[ty, tx]) continue;
                if (runs.Count > 0 && tx - runs[^1].To <= 2) runs[^1] = (runs[^1].From, tx);
                else runs.Add((tx, tx));
            }
            var next = new List<Rectangle>();
            foreach (var (from, to) in runs)
            {
                int match = open.FindIndex(r => r.Left == from && r.Right == to + 1 && r.Bottom == ty);
                if (match >= 0)
                {
                    var r = open[match];
                    open.RemoveAt(match);
                    next.Add(r with { Height = r.Height + 1 });
                }
                else next.Add(new Rectangle(from, ty, to - from + 1, 1));
            }
            done.AddRange(open); // anything not continued is finished
            open = next;
        }
        done.AddRange(open);

        return done.Select(r => Rectangle.FromLTRB(r.Left * Tile, r.Top * Tile, Math.Min(w, r.Right * Tile), Math.Min(h, r.Bottom * Tile))).ToList();
    }

    public void Dispose()
    {
        try { _port.Close(); } catch { /* already gone */ }
        _port.Dispose();
    }
}
