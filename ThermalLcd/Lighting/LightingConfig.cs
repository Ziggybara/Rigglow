using System.ComponentModel;
using System.Drawing.Design;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms.Design;
using ThermalLcd.Sensors;

namespace ThermalLcd.Lighting;

public enum LightEffect
{
    None, // leave the zone alone
    Off,
    Static,
    Gradient,
    Breathing,
    ColorCycle,
    Rainbow,
    Sensor,
    Music,
    Spectrum,
    Comet,
    Fire,
    Starfield,
    Ripple,
    Matrix,
    Beat,
    ScreenMatch,
    AlbumArt,
    Weather,
    // Effects built into NZXT Kraken / Hue 2 lighting: the device animates them itself. Elsewhere they're imitated.
    KrakenSpectrum,
    KrakenRainbowFlow,
    KrakenSuperRainbow,
    KrakenRainbowPulse,
    KrakenFading,
    KrakenBreathing,
    KrakenPulse,
    KrakenMarquee,
    KrakenCoverMarquee,
    KrakenAlternating,
    KrakenCandle,
    KrakenStarryNight,
}

public enum AlertStyle { Flash, Pulse, Solid }

/// <summary>A saved lighting look: every zone's settings.</summary>
public sealed class LightingScene
{
    public string Name { get; set; } = "";
    public List<ZoneLighting> Zones { get; set; } = [];
}

/// <summary>One zone, by device and zone name.</summary>
public sealed class ZoneRef
{
    public string Device { get; set; } = "";
    public string Zone { get; set; } = "";
}

/// <summary>Zones (from any devices) edited together: one change sets them all.</summary>
public sealed class LightingGroup
{
    public string Name { get; set; } = "";
    public List<ZoneRef> Zones { get; set; } = [];

    public bool Contains(string device, string zone) => Zones.Any(z => z.Device == device && z.Zone == zone);
}

/// <summary>At <see cref="Time"/> each day, switch to <see cref="Scene"/>.</summary>
public sealed class ScheduleEntry
{
    public string Time { get; set; } = "08:00";
    public string Scene { get; set; } = "";
}

/// <summary>Light everything up in a colour while a sensor is at or above a value.</summary>
public sealed class AlertRule
{
    public bool Enabled { get; set; } = true;
    public string SensorId { get; set; } = "";   // "" = CPU temperature
    public float Above { get; set; } = 90;
    public Color Color { get; set; } = Color.FromArgb(255, 30, 30);
    public AlertStyle Style { get; set; } = AlertStyle.Flash;
}

/// <summary>What one zone (an ARGB header, the RAM sticks, the board's own LEDs…) shows.</summary>
public sealed class ZoneLighting
{
    public string Device { get; set; } = "";
    public string Zone { get; set; } = "";
    public LightEffect Effect { get; set; } = LightEffect.None;
    public Color Color { get; set; } = Color.FromArgb(0, 120, 255);
    /// <summary>Used by Gradient, Sensor and the music effects.</summary>
    public Color Color2 { get; set; } = Color.FromArgb(255, 30, 60);
    /// <summary>1-100.</summary>
    public int Speed { get; set; } = 40;
    /// <summary>0-100.</summary>
    public int Brightness { get; set; } = 100;
    /// <summary>Run the effect along the LEDs the other way.</summary>
    public bool Reverse { get; set; }

    /// <summary>Sensor for the Sensor effect; empty = CPU temperature. <see cref="Low"/> shows as Color, <see cref="High"/> as Color2.</summary>
    public string SensorId { get; set; } = "";
    public float Low { get; set; } = 35;
    public float High { get; set; } = 85;
    /// <summary>Also light only part of the zone, like a bar: more LEDs as the reading rises.</summary>
    public bool AsBar { get; set; }

    /// <summary>Music: make quiet music light up more (dB); negative = less.</summary>
    public int Sensitivity { get; set; }

