using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace ThermalLcd.Lighting;

public sealed record RgbZone(int Index, string Name, int LedsMin, int LedsMax, int LedsCount)
{
    public bool Resizable => LedsMax > LedsMin;
}

public sealed record RgbDevice(int Index, string Name, IReadOnlyList<string> Modes, int ActiveMode, IReadOnlyList<RgbZone> Zones)
{
    /// <summary>Every LED's colour as OpenRGB last set it, zone after zone.</summary>
    public IReadOnlyList<Color> Colors { get; init; } = [];
    public override string ToString() => Name;
}

/// <summary>
/// Client for the OpenRGB SDK server (TCP, default port 6742). Every packet is a 16-byte header
/// ("ORGB", device index, packet id, payload size; little-endian) and a payload.
/// Speaks protocol version 3: modes carry brightness, zones have no segments, and the server sends no acks.
/// </summary>
public sealed class OpenRgbClient : IDisposable
{
    private const uint Version = 3;
    private const uint RequestControllerCount = 0, RequestControllerData = 1, RequestProtocolVersion = 40,
        SetClientName = 50, DeviceListUpdated = 100, ResizeZoneId = 1000, UpdateZoneLedsId = 1051,
        SetCustomModeId = 1100;

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly object _writeLock = new();
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly Channel<(uint Id, byte[] Data)> _replies = Channel.CreateUnbounded<(uint, byte[])>();
    private readonly CancellationTokenSource _cts = new();

    /// <summary>Devices were added or removed (or OpenRGB finished detecting): fetch the list again.</summary>
    public event Action? DevicesChanged;

    /// <summary>The connection dropped.</summary>
    public bool Closed { get; private set; }

