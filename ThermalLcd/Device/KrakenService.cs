namespace ThermalLcd.Device;

/// <summary>What the Kraken reports.</summary>
public sealed record KrakenStatus(float Liquid, int PumpRpm, int PumpDuty, int FanRpm, int FanDuty);

/// <summary>
/// Keeps a connection to the Kraken's control interface: reads liquid temperature and pump/fan speeds once a
/// second, and writes the pump and fan curves (the Kraken keeps them in its own memory while the PC has power, so
/// cooling carries on even when ThermalLcd isn't running). The screen (<see cref="KrakenScreen"/>) shares the connection.
/// </summary>
public sealed class KrakenService
{
    public static KrakenService Instance { get; } = new();

    private readonly object _gate = new();
    private Task? _loop;
    private KrakenHid? _hid;
    private volatile bool _curvesDirty = true;

    // Lighting: the newest colours per RGB channel, sent by their own loop (latest wins, nothing piles up).
    private readonly Color[]?[] _pendingLeds = new Color[]?[4];
    private readonly byte[]?[] _pendingEffect = new byte[]?[4]; // a built-in effect to start (instead of colours)
    private readonly SemaphoreSlim _ledsWaiting = new(0, 1);
    private long _lastLeds;

    /// <summary>LEDs on each RGB channel (ring, fans…), from what the Kraken reports is plugged in. Empty until connected.</summary>
    public IReadOnlyList<int> RgbChannelLeds { get; private set; } = [];

    /// <summary>The RGB channels were (re)detected, or the Kraken went away.</summary>
    public event Action? RgbChanged;

    public CoolingConfig Config { get; } = CoolingConfig.Load();
    public KrakenStatus? Latest { get; private set; }
    public string State { get; private set; } = "Not started";
    public string ModelName => _hid?.Name ?? "Kraken";

    public event Action? Updated;

    public void Start()
    {
        lock (_gate) _loop ??= Task.Run(RunAsync);
    }

    /// <summary>Curves changed: save them and send them to the Kraken.</summary>
    public void ApplyCurves()
    {
        try { Config.Save(); } catch { /* sent anyway; saved on the next change */ }
        _curvesDirty = true;
    }

    /// <summary>The open connection, for the screen; waits up to a few seconds for one.</summary>
    internal async Task<KrakenHid> ConnectionAsync(CancellationToken ct)
    {
        Start();
        for (int i = 0; i < 50; i++)
        {
            if (_hid is { Closed: false } h) return h;
            await Task.Delay(100, ct);
        }
        throw new IOException(State.StartsWith("Kraken") ? State : "Kraken not connected: " + State);
    }

    private async Task RunAsync()
    {
        while (true)
        {
            try
            {
                using var hid = KrakenHid.Open();
                await InitializeAsync(hid);
                _hid = hid;
                _curvesDirty = true;
                await DetectRgbAsync(hid);
                _ = Task.Run(() => LightingLoopAsync(hid));
                SetState($"{hid.Name} connected");
                while (!hid.Closed)
                {
                    if (Config.Enabled)
                    {
                        bool force = _curvesDirty;
                        _curvesDirty = false;
                        await SendCurvesAsync(hid, force);
                    }
                    await ReadStatusAsync(hid);
                    await Task.Delay(1000);
                }
                throw new IOException("disconnected");
            }
            catch (Exception ex)
            {
                _hid = null;
                Latest = null;
                if (RgbChannelLeds.Count > 0) { RgbChannelLeds = []; RgbChanged?.Invoke(); }
                SetState("Kraken: " + ex.Message);
            }
            await Task.Delay(5000);
        }
    }

    private async Task InitializeAsync(KrakenHid hid)
    {
        using var t = new CancellationTokenSource(5000);
        await hid.SendAsync([0x70, 0x02, 0x01, 0xB8, 0x01], t.Token); // status report interval
        await hid.SendAsync([0x70, 0x01], t.Token);
        await hid.RequestAsync([0x10, 0x01], t.Token); // firmware query: confirms the Kraken answers
    }

    private async Task ReadStatusAsync(KrakenHid hid)
    {
        using var t = new CancellationTokenSource(3000);
        var m = await hid.RequestAsync([0x74, 0x01], t.Token);
        if (m[15] == 0xFF && m[16] == 0xFF) return; // firmware glitch: no reading this time
        Latest = new KrakenStatus(m[15] + m[16] / 10f, m[18] << 8 | m[17], m[19], m[24] << 8 | m[23], m[25]);
        Updated?.Invoke();
    }

