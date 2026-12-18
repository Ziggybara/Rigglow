using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ThermalLcd.Device;

/// <summary>
/// The round screen of an NZXT Kraken Elite (640×640) or Kraken (240×240).
///
/// The screen shows pictures from the Kraken's own memory ("buckets"). Each frame is uploaded as raw pixels
/// (R, G, B, 0) over the USB data interface into one bucket while the other is on show, then the screen is switched
/// to it: frames appear whole, never half-drawn. Protocol as documented by the open-source liquidctl project.
/// Frames that didn't change aren't sent again (an upload is 1.6 MB).
/// </summary>
public sealed class KrakenScreen : IScreenDevice
{
    private const int DataInterface = 0, BulkOutPipe = 0x02;
    private static readonly byte[] Magic = [0x12, 0xFA, 0x01, 0xE8, 0xAB, 0xCD, 0xEF, 0x98, 0x76, 0x54, 0x32, 0x10];

    private readonly KrakenHid _hid;
    private readonly WinUsbPipe _bulk;
    private readonly int _frameKb;
    private byte[]? _shown;
    private int _bucket;          // the one on show now
    private int _brightness = -1;

    public Size NativeSize { get; }
    public string Description => $"{NativeSize.Width}×{NativeSize.Height} {_hid.Name}";

    private KrakenScreen(KrakenHid hid, WinUsbPipe bulk)
    {
        _hid = hid;
        _bulk = bulk;
        NativeSize = new Size(hid.LcdSize, hid.LcdSize);
        _frameKb = (int)Math.Ceiling((20 + hid.LcdSize * hid.LcdSize * 4) / 1024.0);
    }

    public static async Task<IScreenDevice> OpenAsync(CancellationToken ct)
    {
        var hid = await KrakenService.Instance.ConnectionAsync(ct);
        var bulk = WinUsbPipe.Open(KrakenHid.VendorId, hid.ProductId, DataInterface, BulkOutPipe);
        var screen = new KrakenScreen(hid, bulk);
        try
        {
            await screen.PrepareBucketsAsync(ct);
            return screen;
        }
        catch { screen.Dispose(); throw; }
    }

    /// <summary>Start from a clean memory: show the liquid temperature meanwhile, delete every stored picture.</summary>
    private async Task PrepareBucketsAsync(CancellationToken ct)
    {
        await _hid.RequestAsync([0x36, 0x03], ct);
        await _hid.RequestAsync([0x38, 0x01, 0x02, 0x00], ct); // built-in liquid temperature screen
        for (byte i = 0; i < 16; i++) await _hid.RequestAsync([0x32, 0x02, i], ct);
        _bucket = 1; // so the first frame goes into bucket 0
    }

    private sealed class KrakenFrame(byte[] pixels, int brightness) : ScreenFrame
    {
        public byte[] Pixels { get; } = pixels;
        public int Brightness { get; } = brightness;
        public override int Bytes => Pixels.Length;
    }

    public ScreenFrame? Prepare(Bitmap native, FrameOptions options)
    {
        int w = NativeSize.Width, h = NativeSize.Height;
        if (native.Width != w || native.Height != h) return null;
        var pixels = new byte[w * h * 4];
        var data = native.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var row = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                for (int x = 0, i = y * w * 4; x < w * 4; x += 4, i += 4)
                {
                    pixels[i] = row[x + 2];     // R   (memory order is B, G, R, x)
                    pixels[i + 1] = row[x + 1]; // G
                    pixels[i + 2] = row[x];     // B
                }
            }
        }
        finally { native.UnlockBits(data); }

        int brightness = Math.Clamp(options.Backlight, 0, 100);
        if (_shown != null && brightness == _brightness && pixels.AsSpan().SequenceEqual(_shown)) return null;
        // A picture takes about a third of a second to upload, and the Kraken ignores lighting updates meanwhile:
        // at most one every 2 seconds keeps the ring and fans smooth. (Skipped changes are sent on a later frame.)
        if (_shown != null && brightness == _brightness && Environment.TickCount64 - _lastUpload < MinUploadMs) return null;
        _shown = pixels;
        return new KrakenFrame(pixels, brightness);
    }

    public async Task SendAsync(ScreenFrame frame, CancellationToken ct)
    {
        var f = (KrakenFrame)frame;
        if (f.Brightness != _brightness)
        {
            await _hid.SendAsync([0x30, 0x02, 0x01, (byte)f.Brightness, 0x00, 0x00, 0x01, 0x00], ct);
            _brightness = f.Brightness;
        }
        if (ReferenceEquals(f.Pixels, _sentPixels)) return; // only the brightness changed

        // Into the bucket that isn't on show: bucket 0 at the start of memory, bucket 1 right after it.
        byte next = (byte)(1 - _bucket);
        int start = next * _frameKb;
        await _hid.RequestAsync([0x32, 0x02, next], ct); // delete what was there
        var setup = await _hid.RequestAsync([0x32, 0x01, next, (byte)(next + 1), (byte)start, (byte)(start >> 8),
                                             (byte)_frameKb, (byte)(_frameKb >> 8), 0x01], ct);
        if (setup[14] != 1) throw new IOException("The Kraken refused the picture memory");
        await _hid.RequestAsync([0x36, 0x01, next], ct);

        var header = new byte[20];
        Magic.CopyTo(header, 0);
        header[12] = 0x02; // raw picture
        BitConverter.TryWriteBytes(header.AsSpan(16), f.Pixels.Length);
        await Task.Run(() => _bulk.Write(header, header.Length), ct);
        // In pieces of 64 KB (about 15 ms each), with any waiting lighting update sent in between.
        for (int at = 0; at < f.Pixels.Length; at += ChunkBytes)
        {
            int len = Math.Min(ChunkBytes, f.Pixels.Length - at);
            await Task.Run(() => _bulk.Write(f.Pixels, at, len), ct);
            await KrakenService.Instance.SendPendingLedsAsync(_hid);
        }
        await _hid.SendAsync([0x36, 0x02], ct);

        var shown = await _hid.RequestAsync([0x38, 0x01, 0x04, next], ct);
        if (shown[14] != 1) throw new IOException("The Kraken didn't switch to the new picture");
        _bucket = next;
        _sentPixels = f.Pixels;
        _lastUpload = Environment.TickCount64;
    }

    private byte[]? _sentPixels;


    private const int MinUploadMs = 2000;
    private const int ChunkBytes = 64 * 1024;
    private long _lastUpload;

    public void Dispose()
    {
        _bulk.Dispose();
        // Leave the Kraken showing its liquid temperature rather than a frozen picture.
        try { _hid.RequestAsync([0x38, 0x01, 0x02, 0x00], CancellationToken.None, 1000).Wait(1500); } catch { /* gone */ }
    }
}