    /// <summary>LEDs on a resizable (addressable) header; 0 = <see cref="AutoLeds"/>.</summary>
    public int LedCount { get; set; }
    /// <summary>Fans chained on this header: effects run around each fan's ring instead of along one long strip.</summary>
    public int Fans { get; set; } = 1;

    /// <summary>LEDs driven on an addressable header whose count wasn't set (enough for a couple of fans or a short strip).</summary>
    public const int AutoLeds = 40;

    public ZoneLighting Clone() => (ZoneLighting)MemberwiseClone();
}

public sealed class LightingConfig
{
    [Category("Lighting"), Description("Control RGB lighting through OpenRGB.")]
    public bool Enabled { get; set; } = true;

    [Category("Lighting"), Description("Dim and switch off the lights together with the screen (night mode, Windows locked, idle).")]
    public bool FollowScreenDimming { get; set; } = true;

    [Category("Lighting"), Description("Updates per second for animated effects (5-60). The motherboard goes as fast as OpenRGB manages; the Kraken runs at exactly this rate.")]
    public int Fps { get; set; } = 30;

    [Category("OpenRGB"), Description(
        "Devices whose name contains any of these words (comma separated) are never touched and aren't detected by Rigglow's OpenRGB.")]
    public string IgnoreDevices { get; set; } = "";

    [Category("OpenRGB"), Description("Start OpenRGB in the background when it isn't already running as a server.")]
    public bool StartOpenRgb { get; set; } = true;

    [Category("OpenRGB"), Editor(typeof(FileNameEditor), typeof(UITypeEditor)),
     Description("OpenRGB.exe. Empty = C:\\Program Files\\OpenRGB\\OpenRGB.exe.")]
    public string OpenRgbPath { get; set; } = "";

    [Category("OpenRGB"), Description("SDK server port.")]
    public int Port { get; set; } = 6742;

    [Browsable(false)]
    public List<ZoneLighting> Zones { get; set; } = [];

    [Browsable(false)] public List<LightingScene> Scenes { get; set; } = [];

    [Browsable(false)] public List<LightingGroup> Groups { get; set; } = [];

    /// <summary>Scene shown while a game is running ("" = off).</summary>
    [Browsable(false)] public string GameScene { get; set; } = "";

    [Browsable(false)] public List<ScheduleEntry> Schedule { get; set; } = [];

    [Browsable(false)] public List<AlertRule> Alerts { get; set; } = [new()];

    [Browsable(false)] public bool NotificationPulse { get; set; }
    [Browsable(false)] public Color NotificationColor { get; set; } = Color.FromArgb(120, 90, 255);

    [Browsable(false)] public bool SceneHotkeys { get; set; } = true;

    public LightingScene? FindScene(string name) =>
        Scenes.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static List<ZoneLighting> CloneZones(IEnumerable<ZoneLighting> zones) => zones.Select(z => z.Clone()).ToList();

    public ZoneLighting? Find(string device, string zone) =>
        Zones.FirstOrDefault(z => z.Device == device && z.Zone == zone);

    public ZoneLighting Get(string device, string zone)
    {
        var z = Find(device, zone);
        if (z == null) Zones.Add(z = new ZoneLighting { Device = device, Zone = zone });
        return z;
    }

    public bool Ignores(string deviceName) =>
        IgnoreDevices.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(w => deviceName.Contains(w, StringComparison.OrdinalIgnoreCase));

    public static string DefaultPath { get; } =
        SettingsFiles.PathOf("lighting.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(), new Layout.ColorJsonConverter() },
    };

    public static LightingConfig Load(string? path = null) =>
        SettingsFiles.LoadOrNew(path ?? DefaultPath, json => JsonSerializer.Deserialize<LightingConfig>(json, Json));

    public void Save(string? path = null) => SettingsFiles.WriteAtomic(path ?? DefaultPath, JsonSerializer.Serialize(this, Json));

    public override string ToString() => "Lighting settings";
}