    private const int PumpMin = 20;
    private readonly byte[]?[] _sentTables = new byte[]?[2];
    private readonly double[] _chipDuty = [-1, -1]; // smoothed CPU/GPU-based duty per channel (pump, fans); -1 = not following

    /// <summary>The temperature a curve follows right now (liquid, or CPU/GPU from the sensors), if known.</summary>
    public float? SourceTemp(CurveSource source)
    {
        float? Read(string key) => Sensors.SensorService.Instance.FindAuto(key)?.Value is float v && v > 0 ? v : null;
        return source switch
        {
            CurveSource.Cpu => Read("cpu-temp"),
            CurveSource.Gpu => Read("gpu-temp"),
            CurveSource.Hottest => Read("cpu-temp") is { } c ? Math.Max(c, Read("gpu-temp") ?? 0) : Read("gpu-temp"),
            _ => Latest?.Liquid,
        };
    }

    /// <summary>
    /// The duty a CPU/GPU curve asks for now, smoothed: up quickly (half the gap each second), down slowly
    /// (1.5 % a second), so short spikes don't make the fans surge. 0 when the curve follows the liquid, or the
    /// temperature isn't available (then the liquid curve alone applies).
    /// </summary>
    private int ChipDuty(int channel, CurveSource source, IReadOnlyList<CurvePoint> points, int min)
    {
        if (source == CurveSource.Liquid || SourceTemp(source) is not { } temp) { _chipDuty[channel] = -1; return 0; }
        double target = Math.Clamp(CoolingConfig.Duty(points, temp), min, 100);
        double cur = _chipDuty[channel];
        if (cur < 0) cur = target;
        else if (target > cur) cur = Math.Min(target, cur + Math.Max(1, (target - cur) * 0.5));
        else cur = Math.Max(target, cur - 1.5);
        _chipDuty[channel] = cur;
        return (int)Math.Round(cur);
    }

    /// <summary>
    /// 72 &lt;channel&gt; then a duty for every degree of liquid temperature from 20 to 59 °C. Pump 20-100 %, fans 0-100 %.
    /// A curve that follows the CPU/GPU is sent as the liquid curve raised to at least the CPU/GPU duty: the Kraken runs
    /// that by itself, so if the app stops it still speeds up with the liquid. Only sent when it changes.
    /// </summary>
    private async Task SendCurvesAsync(KrakenHid hid, bool force)
    {
        var pump = CoolingConfig.Table(Config.Pump, PumpMin);
        var fan = CoolingConfig.Table(Config.Fan, 0);
        Raise(pump, ChipDuty(0, Config.PumpSource, Config.PumpChip, PumpMin));
        Raise(fan, ChipDuty(1, Config.FanSource, Config.FanChip, 0));
        using var t = new CancellationTokenSource(3000);
        if (force || _sentTables[0] is not { } p0 || !p0.AsSpan().SequenceEqual(pump))
        {
            await hid.SendAsync([0x72, 0x01, 0x01, 0x00, .. pump], t.Token);
            _sentTables[0] = pump;
        }
        if (force || _sentTables[1] is not { } f0 || !f0.AsSpan().SequenceEqual(fan))
        {
            await hid.SendAsync([0x72, 0x02, 0x01, 0x01, .. fan], t.Token);
            _sentTables[1] = fan;
        }

        static void Raise(byte[] table, int duty)
        {
            for (int i = 0; i < table.Length; i++) table[i] = (byte)Math.Max(table[i], duty);
        }
    }

    /// <summary>
    /// On exit: give the Kraken back the plain liquid curves, so it doesn't keep a CPU/GPU-based speed that nothing
    /// updates any more. Waits a moment at most.
    /// </summary>
    public void RestoreLiquidCurves()
    {
        if (!Config.Enabled || _hid is not { Closed: false } hid) return;
        if (Config.PumpSource == CurveSource.Liquid && Config.FanSource == CurveSource.Liquid) return;
        try
        {
            Task.Run(async () =>
            {
                using var t = new CancellationTokenSource(1500);
                await hid.SendAsync([0x72, 0x01, 0x01, 0x00, .. CoolingConfig.Table(Config.Pump, PumpMin)], t.Token);
                await hid.SendAsync([0x72, 0x02, 0x01, 0x01, .. CoolingConfig.Table(Config.Fan, 0)], t.Token);
            }).Wait(2000);
        }
        catch { /* closing anyway */ }
    }

