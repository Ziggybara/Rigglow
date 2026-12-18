using System.ComponentModel;
using System.Drawing.Design;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows.Forms.Design;
using ThermalLcd.Sensors;

namespace ThermalLcd.Layout;

public enum ScreenRotation { None = 0, Rotate90 = 90, Rotate180 = 180, Rotate270 = 270 }
public enum BackgroundMode { Color, Image, Video }
public enum TextAlignment { Left, Center, Right }

/// <summary>What a 3.5" screen takes: whole pictures (Turing), or only values for its own built-in design (GPU-holder displays).</summary>
public enum ScreenType { Pictures, Values }

/// <summary>Screen-wide settings: background and output.</summary>
public sealed class ScreenSettings
{
    [Category("Background"), Description("What fills the screen behind the text.")]
    public BackgroundMode Mode { get; set; } = BackgroundMode.Color;

    [Category("Background")]
    public Color BackgroundColor { get; set; } = Color.Black;

    [Category("Background"), Editor(typeof(FileNameEditor), typeof(UITypeEditor)),
     Description("Background picture (png, jpg, bmp). Scaled to cover the screen.")]
    public string ImagePath { get; set; } = "";

    [Category("Background"), Editor(typeof(FileNameEditor), typeof(UITypeEditor)),
     Description("Background video or GIF (anything ffmpeg can read). Loops forever, cropped to fill the screen.")]
    public string VideoPath { get; set; } = "";

    [Category("Background"), Description("Darken the background so text stays readable (0 = off, 255 = black).")]
    public int Dim { get; set; }

    [Category("Output"), DisplayName("Screen type"), Description(
        "3.5\" screen only. Pictures: a normal screen that shows this layout. " +
        "Values: a display with its own built-in design (like GPU-holder screens) that only shows the CPU and GPU temperature Rigglow sends it; the layout isn't used.")]
    public ScreenType ScreenType { get; set; } = ScreenType.Pictures;

    [Category("Output"), Description("Rotate the picture to match how the screen is mounted.")]
    public ScreenRotation Rotation { get; set; } = ScreenRotation.None;

    [Category("Output"), Description("Frames per second to draw and send (1-60). The USB link manages about 30 fps for a full-screen video at quality 85, more at lower quality.")]
    public int Fps { get; set; } = 15;

    [Category("Output"), Description("JPEG quality sent to the screen (20-100).")]
    public int JpegQuality { get; set; } = 85;

    [Category("Output"), Description("Backlight brightness, 0-100, for screens that have their own (the 3.5\" screen). The Thermalright screen ignores it.")]
    public int Backlight { get; set; } = 60;

    [Category("Output"), Description("Canvas width used when no screen is connected.")]
    public int FallbackWidth { get; set; } = 480;

    [Category("Output"), Description("Canvas height used when no screen is connected.")]
    public int FallbackHeight { get; set; } = 480;

    [Category("Output"), Editor(typeof(FileNameEditor), typeof(UITypeEditor)),
     Description("ffmpeg.exe used for video backgrounds. Empty = PATH, then the copy installed with TRCC.")]
    public string FfmpegPath { get; set; } = "";

    [Category("App"), Description("Closing the window keeps Rigglow running in the system tray (use Exit in the tray menu to quit).")]
    public bool CloseToTray { get; set; } = true;

    [Category("App"), Description("Snap items to each other's edges and centres and to the screen's edges and centre while dragging (hold Alt to place freely).")]
    public bool Snap { get; set; } = true;

    [Browsable(false)]
    public bool AutoSensorRepairDone { get; set; }

    [Category("Pages"), Description("Seconds each page stays up before the next one (0 = don't cycle; stays on page 1). Items on page 0 show on every page.")]
    public int PageSeconds { get; set; } = 10;

    [Category("Pages"), Description("Page to show while a game is running (0 = off). Games are detected by the GPU's fullscreen FPS, or the programs below.")]
    public int GamePage { get; set; }

    [Category("Pages"), Description("Extra programs that count as a game, comma separated without .exe (e.g. cs2, eldenring).")]
    public string GamePrograms { get; set; } = "";

    [Category("Night and idle"), Description("Dim the screen between Night start and Night end.")]
    public bool NightMode { get; set; }

    [Category("Night and idle"), Description("When night dimming starts (24-hour, e.g. 23:00).")]
    public string NightStart { get; set; } = "23:00";