    private OpenRgbClient(TcpClient tcp)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        _stream = tcp.GetStream();
        _ = Task.Run(ReadLoop);
    }

    public static async Task<OpenRgbClient> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(2000);
            await tcp.ConnectAsync(host, port, timeout.Token);
        }
        catch { tcp.Dispose(); throw; }

        var client = new OpenRgbClient(tcp);
        try
        {
            var reply = await client.RequestAsync(0, RequestProtocolVersion, U32(Version), ct);
            if (reply.Length < 4) throw new IOException("OpenRGB didn't say which protocol it speaks");
            client.Send(0, SetClientName, Encoding.UTF8.GetBytes("Rigglow\0"));
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    // ---------- requests ----------

    public async Task<int> CountAsync(CancellationToken ct)
    {
        var data = await RequestAsync(0, RequestControllerCount, [], ct);
        return (int)BinaryPrimitives.ReadUInt32LittleEndian(data);
    }

    public async Task<RgbDevice> DeviceAsync(int index, CancellationToken ct) =>
        ParseDevice(index, await RequestAsync((uint)index, RequestControllerData, U32(Version), ct));

    public async Task<List<RgbDevice>> DevicesAsync(CancellationToken ct)
    {
        int n = await CountAsync(ct);
        var list = new List<RgbDevice>(n);
        for (int i = 0; i < n; i++) list.Add(await DeviceAsync(i, ct));
        return list;
    }

    /// <summary>Put the device in its direct ("custom") mode so colours sent to it show straight away.</summary>
    public void SetCustomMode(int device) => Send((uint)device, SetCustomModeId, []);

    /// <summary>Set how many LEDs an addressable header drives (only for resizable zones).</summary>
    public void ResizeZone(int device, int zone, int size)
    {
        var p = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(p, zone);
        BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(4), size);
        Send((uint)device, ResizeZoneId, p);
    }

    public void UpdateZoneLeds(int device, int zone, ReadOnlySpan<Color> colors)
    {
        int size = 4 + 4 + 2 + 4 * colors.Length;
        var p = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(p, (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), (uint)zone);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(8), (ushort)colors.Length);
        for (int i = 0; i < colors.Length; i++) // RGBA, A unused
        {
            p[10 + i * 4] = colors[i].R;
            p[11 + i * 4] = colors[i].G;
            p[12 + i * 4] = colors[i].B;
        }
        Send((uint)device, UpdateZoneLedsId, p);
    }


    // ---------- wire ----------

    private static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }

    private void Send(uint device, uint id, byte[] payload)
    {
        var packet = new byte[16 + payload.Length];
        "ORGB"u8.CopyTo(packet);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), device);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), id);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), (uint)payload.Length);
        payload.CopyTo(packet, 16);
        lock (_writeLock)
        {
            if (Closed) throw new IOException("Connection to OpenRGB closed");
            _stream.Write(packet);
        }
    }

    /// <summary>One request at a time; the reply is the next packet with the same id.</summary>
    private async Task<byte[]> RequestAsync(uint device, uint id, byte[] payload, CancellationToken ct)
    {
        await _requestLock.WaitAsync(ct);
        try
        {
            while (_replies.Reader.TryRead(out _)) { } // drop anything stale
            Send(device, id, payload);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(5000);
            while (true)
            {
                var (rid, data) = await _replies.Reader.ReadAsync(timeout.Token);
                if (rid == id) return data;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("OpenRGB didn't answer");
        }
        catch (ChannelClosedException)
        {
            throw new IOException("Connection to OpenRGB closed");
        }
        finally { _requestLock.Release(); }
    }

    private async Task ReadLoop()
    {
        var header = new byte[16];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _stream.ReadExactlyAsync(header, _cts.Token);
                if (!header.AsSpan(0, 4).SequenceEqual("ORGB"u8)) throw new IOException("Bad packet from OpenRGB");
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
                if (size > 64 << 20) throw new IOException("Oversized packet from OpenRGB");
                var data = new byte[size];
                await _stream.ReadExactlyAsync(data, _cts.Token);
                if (id == DeviceListUpdated) DevicesChanged?.Invoke();
                else _replies.Writer.TryWrite((id, data));
            }
        }
        catch { /* closed or broken */ }
        finally
        {
            Closed = true;
            _replies.Writer.TryComplete();
        }
    }

    // ---------- controller description (protocol 3) ----------

    private ref struct Cursor(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _d = data;
        private int _p;

        public uint U32() { var v = BinaryPrimitives.ReadUInt32LittleEndian(_d[_p..]); _p += 4; return v; }
        public int I32() => (int)U32();
        public ushort U16() { var v = BinaryPrimitives.ReadUInt16LittleEndian(_d[_p..]); _p += 2; return v; }
        public void Skip(int n) => _p += n;

        public string Str()
        {
            int len = U16();
            var s = Encoding.UTF8.GetString(_d.Slice(_p, len)).TrimEnd('\0');
            _p += len;
            return s;
        }
    }

    internal static RgbDevice ParseDevice(int index, byte[] data)
    {
        var c = new Cursor(data);
        c.U32(); // total size
        c.I32(); // type
        string name = c.Str();
        for (int i = 0; i < 5; i++) c.Str(); // vendor, description, version, serial, location

        int modeCount = c.U16();
        int activeMode = c.I32();
        var modes = new List<string>(modeCount);
        for (int m = 0; m < modeCount; m++)
        {
            modes.Add(c.Str());
            c.Skip(4 * 12); // value, flags, speed min/max, brightness min/max, colours min/max, speed, brightness, direction, colour mode
            c.Skip(4 * c.U16()); // mode colours
        }

        int zoneCount = c.U16();
        var zones = new List<RgbZone>(zoneCount);
        for (int z = 0; z < zoneCount; z++)
        {
            string zname = c.Str();
            c.I32(); // type
            int min = c.I32(), max = c.I32(), count = c.I32();
            c.Skip(c.U16()); // matrix map
            zones.Add(new RgbZone(z, zname, min, max, count));
        }
        int ledCount = c.U16();
        for (int l = 0; l < ledCount; l++) { c.Str(); c.U32(); }
        int colorCount = c.U16();
        var colors = new Color[colorCount];
        for (int i = 0; i < colorCount; i++)
        {
            uint v = c.U32();
            colors[i] = Color.FromArgb((int)(v & 0xFF), (int)(v >> 8 & 0xFF), (int)(v >> 16 & 0xFF));
        }
        return new RgbDevice(index, name, modes, activeMode, zones) { Colors = colors };
    }

    public void Dispose()
    {
        Closed = true;
        _cts.Cancel();
        try { _tcp.Close(); } catch { /* already gone */ }
        _tcp.Dispose();
    }
}
