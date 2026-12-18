using System.ComponentModel;
using System.Globalization;
using LibreHardwareMonitor.Hardware;

namespace ThermalLcd.Sensors;

public sealed record SensorReading(
    string Id, string Hardware, HardwareType HardwareType, string Name, SensorType Type,
    float? Value, float? Min, float? Max, string Unit)
{
    public string DisplayName => $"{Hardware} › {Name} [{Type}]";
}

/// <summary>Polls LibreHardwareMonitor once a second and keeps an immutable snapshot of all sensor readings.</summary>
public sealed class SensorService : IDisposable
{
    public static SensorService Instance { get; } = new();

    private Computer? _computer;
    private System.Threading.Timer? _timer;
    private volatile Dictionary<string, SensorReading> _readings = [];
    private int _updating;

    public event Action? Updated;
    public bool IsReady { get; private set; }
    public string? Error { get; private set; }

    public IReadOnlyCollection<SensorReading> All => _readings.Values;

    public SensorReading? TryGet(string id) => _readings.TryGetValue(id, out var r) ? r : null;

    public void Start()
    {
        if (_timer != null) return;
        _timer = new System.Threading.Timer(_ => Poll(), null, 0, 1000);
    }

    private void Poll()
    {
        if (Interlocked.Exchange(ref _updating, 1) == 1) return;
        try
        {
            if (_computer == null)
            {
                _computer = new Computer
                {
                    IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true, IsMotherboardEnabled = true,
                    IsStorageEnabled = true, IsNetworkEnabled = true, IsControllerEnabled = false,
                };
                _computer.Open();
            }

            var map = new Dictionary<string, SensorReading>();
            foreach (var hw in _computer.Hardware) Collect(hw, map);
            AddWindowsCpuClock(map);
            AddAppSensors(map);
            RecordHistory(map);
            _readings = map;
            IsReady = true;
            Error = null;
        }
        catch (Exception ex) { Error = ex.Message; }
        finally { Volatile.Write(ref _updating, 0); }
        Updated?.Invoke();
    }

    private System.Diagnostics.PerformanceCounter? _cpuPerf, _cpuFreq;
    private bool _cpuPerfFailed;
    private float? _cpuClockMin, _cpuClockMax;

    /// <summary>
    /// CPU clock as Windows sees it (Task Manager's "Speed"). Works without admin or drivers, so it stands in
    /// when LibreHardwareMonitor can't read the CPU's own clock sensors.
    /// </summary>
    private void AddWindowsCpuClock(Dictionary<string, SensorReading> map)
    {
        if (_cpuPerfFailed) return;
        try
        {
            _cpuPerf ??= new System.Diagnostics.PerformanceCounter("Processor Information", "% Processor Performance", "_Total");
            _cpuFreq ??= new System.Diagnostics.PerformanceCounter("Processor Information", "Processor Frequency", "_Total");
            float mhz = _cpuFreq.NextValue() * _cpuPerf.NextValue() / 100f;
            if (mhz <= 0) return;
            _cpuClockMin = Math.Min(_cpuClockMin ?? mhz, mhz);
            _cpuClockMax = Math.Max(_cpuClockMax ?? mhz, mhz);
            const string id = "/windows/cpu/clock";
            map[id] = new SensorReading(id, "Windows", HardwareType.Cpu, "CPU Clock (Windows)", SensorType.Clock,
                mhz, _cpuClockMin, _cpuClockMax, " MHz");
        }
        catch (Exception) { _cpuPerfFailed = true; }
    }

