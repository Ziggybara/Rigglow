using System.Text.Json;
using System.Text.Json.Serialization;

namespace ThermalLcd.Device;

/// <summary>What a speed curve follows.</summary>
public enum CurveSource { Liquid, Cpu, Gpu, Hottest }

/// <summary>A point on a speed curve: at <see cref="Temp"/> °C, run at <see cref="Duty"/> %.</summary>
public sealed class CurvePoint
{
    public int Temp { get; set; }
    public int Duty { get; set; }
    public CurvePoint() { }
    public CurvePoint(int temp, int duty) { Temp = temp; Duty = duty; }
}

/// <summary>
/// Pump and fan curves for the Kraken. Each follows the liquid temperature (stored in the Kraken, works without the
/// app) or the CPU/GPU temperature (applied by the app, with the liquid curve kept underneath as a minimum).
/// Kept in %AppData%\ThermalLcd\cooling.json.
/// </summary>
public sealed class CoolingConfig
{
    /// <summary>Liquid temperatures the curve editor offers; the Kraken itself takes a duty for every degree from 20 to 59.</summary>
    public static readonly int[] Temps = [20, 25, 30, 35, 40, 45, 50, 55];

    /// <summary>CPU/GPU temperatures the curve editor offers.</summary>
    public static readonly int[] ChipTemps = [30, 40, 50, 60, 70, 80, 90, 100];

    public bool Enabled { get; set; } = true;
    public List<CurvePoint> Pump { get; set; } = Presets["Balanced"].Pump();
    public List<CurvePoint> Fan { get; set; } = Presets["Balanced"].Fan();

    public CurveSource PumpSource { get; set; } = CurveSource.Liquid;
    public CurveSource FanSource { get; set; } = CurveSource.Liquid;
    public List<CurvePoint> PumpChip { get; set; } = ChipPresets["Balanced"].Pump();
    public List<CurvePoint> FanChip { get; set; } = ChipPresets["Balanced"].Fan();

    public static readonly IReadOnlyDictionary<string, (Func<List<CurvePoint>> Pump, Func<List<CurvePoint>> Fan)> Presets =
        new Dictionary<string, (Func<List<CurvePoint>>, Func<List<CurvePoint>>)>
        {
            ["Silent"] = (() => Curve(50, 50, 55, 60, 70, 85, 100, 100), () => Curve(20, 20, 25, 35, 50, 70, 90, 100)),
            ["Balanced"] = (() => Curve(60, 60, 65, 75, 85, 100, 100, 100), () => Curve(25, 30, 35, 45, 60, 80, 100, 100)),
            ["Performance"] = (() => Curve(80, 80, 85, 90, 100, 100, 100, 100), () => Curve(40, 45, 55, 70, 85, 100, 100, 100)),
        };

    /// <summary>The same looks for curves that follow the CPU or GPU (30-100 °C: idle around 40, gaming 65-80).</summary>
    public static readonly IReadOnlyDictionary<string, (Func<List<CurvePoint>> Pump, Func<List<CurvePoint>> Fan)> ChipPresets =
        new Dictionary<string, (Func<List<CurvePoint>>, Func<List<CurvePoint>>)>
        {
            ["Silent"] = (() => ChipCurve(50, 50, 50, 55, 65, 80, 100, 100), () => ChipCurve(20, 20, 22, 30, 42, 60, 85, 100)),
            ["Balanced"] = (() => ChipCurve(60, 60, 60, 65, 75, 90, 100, 100), () => ChipCurve(25, 25, 30, 40, 55, 75, 100, 100)),
            ["Performance"] = (() => ChipCurve(75, 75, 80, 85, 95, 100, 100, 100), () => ChipCurve(35, 40, 50, 62, 78, 95, 100, 100)),
        };

    private static List<CurvePoint> Curve(params int[] duties) => Temps.Select((t, i) => new CurvePoint(t, duties[i])).ToList();
    private static List<CurvePoint> ChipCurve(params int[] duties) => ChipTemps.Select((t, i) => new CurvePoint(t, duties[i])).ToList();

    /// <summary>The duty at temperature <paramref name="t"/>: straight lines between the points, flat beyond the ends.</summary>
    public static double Duty(IReadOnlyList<CurvePoint> points, double t)
    {
        var pts = points.OrderBy(p => p.Temp).ToList();
        if (pts.Count == 0) return 100;
        if (t <= pts[0].Temp) return pts[0].Duty;
        if (t >= pts[^1].Temp) return pts[^1].Duty;
        int k = pts.FindLastIndex(p => p.Temp <= t);
        var (a, b) = (pts[k], pts[k + 1]);
        return b.Temp == a.Temp ? b.Duty : a.Duty + (t - a.Temp) * (b.Duty - a.Duty) / (double)(b.Temp - a.Temp);
    }

    /// <summary>
    /// The 40 duties (20…59 °C) the Kraken stores: straight lines between the points, never falling as it gets
    /// warmer, within [min, 100], and 100% from 59 °C as a failsafe (as liquidctl does).
    /// </summary>
    public static byte[] Table(IReadOnlyList<CurvePoint> points, int min)
    {
        var table = new byte[40];
        int floor = 0;
        for (int i = 0; i < 40; i++)
        {
            int t = 20 + i;
            double d = t >= 59 ? 100 : Duty(points, t);
            floor = Math.Max(floor, (int)Math.Round(d));
            table[i] = (byte)Math.Clamp(floor, min, 100);
        }
        return table;
    }

    public static string DefaultPath { get; } =
        SettingsFiles.PathOf("cooling.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static CoolingConfig Load() =>
        SettingsFiles.LoadOrNew(DefaultPath, json => JsonSerializer.Deserialize<CoolingConfig>(json, Json));

    public void Save() => SettingsFiles.WriteAtomic(DefaultPath, JsonSerializer.Serialize(this, Json));
}
