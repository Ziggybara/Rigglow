using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ThermalLcd.Device;

/// <summary>
/// The control interface of an NZXT Kraken 2023/2024 (HID, 512-byte reports). Commands are written with the command
/// byte first (the report ID); each answer starts with the command byte + 1 and the same sub-command
/// (10 01 → 11 01, 30 01 → 31 01, 74 01 → 75 01…). Protocol as documented by the open-source liquidctl project.
/// One reader for every answer; one request at a time.
/// </summary>
internal sealed class KrakenHid : IDisposable
{
    public const ushort VendorId = 0x1E71;

    /// <summary>Models with a screen: product id → name and panel size.</summary>
    public static readonly IReadOnlyDictionary<ushort, (string Name, int Lcd)> Models = new Dictionary<ushort, (string, int)>
    {
        [0x3012] = ("Kraken Elite (2024)", 640),
        [0x300C] = ("Kraken Elite (2023)", 640),
        [0x3014] = ("Kraken Plus (2024)", 240),
        [0x300E] = ("Kraken (2023)", 240),
    };

    private readonly FileStream _stream;
    private readonly int _outLen, _inLen;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly System.Threading.Channels.Channel<byte[]> _replies =
        System.Threading.Channels.Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private bool _leadingZero; // write a report-ID 0 byte before the command (if the device turns out to want it)

    public ushort ProductId { get; }
    public string Name => Models[ProductId].Name;
    public int LcdSize => Models[ProductId].Lcd;
    public bool Closed { get; private set; }

    private KrakenHid(FileStream stream, HidNative.HidpCaps caps, ushort pid)
    {
        _stream = stream;
        _outLen = caps.OutputReportByteLength;
        _inLen = caps.InputReportByteLength;
        ProductId = pid;
        _ = Task.Run(ReadLoop);
    }

    public static KrakenHid Open()
    {
        Exception? last = null;
        foreach (var pid in Models.Keys)
            foreach (var path in HidNative.FindDevicePaths(VendorId, pid))
            {
                var handle = HidNative.CreateFile(path, HidNative.GenericRead | HidNative.GenericWrite,
                    HidNative.FileShareRead | HidNative.FileShareWrite, IntPtr.Zero, HidNative.OpenExisting, HidNative.FileFlagOverlapped, IntPtr.Zero);
                if (handle.IsInvalid) { last = new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the Kraken"); continue; }
                var caps = HidNative.GetCaps(handle);
                if (caps.OutputReportByteLength < 64) { handle.Dispose(); continue; }
                return new KrakenHid(new FileStream(handle, FileAccess.ReadWrite, 0, isAsync: true), caps, pid);
            }
        throw last ?? new IOException("No NZXT Kraken with a screen found");
    }

    private async Task ReadLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var buf = new byte[_inLen];
                int n = await _stream.ReadAsync(buf, _cts.Token);
                if (n <= 0) break;
                _replies.Writer.TryWrite(buf);
            }
        }
        catch { /* closed or unplugged */ }
        finally { Closed = true; _replies.Writer.TryComplete(); }
    }

    private async Task WriteRawAsync(byte[] command, CancellationToken ct)
    {
        var report = new byte[_outLen];
        if (_leadingZero) command.CopyTo(report, 1);
        else command.CopyTo(report, 0);
        try { await _stream.WriteAsync(report, ct); }
        catch (IOException) when (!_leadingZero)
        {
            // Windows rejects a report ID the device doesn't declare: then it wants ID 0 first.
            _leadingZero = true;
            await WriteRawAsync(command, ct);
        }
    }

    /// <summary>Send a command that has no answer.</summary>
    public async Task SendAsync(byte[] command, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try { await WriteRawAsync(command, ct); }
        finally { _lock.Release(); }
    }

    /// <summary>Send a command and return its answer (the next report starting with command+1, sub-command).</summary>
    public async Task<byte[]> RequestAsync(byte[] command, CancellationToken ct, int timeoutMs = 2000)
    {
        await _lock.WaitAsync(ct);
        try
        {
            while (_replies.Reader.TryRead(out _)) { } // drop unsolicited status reports
            await WriteRawAsync(command, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutMs);
            int off = _leadingZero ? 1 : 0;
            while (true)
            {
                byte[] r;
                try { r = await _replies.Reader.ReadAsync(timeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"The Kraken didn't answer {command[0]:X2} {command[1]:X2} (is NZXT CAM running?)");
                }
                if (r.Length > off + 1 && r[off] == (byte)(command[0] + 1) && r[off + 1] == command[1])
                    return off == 0 ? r : r[1..];
            }
        }
        catch (System.Threading.Channels.ChannelClosedException) { throw new IOException("The Kraken was disconnected"); }
        finally { _lock.Release(); }
    }

    public void Dispose()
    {
        Closed = true;
        _cts.Cancel();
        _stream.Dispose();
    }
}