    private static void Collect(IHardware hw, Dictionary<string, SensorReading> map)
    {
        hw.Update();
        foreach (var sub in hw.SubHardware) Collect(sub, map);
        foreach (var s in hw.Sensors)
        {
            var (scale, unit) = UnitFor(s.SensorType);
            var id = s.Identifier.ToString();
            float? value = s.Value * scale;
            // AMD reports -1 FPS when nothing is fullscreen: treat it as "no reading".
            if (s.SensorType == SensorType.Factor && s.Name.Contains("FPS", StringComparison.OrdinalIgnoreCase))
            {
                unit = " FPS";
                if (value < 0) value = null;
            }
            map[id] = new SensorReading(id, hw.Name, hw.HardwareType, s.Name, s.SensorType,
                value, s.Min * scale, s.Max * scale, unit);
        }

        // VRAM used as a percentage, for gauges and bars.
        var used = map.Values.FirstOrDefault(r => r.Hardware == hw.Name && r.Name == "GPU Memory Used");
        var total = map.Values.FirstOrDefault(r => r.Hardware == hw.Name && r.Name == "GPU Memory Total");
        if (used?.Value is float u && total?.Value is float t && t > 0)
        {
            var id = hw.Identifier + "/app/vram-load";
            map[id] = new SensorReading(id, hw.Name, hw.HardwareType, "GPU Memory Used %", SensorType.Load, u / t * 100, null, null, "%");
        }
    }

    // ---------- readings that don't come from LibreHardwareMonitor ----------

    public const string PingId = "/app/ping", WeatherTempId = "/app/weather/temp", MediaProgressId = "/app/media/progress";

    private static void AddAppSensors(Dictionary<string, SensorReading> map)
    {
        if (PingService.Host.Length > 0)
            map[PingId] = new SensorReading(PingId, "Network", HardwareType.Network, $"Ping {PingService.Host}", SensorType.Factor,
                PingService.LatestMs, null, null, " ms");
        if (WeatherService.Current is { } w)
            map[WeatherTempId] = new SensorReading(WeatherTempId, "Weather", HardwareType.Motherboard, $"Temperature {w.Place}", SensorType.Temperature,
                w.Temp, w.Low, w.High, w.Unit);
        map[MediaProgressId] = new SensorReading(MediaProgressId, "Media", HardwareType.Motherboard, "Playback progress", SensorType.Load,
            MediaService.Progress, 0, 100, "%");
        if (Device.KrakenService.Instance.Latest is { } k)
        {
            var name = Device.KrakenService.Instance.ModelName;
            void Add(string id, string label, SensorType type, float value, string unit) =>
                map[id] = new SensorReading(id, name, HardwareType.Cooler, label, type, value, null, null, unit);
            Add(LiquidTempId, "Liquid temperature", SensorType.Temperature, k.Liquid, "°C");
            Add("/kraken/pump", "Pump", SensorType.Fan, k.PumpRpm, " RPM");
            Add("/kraken/pump-duty", "Pump duty", SensorType.Control, k.PumpDuty, "%");
            Add("/kraken/fan", "Fans", SensorType.Fan, k.FanRpm, " RPM");
            Add("/kraken/fan-duty", "Fan duty", SensorType.Control, k.FanDuty, "%");
        }
    }

    public const string LiquidTempId = "/kraken/liquid";

    // ---------- history for graphs ----------

    public const int HistoryLength = 600; // seconds
    private readonly Dictionary<string, float[]> _history = [];
    private readonly Dictionary<string, int> _historyCount = [];
    private int _historyPos; // next slot to write, shared by every series (one sample per poll)

    private void RecordHistory(Dictionary<string, SensorReading> map)
    {
        lock (_history)
        {
            foreach (var (id, r) in map)
            {
                if (!_history.TryGetValue(id, out var buf))
                {
                    _history[id] = buf = new float[HistoryLength];
                    Array.Fill(buf, float.NaN);
                    _historyCount[id] = 0;
                }
                buf[_historyPos] = r.Value ?? float.NaN;
                _historyCount[id] = Math.Min(HistoryLength, _historyCount[id] + 1);
            }
            // Sensors that disappeared get a gap.
            foreach (var (id, buf) in _history)
                if (!map.ContainsKey(id)) buf[_historyPos] = float.NaN;
            _historyPos = (_historyPos + 1) % HistoryLength;
        }
    }

