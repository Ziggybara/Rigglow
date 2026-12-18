using System.IO.Ports;
using ThermalLcd.Sensors;

namespace ThermalLcd.Device;

/// <summary>
/// A 3.5" "values" display, as built into GPU holders: same USB serial chip as the Turing screen (1A86:5722,
/// "USB35INCHIPSV2"), but it draws its own built-in design and only takes numbers. Found by reading its vendor app
/// (GPULCD / LcdMonitor) and testing on the screen:
///
///   20 bytes: the usual 6-byte Turing header with command 169 (x, y, ex in the header are ignored here),
///   then CPU temperature tens, ones; GPU temperature tens, ones; hour tens, ones; minute tens, ones; zeros.
///
/// The bars on the screen follow the two temperatures. Sent once a second, like the vendor app.
/// </summary>
public sealed class ValueScreen : IScreenDevice
{
    private const byte CmdValues = 169;
    private const int IntervalMs = 1000;

    private readonly SerialPort _port;
    private long _lastSent = -IntervalMs; // "long ago" (long.MinValue would overflow in the subtraction)

    public Size NativeSize { get; } = new(320, 480); // the layout is drawn but not used
    public string Description => $"values display (CPU / GPU temperature) on {_port.PortName}";

    private ValueScreen(SerialPort port) => _port = port;

    public static Task<IScreenDevice> OpenAsync(CancellationToken ct) => Task.Run<IScreenDevice>(() =>
    {
        var ports = TuringDevice.FindPorts();
        if (ports.Count == 0) throw new IOException("3.5\" screen (USB 1A86:5722) not found");
        Exception? last = null;
        foreach (var name in ports)
        {
            ct.ThrowIfCancellationRequested();
            var port = new SerialPort(name, 115200) { Handshake = Handshake.None, DtrEnable = true, RtsEnable = true, WriteTimeout = 3000 };
            try
            {
                port.Open();
                return new ValueScreen(port);
            }
            catch (UnauthorizedAccessException)
            {
                port.Dispose();
                last = new IOException($"{name} is in use by another program (close GPULCD / LcdMonitor)");
            }
            catch (Exception ex) { port.Dispose(); last = ex; }
        }
        throw last ?? new IOException("3.5\" screen not usable");
    }, ct);

    private sealed class ValueFrame(byte[] data) : ScreenFrame
    {
        public byte[] Data { get; } = data;
        public override int Bytes => Data.Length;
    }

    /// <summary>Two digits, 0-99 (the screen has room for no more).</summary>
    private static int Temp(string autoKey)
    {
        var v = SensorService.Instance.FindAuto(autoKey)?.Value;
        return v is float f && !float.IsNaN(f) ? Math.Clamp((int)MathF.Round(f), 0, 99) : 0;
    }

    /// <summary>The editor's preview in Values mode: what is being sent, since the screen's own design can't be shown.</summary>
    public static Bitmap RenderPreview(Size canvas)
    {
        int w = Math.Max(16, canvas.Width), h = Math.Max(16, canvas.Height);
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.FromArgb(16, 18, 28));
        float u = Math.Min(w, h) / 320f;
        using var label = new Font("Segoe UI", 16 * u, FontStyle.Bold, GraphicsUnit.Pixel);
        using var big = new Font("Segoe UI", 64 * u, FontStyle.Bold, GraphicsUnit.Pixel);
        using var small = new Font("Segoe UI", 12 * u, GraphicsUnit.Pixel);
        using var dim = new SolidBrush(Color.FromArgb(150, 160, 180));
        using var track = new SolidBrush(Color.FromArgb(40, 44, 60));

        void Block(string name, int temp, float top, Color accent)
        {
            float pad = 24 * u, barH = 12 * u;
            g.DrawString(name, label, dim, pad, top);
            using var b = new SolidBrush(accent);
            g.DrawString($"{temp}°", big, Brushes.White, pad - 6 * u, top + 18 * u);
            float barTop = top + 100 * u, barW = w - 2 * pad;
            g.FillRectangle(track, pad, barTop, barW, barH);
            g.FillRectangle(b, pad, barTop, barW * temp / 99f, barH);
        }

        float blockH = 130 * u, start = (h - 2 * blockH - 60 * u) / 2;
        Block("CPU", Temp("cpu-temp"), start, Color.FromArgb(80, 170, 255));
        Block("GPU", Temp("gpu-temp"), start + blockH, Color.FromArgb(120, 220, 120));
        var note = new RectangleF(24 * u, start + 2 * blockH, w - 48 * u, 60 * u);
        g.DrawString("Values screen: it draws its own design. Rigglow sends it these two temperatures and the time "
                     + "once a second; layouts aren't used. Change this with the \"Screen type\" setting.", small, dim, note);
        return bmp;
    }

    public ScreenFrame? Prepare(Bitmap native, FrameOptions options)
    {
        long now = Environment.TickCount64;
        if (now - _lastSent < IntervalMs) return null;
        _lastSent = now;

        int cpu = Temp("cpu-temp"), gpu = Temp("gpu-temp");
        var time = DateTime.Now;
        var p = new byte[20];
        TuringDevice.Header(p, CmdValues, cpu, gpu, cpu, 0); // header values as the vendor app sends them
        p[6] = (byte)(cpu / 10); p[7] = (byte)(cpu % 10);
        p[8] = (byte)(gpu / 10); p[9] = (byte)(gpu % 10);
        p[10] = (byte)(time.Hour / 10); p[11] = (byte)(time.Hour % 10);
        p[12] = (byte)(time.Minute / 10); p[13] = (byte)(time.Minute % 10);
        return new ValueFrame(p);
    }

    public Task SendAsync(ScreenFrame frame, CancellationToken ct) =>
        Task.Run(() => { var d = ((ValueFrame)frame).Data; _port.Write(d, 0, d.Length); }, ct);

    public void Dispose()
    {
        try { _port.Close(); } catch { /* already gone */ }
        _port.Dispose();
    }
}