    // ---------- lighting ----------

    /// <summary>LEDs in each NZXT accessory (as reported by the Kraken; table as in OpenRGB's NZXT Hue 2 driver).</summary>
    private static int AccessoryLeds(byte id) => id switch
    {
        0x01 => 10, 0x02 => 8, 0x04 => 10, 0x05 => 8, 0x06 => 6, 0x08 => 14, 0x09 => 15, 0x0A => 10, 0x0B => 8, 0x0C => 8,
        0x10 => 8, 0x11 => 1, 0x13 => 18, 0x14 => 18, 0x15 => 20, 0x16 => 20, 0x17 => 8, 0x18 => 8, 0x19 => 8,
        0x1C => 16, 0x1D => 24, 0x1E => 24, 0x1F => 24, 0x2A => 24,
        _ => 0,
    };

    /// <summary>20 03 → 21 03: [14] channel count, then 6 accessory ids per channel from [15].</summary>
    private async Task DetectRgbAsync(KrakenHid hid)
    {
        var leds = new List<int>();
        try
        {
            using var t = new CancellationTokenSource(3000);
            var r = await hid.RequestAsync([0x20, 0x03], t.Token);
            for (int ch = 0; ch < Math.Min((int)r[14], _pendingLeds.Length); ch++)
                leds.Add(Math.Min(40, Enumerable.Range(0, 6).Sum(i => AccessoryLeds(r[15 + ch * 6 + i]))));
        }
        catch (TimeoutException) { /* no RGB info: lighting just isn't offered */ }
        RgbChannelLeds = leds;
        RgbChanged?.Invoke();
    }

    /// <summary>Show these colours on an RGB channel (0 = first). Only the newest call per channel is sent.</summary>
    public void SetLeds(int channel, Color[] colors)
    {
        if (channel < 0 || channel >= _pendingLeds.Length) return;
        Volatile.Write(ref _pendingEffect[channel], null);
        Volatile.Write(ref _pendingLeds[channel], colors);
        Wake();
    }