    /// <summary>The last <paramref name="seconds"/> samples of a sensor, oldest first (NaN = no reading).</summary>
    public float[] History(string id, int seconds)
    {
        seconds = Math.Clamp(seconds, 2, HistoryLength);
        var result = new float[seconds];
        Array.Fill(result, float.NaN);
        lock (_history)
        {
            if (!_history.TryGetValue(id, out var buf)) return result;
            for (int i = 0; i < seconds; i++)
            {
                int idx = (_historyPos - seconds + i + HistoryLength * 2) % HistoryLength;
                result[i] = buf[idx];
            }
        }
        return result;
    }

    private static (float scale, string unit) UnitFor(SensorType t) => t switch
    {
        SensorType.Temperature => (1, "°C"),
        SensorType.Load or SensorType.Control or SensorType.Level => (1, "%"),
        SensorType.Clock => (1, " MHz"),
        SensorType.Power => (1, " W"),
        SensorType.Voltage => (1, " V"),
        SensorType.Current => (1, " A"),
        SensorType.Fan => (1, " RPM"),
        SensorType.Frequency => (1, " Hz"),
        SensorType.Data => (1, " GB"),
        SensorType.SmallData => (1, " MB"),
        SensorType.Throughput => (1f / (1024 * 1024), " MB/s"),
        SensorType.Flow => (1, " L/h"),
        _ => (1, ""),
    };

