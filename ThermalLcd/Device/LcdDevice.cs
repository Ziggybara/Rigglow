using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ThermalLcd.Device;

/// <summary>
/// Thermalright USB LCD (0416:5302 "USBDISPLAY") over its HID interface.
/// Protocol: see PROTOCOL.md in the repository root.
/// </summary>
public sealed class LcdDevice : IScreenDevice
{
    public const ushort VendorId = 0x0416, ProductId = 0x5302;
    private static readonly byte[] Magic = [0xDA, 0xDB, 0xDC, 0xDD];
    private const byte CmdDevInfo = 1, CmdPicture = 2, FormatJpeg = 2;

    private readonly FileStream _stream;
    private readonly int _outLen, _inLen;
    private readonly byte[] _report;

    public string DevicePath { get; }
    public byte ScreenType { get; private set; }
    public byte SubMode { get; private set; }
    public string Serial { get; private set; } = "";
    public byte[] LastReply { get; private set; } = [];
    /// <summary>Native panel size; 0x0 when the screen type byte is not one we know.</summary>
    public Size NativeSize { get; private set; }
    public bool ResolutionKnown => NativeSize.Width > 0;

    public string Description => ResolutionKnown
        ? $"{NativeSize.Width}×{NativeSize.Height} (type 0x{ScreenType:X2})"
        : $"unknown screen type 0x{ScreenType:X2}, using fallback size";

    private sealed class JpegFrame(byte[] jpeg, Size size) : ScreenFrame
    {
        public byte[] Jpeg { get; } = jpeg;
        public Size Size { get; } = size;
        public override int Bytes => Jpeg.Length;
    }

    public ScreenFrame Prepare(Bitmap native, FrameOptions options) =>
        new JpegFrame(Rendering.JpegEncoder.Encode(native, options.Quality), native.Size);

    public Task SendAsync(ScreenFrame frame, CancellationToken ct)
    {
        var f = (JpegFrame)frame;
        return SendJpegAsync(f.Jpeg, f.Size.Width, f.Size.Height, ct);
    }

    private LcdDevice(string path, FileStream stream, HidNative.HidpCaps caps)
    {
        DevicePath = path;
        _stream = stream;
        _outLen = caps.OutputReportByteLength;
        _inLen = Math.Max((int)caps.InputReportByteLength, 2);
        _report = new byte[_outLen];
    }

    /// <summary>Screen type byte (from the handshake reply) to panel resolution, as mapped by TRCC.</summary>
    public static Size ResolutionFor(byte type) => type switch
    {
        36 or 37 => new Size(240, 240),
        54 => new Size(360, 360),
        64 => new Size(640, 480),
        72 or 129 => new Size(480, 480),
        >= 100 and <= 102 => new Size(320, 320),
        128 => new Size(1280, 480),
        59 => new Size(640, 172),
        60 => new Size(176, 320),
        _ => Size.Empty,
    };

    public static async Task<LcdDevice> OpenAsync(CancellationToken ct)
    {
        var paths = HidNative.FindDevicePaths(VendorId, ProductId);
        if (paths.Count == 0) throw new IOException("Thermalright LCD (USB 0416:5302) not found");

        Exception? last = null;
        foreach (var path in paths)
        {
            var handle = HidNative.CreateFile(path, HidNative.GenericRead | HidNative.GenericWrite,
                HidNative.FileShareRead | HidNative.FileShareWrite, IntPtr.Zero, HidNative.OpenExisting,
                HidNative.FileFlagOverlapped, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                last = new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the LCD");
                continue;
            }

            var caps = HidNative.GetCaps(handle);
            if (caps.OutputReportByteLength < 65) { handle.Dispose(); continue; }

            var dev = new LcdDevice(path, new FileStream(handle, FileAccess.ReadWrite, 0, isAsync: true), caps);
            try
            {
                await dev.HandshakeAsync(ct);
                return dev;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                last = ex;
                dev.Dispose();
            }
        }
        throw last ?? new IOException("No usable HID interface on the LCD");
    }

    private async Task HandshakeAsync(CancellationToken ct)
    {
        var packet = new byte[512];
        Magic.CopyTo(packet, 0);
        packet[12] = CmdDevInfo;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var buf = new byte[_inLen];

        // Start listening before we ask, so the reply can't be missed.
        var reply = ReadDevInfoReplyAsync(buf, timeout.Token);
        await WritePacketAsync(packet, ct);
        int n;
        try { n = await reply; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The LCD did not answer the handshake");
        }

        // HID byte 0 is the report ID, so the payload starts at offset 1.
        SubMode = buf[5];
        ScreenType = buf[6];
        Serial = n > 21 ? Convert.ToHexString(buf, 21, Math.Min(16, n - 21)) : "";
        LastReply = buf[..n];
        NativeSize = ResolutionFor(ScreenType);
    }

    private async Task<int> ReadDevInfoReplyAsync(byte[] buf, CancellationToken ct)
    {
        while (true)
        {
            int n = await _stream.ReadAsync(buf, ct);
            if (n >= 14 && buf[1] == Magic[0] && buf[2] == Magic[1] && buf[3] == Magic[2] && buf[4] == Magic[3] && buf[13] == CmdDevInfo)
                return n;
        }
    }

    /// <summary>Send one JPEG frame. width/height must be the panel's native size.</summary>
    public Task SendJpegAsync(byte[] jpeg, int width, int height, CancellationToken ct)
    {
        var packet = new byte[20 + jpeg.Length];
        Magic.CopyTo(packet, 0);
        packet[4] = CmdPicture;
        BitConverter.TryWriteBytes(packet.AsSpan(8), (ushort)width);
        BitConverter.TryWriteBytes(packet.AsSpan(10), (ushort)height);
        packet[12] = FormatJpeg;
        BitConverter.TryWriteBytes(packet.AsSpan(16), jpeg.Length);
        jpeg.CopyTo(packet, 20);
        return WritePacketAsync(packet, ct);
    }

    /// <summary>Split a packet into HID output reports (report ID 0 + payload), zero-padding the last one.</summary>
    private async Task WritePacketAsync(byte[] packet, CancellationToken ct)
    {
        int chunk = _outLen - 1;
        for (int off = 0; off < packet.Length; off += chunk)
        {
            Array.Clear(_report);
            int len = Math.Min(chunk, packet.Length - off);
            Buffer.BlockCopy(packet, off, _report, 1, len);
            await _stream.WriteAsync(_report.AsMemory(0, _outLen), ct);
        }
    }

    public void Dispose() => _stream.Dispose();
}