    [Category("Night and idle"), Description("When night dimming ends (24-hour, e.g. 07:00).")]
    public string NightEnd { get; set; } = "07:00";

    [Category("Night and idle"), Description("Screen brightness at night, in percent (0 = black).")]
    public int NightBrightness { get; set; } = 25;

    [Category("Night and idle"), Description("Go black while Windows is locked.")]
    public bool BlankWhenLocked { get; set; } = true;

    [Category("Night and idle"), Description("Go black after this many minutes without keyboard or mouse input (0 = never). Not while a game is running.")]
    public int BlankAfterIdleMinutes { get; set; }

    [Category("Network"), Description("Host for the Ping sensor (e.g. 1.1.1.1, 8.8.8.8 or a game server). Empty = off.")]
    public string PingHost { get; set; } = "1.1.1.1";

    [Category("Weather"), Description("Town or city for the weather placeholders and the Weather template (e.g. London). Empty = off. Uses the free Open-Meteo service.")]
    public string WeatherLocation { get; set; } = "";

    [Category("Weather"), Description("Show temperatures in °F instead of °C.")]
    public bool WeatherFahrenheit { get; set; }

    public override string ToString() => "▣ Screen & background";
}

public sealed class LayoutConfig
{
    public ScreenSettings Screen { get; set; } = new();
    public List<LcdElement> Elements { get; set; } = [];

    public static string DefaultPath { get; } =
        SettingsFiles.PathOf("layout.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        AllowOutOfOrderMetadataProperties = true,
        Converters = { new JsonStringEnumConverter(), new ColorJsonConverter() },
    };

    public static LayoutConfig Load(string path)
    {
        if (!File.Exists(path)) return CreateDefault();
        var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        if (root == null) return CreateDefault();

        // Layouts saved before icons/images existed have untyped elements: they are all text.
        if (root["Elements"] is JsonArray elements)
            foreach (var el in elements.OfType<JsonObject>())
                if (!el.ContainsKey("$type")) el["$type"] = "text";

        return root.Deserialize<LayoutConfig>(Json) ?? CreateDefault();
    }

    public void Save(string path) => SettingsFiles.WriteAtomic(path, ToJson());

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static LayoutConfig FromJson(string json) => JsonSerializer.Deserialize<LayoutConfig>(json, Json) ?? CreateDefault();

    public static LayoutConfig CreateDefault() => new()
    {
        Screen = new ScreenSettings { BackgroundColor = Color.FromArgb(16, 18, 28) },
        Elements =
        [
            new TextElement { Name = "Clock", Template = "{time:HH:mm}", X = 240, Y = 60, Align = TextAlignment.Center, FontSize = 72 },
            new TextElement { Name = "Date", Template = "{date:dddd d MMMM}", X = 240, Y = 170, Align = TextAlignment.Center, FontSize = 20, Bold = false, Color = Color.FromArgb(180, 190, 210) },
            new TextElement { Name = "CPU temp", Template = "CPU  {value}{unit}", X = 60, Y = 250, FontSize = 34, Color = Color.FromArgb(255, 140, 60), AutoSensor = "cpu-temp" },
            new TextElement { Name = "CPU load", Template = "load {value}{unit}", X = 60, Y = 300, FontSize = 22, Bold = false, AutoSensor = "cpu-load" },
            new TextElement { Name = "GPU temp", Template = "GPU  {value}{unit}", X = 60, Y = 350, FontSize = 34, Color = Color.FromArgb(90, 200, 120), AutoSensor = "gpu-temp" },
            new TextElement { Name = "GPU load", Template = "load {value}{unit}", X = 60, Y = 400, FontSize = 22, Bold = false, AutoSensor = "gpu-load" },
        ],
    };
}

internal sealed class ColorJsonConverter : JsonConverter<Color>
{
    public override Color Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = (reader.GetString() ?? "#FF000000").TrimStart('#');
        if (s.Length == 6) s = "FF" + s;
        return Color.FromArgb(unchecked((int)Convert.ToUInt32(s, 16)));
    }

    public override void Write(Utf8JsonWriter writer, Color value, JsonSerializerOptions options) =>
        writer.WriteStringValue($"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}");
}

/// <summary>Dropdown of installed font families in the property grid.</summary>
internal sealed class FontFamilyNameConverter : StringConverter
{
    public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
    public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context) => false;
    public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
        new(FontFamily.Families.Select(f => f.Name).ToArray());
}