    /// <summary>Best guess for a common sensor, used to fill in the default layout.</summary>
    public SensorReading? FindAuto(string key)
    {
        var all = All;
        // With a graphics card and integrated graphics, use the card: the one with the most video memory.
        var primaryGpu = all.Where(r => IsGpu(r.HardwareType) && r.Type is SensorType.SmallData or SensorType.Data
                                        && r.Name.Contains("Memory Total", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Value ?? 0).FirstOrDefault()?.Hardware;
        bool IsGpu(HardwareType t) => t is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;
        bool IsMainGpu(SensorReading r) => IsGpu(r.HardwareType) && (primaryGpu == null || r.Hardware == primaryGpu);
        static bool IsVirtual(SensorReading r) => r.Hardware.Contains("Virtual", StringComparison.OrdinalIgnoreCase);

        // Without its driver, LibreHardwareMonitor reports 0 for CPU temperature, clock and power: treat that as missing.
        IEnumerable<SensorReading> q = key switch
        {
            "cpu-temp" => all.Where(r => r.HardwareType == HardwareType.Cpu && r.Type == SensorType.Temperature && r.Value > 0)
                .OrderBy(r => Rank(r.Name, "Tctl", "Package", "Core (Tctl/Tdie)", "Tdie", "CCD")),
            "cpu-load" => all.Where(r => r.HardwareType == HardwareType.Cpu && r.Type == SensorType.Load)
                .OrderBy(r => Rank(r.Name, "CPU Total")),
            "gpu-temp" => all.Where(r => IsMainGpu(r) && r.Type == SensorType.Temperature)
                .OrderBy(r => Rank(r.Name, "GPU Core", "GPU Hot Spot")),
            "gpu-load" => all.Where(r => IsMainGpu(r) && r.Type == SensorType.Load && r.Value <= 100)
                .OrderBy(r => Rank(r.Name, "GPU Core", "D3D 3D")),
            "cpu-clock" => all.Where(r => r.HardwareType == HardwareType.Cpu && r.Type == SensorType.Clock && r.Value > 0 && !r.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => Rank(r.Name, "Average Effective", "Average", "Core #1")),
            "cpu-power" => all.Where(r => r.HardwareType == HardwareType.Cpu && r.Type == SensorType.Power && r.Value > 0)
                .OrderBy(r => Rank(r.Name, "Package", "CPU")),
            "gpu-clock" => all.Where(r => IsMainGpu(r) && r.Type == SensorType.Clock)
                .OrderBy(r => Rank(r.Name, "GPU Core")),
            "gpu-power" => all.Where(r => IsMainGpu(r) && r.Type == SensorType.Power)
                .OrderBy(r => Rank(r.Name, "GPU Package", "Package", "GPU Power", "Board")),
            "gpu-mem" => all.Where(r => IsMainGpu(r) && r.Type is SensorType.SmallData or SensorType.Data)
                .OrderBy(r => Rank(r.Name, "GPU Memory Used", "Memory Used", "D3D Dedicated Memory Used")),
            "ram-load" => all.Where(r => r.HardwareType == HardwareType.Memory && r.Type == SensorType.Load)
                .OrderBy(r => IsVirtual(r) ? 1 : 0),
            "ram-used" => all.Where(r => r.HardwareType == HardwareType.Memory && r.Type == SensorType.Data
                                         && r.Name.Contains("Used", StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => IsVirtual(r) ? 1 : 0),
            "net-down" => BusiestNetwork(all).Where(r => r.Type == SensorType.Throughput)
                .OrderBy(r => Rank(r.Name, "Download")),
            "net-up" => BusiestNetwork(all).Where(r => r.Type == SensorType.Throughput)
                .OrderBy(r => Rank(r.Name, "Upload")),
            "disk-read" => all.Where(r => r.HardwareType == HardwareType.Storage && r.Type == SensorType.Throughput)
                .OrderBy(r => Rank(r.Name, "Read")),
            "disk-write" => all.Where(r => r.HardwareType == HardwareType.Storage && r.Type == SensorType.Throughput)
                .OrderBy(r => Rank(r.Name, "Write")),
            "fan" => all.Where(r => r.Type == SensorType.Fan && r.Value > 0)
                .OrderBy(r => Rank(r.Name, "CPU", "#1", "Fan #1")),
            "fps" => all.Where(r => r.Type == SensorType.Factor && r.Name.Contains("FPS", StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => IsMainGpu(r) ? 0 : 1),
            "vram-load" => all.Where(r => IsMainGpu(r) && r.Id.EndsWith("/app/vram-load")),
            "ping" => all.Where(r => r.Id == PingId),
            "liquid-temp" => all.Where(r => r.Id == LiquidTempId),
            "weather-temp" => all.Where(r => r.Id == WeatherTempId),
            "media-progress" => all.Where(r => r.Id == MediaProgressId),
            _ => [],
        };
        // Prefer a sensor with a reading; otherwise take one that comes and goes (FPS outside games, ping timeouts).
        return q.FirstOrDefault(r => r.Value.HasValue) ?? q.FirstOrDefault();
    }

    /// <summary>Sensors of the network adapter that has moved the most data (i.e. the one actually in use).</summary>
    private static IEnumerable<SensorReading> BusiestNetwork(IReadOnlyCollection<SensorReading> all)
    {
        var busiest = all.Where(r => r.HardwareType == HardwareType.Network)
            .GroupBy(r => r.Hardware)
            .OrderByDescending(g => g.Where(r => r.Type == SensorType.Data).Sum(r => r.Value ?? 0))
            .FirstOrDefault();
        return busiest ?? Enumerable.Empty<SensorReading>();
    }

    private static int Rank(string name, params string[] preferred)
    {
        for (int i = 0; i < preferred.Length; i++)
            if (name.Contains(preferred[i], StringComparison.OrdinalIgnoreCase)) return i;
        return preferred.Length;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        try { _computer?.Close(); } catch { /* shutting down */ }
    }
}

/// <summary>Property-grid dropdown that lists sensors by friendly name but stores the sensor identifier.</summary>
public sealed class SensorIdConverter : StringConverter
{
    public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
    public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context) => false;

    public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
        new(new[] { "" }.Concat(SensorService.Instance.All.OrderBy(r => r.Hardware).ThenBy(r => r.Type).ThenBy(r => r.Name).Select(r => r.Id)).ToArray());

    public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
    {
        if (destinationType == typeof(string) && value is string id)
            return id.Length == 0 ? "(none)" : SensorService.Instance.TryGet(id)?.DisplayName ?? id;
        return base.ConvertTo(context, culture, value, destinationType);
    }

    public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
    {
        if (value is string s)
        {
            if (s is "" or "(none)") return "";
            return SensorService.Instance.All.FirstOrDefault(r => r.DisplayName == s)?.Id ?? s;
        }
        return base.ConvertFrom(context, culture, value);
    }
}