    private void Wake()
    {
        if (_ledsWaiting.CurrentCount == 0) try { _ledsWaiting.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>
    /// Let the Kraken animate one of its built-in effects on an RGB channel (sent once; it runs on its own).
    /// <paramref name="speed"/> 0 slowest … 4 fastest. Up to 8 colours, for the effects that use them.
    /// Packet as in OpenRGB's NZXT Hue 2 driver (2023 protocol): 2A 04, channel twice, mode, speed (2 bytes), colours
    /// (G R B), then direction, colour count, mode modifier, 08, mode size at 0x37-0x3B.
    /// </summary>
    public void SetEffect(int channel, Lighting.LightEffect effect, int speed, bool backward, Color[] colors)
    {
        if (channel < 0 || channel >= _pendingEffect.Length) return;
        byte[][] rainbow = [[0x5E, 0x01], [0x2C, 0x01], [0xFA, 0x00], [0x96, 0x00], [0x50, 0x00]];
        byte[][] fading = [[0x50, 0x00], [0x3C, 0x00], [0x28, 0x00], [0x14, 0x00], [0x0A, 0x00]];
        byte[][] breathing = [[0x28, 0x00], [0x1E, 0x00], [0x14, 0x00], [0x0A, 0x00], [0x04, 0x00]];
        byte[][] pulsing = [[0x19, 0x00], [0x14, 0x00], [0x0F, 0x00], [0x07, 0x00], [0x04, 0x00]];
        byte[][] alternating = [[0x40, 0x06], [0x14, 0x05], [0xE8, 0x03], [0x20, 0x03], [0x58, 0x02]];
        byte[][]? fixedSpeed = null;
        (byte mode, byte[][]? speeds, byte modifier, int maxColors) = effect switch
        {
            Lighting.LightEffect.KrakenSpectrum => ((byte)0x02, rainbow, (byte)0, 0),
            Lighting.LightEffect.KrakenRainbowFlow => ((byte)0x0B, rainbow, (byte)0, 0),
            Lighting.LightEffect.KrakenSuperRainbow => ((byte)0x0C, rainbow, (byte)0, 0),
            Lighting.LightEffect.KrakenRainbowPulse => ((byte)0x0D, rainbow, (byte)0, 0),
            Lighting.LightEffect.KrakenFading => ((byte)0x01, fading, (byte)0x08, 8),
            Lighting.LightEffect.KrakenBreathing => ((byte)0x07, breathing, (byte)0x08, 8),
            Lighting.LightEffect.KrakenPulse => ((byte)0x06, pulsing, (byte)0x08, 8),
            Lighting.LightEffect.KrakenMarquee => ((byte)0x03, rainbow, (byte)0, 1),
            Lighting.LightEffect.KrakenCoverMarquee => ((byte)0x04, rainbow, (byte)0, 8),
            Lighting.LightEffect.KrakenAlternating => ((byte)0x05, alternating, (byte)0, 2),
            Lighting.LightEffect.KrakenCandle => ((byte)0x08, fixedSpeed, (byte)0, 1),
            Lighting.LightEffect.KrakenStarryNight => ((byte)0x09, pulsing, (byte)0, 1),
            _ => ((byte)0x00, fixedSpeed, (byte)0, 1),
        };
        var p = new byte[64];
        byte mask = (byte)(1 << channel);
        p[0] = 0x2A; p[1] = 0x04; p[2] = mask; p[3] = mask; p[4] = mode;
        var sp = speeds?[Math.Clamp(speed, 0, 4)] ?? [0x32, 0x00];
        p[5] = sp[0]; p[6] = sp[1];
        int count = Math.Min(colors.Length, maxColors);
        for (int i = 0; i < count; i++)
        {
            p[7 + i * 3] = colors[i].G; p[8 + i * 3] = colors[i].R; p[9 + i * 3] = colors[i].B;
        }
        p[0x37] = (byte)(backward ? 0x02 : 0x00);
        p[0x38] = (byte)count;
        p[0x39] = modifier;
        p[0x3A] = 0x08;
        p[0x3B] = 0x03;
        Volatile.Write(ref _pendingLeds[channel], null);
        Volatile.Write(ref _pendingEffect[channel], p);
        Wake();
    }

    private async Task LightingLoopAsync(KrakenHid hid)
    {
        while (!hid.Closed)
        {
            if (!await _ledsWaiting.WaitAsync(1000)) continue;
            // The lighting engine sends frames on a steady clock; this only guards against bursts.
            var since = Environment.TickCount64 - _lastLeds;
            if (since < 12) await Task.Delay((int)(12 - since));
            await SendPendingLedsAsync(hid);
        }
    }

    /// <summary>
    /// Send the newest colours waiting for each channel, if any. Also called by the screen between pieces of a picture
    /// upload: the Kraken takes no lighting updates while a picture is coming in, so uploads are cut up and the lights
    /// slip in between.
    /// </summary>
    internal async Task SendPendingLedsAsync(KrakenHid hid)
    {
        for (int ch = 0; ch < _pendingLeds.Length; ch++)
        {
            if (Interlocked.Exchange(ref _pendingEffect[ch], null) is { } effect)
            {
                try { using var t = new CancellationTokenSource(2000); await hid.SendAsync(effect, t.Token); }
                catch { if (hid.Closed) return; }
            }
            var colors = Interlocked.Exchange(ref _pendingLeds[ch], null);
            if (colors == null) continue;
            _lastLeds = Environment.TickCount64;
            try { await SendChannelAsync(hid, ch, colors); }
            catch { if (hid.Closed) return; }
        }
    }
    /// <summary>
    /// 26 14 &lt;channel&gt; &lt;channel&gt; then G R B per LED: NZXT CAM's live-colour command, one packet, no apply step.
    /// (The Hue 2 "22 10 / 22 A0" commands OpenRGB uses are throttled by the Kraken's firmware to about one update
    /// every half-second and the rest are dropped, so effects froze. Found by others capturing CAM's USB traffic.)
    /// </summary>
    private static async Task SendChannelAsync(KrakenHid hid, int channel, Color[] colors)
    {
        using var t = new CancellationTokenSource(2000);
        byte mask = (byte)(1 << channel);
        int n = Math.Min(colors.Length, 40);
        var packet = new byte[4 + n * 3];
        packet[0] = 0x26; packet[1] = 0x14; packet[2] = mask; packet[3] = mask;
        for (int i = 0; i < n; i++)
        {
            var c = colors[i];
            packet[4 + i * 3] = c.G; packet[5 + i * 3] = c.R; packet[6 + i * 3] = c.B;
        }
        await hid.SendAsync(packet, t.Token);
    }
    private void SetState(string s)
    {
        State = s;
        Updated?.Invoke();
    }
}
