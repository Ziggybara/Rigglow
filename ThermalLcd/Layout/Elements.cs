using System.ComponentModel;
using System.Drawing.Design;
using System.Text.Json.Serialization;
using System.Windows.Forms.Design;
using ThermalLcd.Sensors;
using ThermalLcd.UI;

namespace ThermalLcd.Layout;

/// <summary>Something drawn on the screen. Saved in layout.json with a "$type" discriminator.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(TextElement), "text")]
[JsonDerivedType(typeof(IconElement), "icon")]
[JsonDerivedType(typeof(ImageElement), "image")]
[JsonDerivedType(typeof(VideoElement), "video")]
[JsonDerivedType(typeof(GraphElement), "graph")]
[JsonDerivedType(typeof(GaugeElement), "gauge")]
[JsonDerivedType(typeof(AlbumArtElement), "album-art")]
[JsonDerivedType(typeof(VisualizerElement), "visualizer")]
[JsonDerivedType(typeof(ForecastElement), "forecast")]
public abstract class LcdElement
{
    [Category("General")]
    public string Name { get; set; } = "Item";

    [Category("General")]
    public bool Visible { get; set; } = true;

    [Category("General"), Description("Items with the same group name are selected and moved together on the preview (Alt+click picks one). Empty = no group.")]
    public string Group { get; set; } = "";

    [Category("General"), Description("Page this item is shown on. 0 = every page. Pages cycle (see Screen › Pages) or switch when a game runs.")]
    public int Page { get; set; }

    [Category("Position")]
    public int X { get; set; }

    [Category("Position")]
    public int Y { get; set; }

    /// <summary>A copy of the plain values (sizes, positions…), e.g. to remember where a resize started.</summary>
    public LcdElement ShallowCopy() => (LcdElement)MemberwiseClone();

    public override string ToString() =>
        (Visible ? "" : "(hidden) ") + Name
        + (Page > 0 ? $"   [page {Page}]" : "")
        + (string.IsNullOrEmpty(Group) ? "" : $"   • {Group}");
}

/// <summary>An item driven by a sensor. <see cref="AutoSensor"/> keeps it on the best match (templates).</summary>
public interface ISensorElement
{
    string SensorId { get; set; }
    string? AutoSensor { get; set; }
}

/// <summary>An item with an explicit box size: resized with edge handles too.</summary>
public interface ISizedElement
{
    int Width { get; set; }
    int Height { get; set; }
}

/// <summary>Switch colour when the sensor value crosses a threshold (e.g. temperature turns red when hot).</summary>
[TypeConverter(typeof(ExpandableObjectConverter))]
public sealed class ColorRule
{
    [Description("Turn the rule on.")]
    public bool Enabled { get; set; }

    [Description("Use the warning colour from this value up (or down, with Below).")]
    public float WarnAt { get; set; } = 70;

    public Color WarnColor { get; set; } = Color.FromArgb(255, 170, 40);

    [Description("Use the critical colour from this value up (or down, with Below).")]
    public float CriticalAt { get; set; } = 85;

    public Color CriticalColor { get; set; } = Color.FromArgb(255, 70, 70);

    [Description("Trigger when the value drops below the thresholds instead (e.g. low FPS).")]
    public bool Below { get; set; }

    public Color Apply(Color normal, float? value)
    {
        if (!Enabled || value is not float v) return normal;
        bool Hit(float at) => Below ? v <= at : v >= at;
        return Hit(CriticalAt) ? CriticalColor : Hit(WarnAt) ? WarnColor : normal;
    }

    public static ColorRule Above(float warn, float critical) => new() { Enabled = true, WarnAt = warn, CriticalAt = critical };
    public static ColorRule Under(float warn, float critical) => new() { Enabled = true, WarnAt = warn, CriticalAt = critical, Below = true };

    public override string ToString() =>
        !Enabled ? "off" : $"{(Below ? "≤" : "≥")}{WarnAt:0.#} warn, {(Below ? "≤" : "≥")}{CriticalAt:0.#} critical";
}

/// <summary>Text, optionally bound to a sensor for live values.</summary>
public sealed class TextElement : LcdElement, ISensorElement
{
    [Category("Content"),
     Description("Text to draw. Sensor: {value} {unit} {auto} (size-appropriate unit, e.g. KB/s or MB/s) {bits} (network Mbit/s) {name} {min} {max} {hardware}. " +
                 "Time: {time} {time:HH:mm:ss} {date} {date:dddd d MMMM} (in the Time zone below; add @city for another, e.g. {time:HH:mm@Tokyo}). Media: {media} {media:title} {media:artist} {media:album} {media:status} {media:position} {media:length} {media:time}. " +
                 "Weather: {weather} {weather:temp} {weather:desc} {weather:emoji} {weather:high} {weather:low} {weather:humidity} {weather:wind} {weather:place}. Use \\n for a new line.")]
    public string Template { get; set; } = "Text";

    [Category("Content"), TypeConverter(typeof(SensorIdConverter)),
     Description("Sensor that fills {value}, {unit}, {name}, {min}, {max}.")]
    public string SensorId { get; set; } = "";

    [Category("Content"), Description("Decimal places for sensor values.")]
    public int Decimals { get; set; }

    [Category("Content"), TypeConverter(typeof(TimeZoneNameConverter)),
     Description("Time zone for {time} and {date}: a city (London, New York, Tokyo…), \"Asia/Tokyo\" or \"UTC+5:30\". Empty = this PC's time.")]
    public string TimeZone { get; set; } = "";

    [Category("Position"), Description("Whether X is the left edge, centre or right edge of the text.")]
    public TextAlignment Align { get; set; } = TextAlignment.Left;

    [Category("Position"), Description("Cut long text off with … at this width in pixels (0 = never). Handy for song titles.")]
    public int MaxWidth { get; set; }

    [Category("Style"), TypeConverter(typeof(FontFamilyNameConverter))]
    public string FontFamily { get; set; } = "Segoe UI";

    [Category("Style")]
    public float FontSize { get; set; } = 32;

    [Category("Style")]
    public bool Bold { get; set; } = true;

    [Category("Style")]
    public Color Color { get; set; } = Color.White;

    [Category("Style"), Description("Change colour when the sensor value crosses a threshold.")]
    public ColorRule ValueColors { get; set; } = new();

    [Category("Style"), Description("Draw a soft dark shadow behind the text.")]
    public bool Shadow { get; set; } = true;

    /// <summary>Template key (e.g. "cpu-temp") that keeps the sensor on the best match; cleared when you pick a sensor yourself.</summary>
    [Browsable(false)]
    public string? AutoSensor { get; set; }
}

/// <summary>A single glyph from an icon font such as Windows' Segoe Fluent Icons.</summary>
public sealed class IconElement : LcdElement, ISensorElement
{
    public const string DefaultFont = "Segoe Fluent Icons";

    [Category("Icon"), Editor(typeof(IconGlyphEditor), typeof(UITypeEditor)),
     Description("Unicode code point of the icon in hex (click … to browse).")]
    public string Glyph { get; set; } = "E74A";

    [Category("Icon"), TypeConverter(typeof(FontFamilyNameConverter)),
     Description("Icon font. Segoe Fluent Icons (Windows 11) or Segoe MDL2 Assets (Windows 10) work best.")]
    public string FontFamily { get; set; } = DefaultFont;

    [Category("Icon"), Description("Icon size in pixels.")]
    public float Size { get; set; } = 64;

    [Category("Icon"), Description("Rotation in degrees (e.g. turn an up arrow into a right arrow).")]
    public float Angle { get; set; }

    [Category("Style")]
    public Color Color { get; set; } = Color.White;

    [Category("Style"), TypeConverter(typeof(SensorIdConverter)),
     Description("Optional sensor for Value colours (e.g. a thermometer icon that turns red when hot).")]
    public string SensorId { get; set; } = "";

    [Category("Style"), Description("Change colour when the sensor value crosses a threshold.")]
    public ColorRule ValueColors { get; set; } = new();

    [Category("Style")]
    public bool Shadow { get; set; } = true;

    [Browsable(false)]
    public string? AutoSensor { get; set; }

    /// <summary>The glyph as a string, or empty when <see cref="Glyph"/> is not a valid code point.</summary>
    [Browsable(false), JsonIgnore]
    public string GlyphText
    {
        get
        {
            var hex = (Glyph ?? "").Trim().TrimStart('U', 'u', '+').Replace("0x", "", StringComparison.OrdinalIgnoreCase);
            return int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int cp) && cp is > 0 and <= 0x10FFFF
                ? char.ConvertFromUtf32(cp)
                : "";
        }
    }
}

public enum GraphStyle { Line, Area, Bars }

/// <summary>History of one or two sensors over the last N seconds.</summary>
public sealed class GraphElement : LcdElement, ISensorElement, ISizedElement
{
    [Category("Graph"), TypeConverter(typeof(SensorIdConverter))]
    public string SensorId { get; set; } = "";

    [Category("Graph"), TypeConverter(typeof(SensorIdConverter)), Description("Optional second line, e.g. upload next to download.")]
    public string Sensor2Id { get; set; } = "";

    [Category("Graph"), Description("How many seconds of history to show (up to 600).")]
    public int Seconds { get; set; } = 60;

    [Category("Graph")]
    public GraphStyle Style { get; set; } = GraphStyle.Area;

    [Category("Graph"), Description("Scale to the highest recent value. Off = use Min and Max (e.g. 0-100 for load).")]
    public bool AutoRange { get; set; } = true;

    [Category("Graph")]
    public float Min { get; set; }

    [Category("Graph")]
    public float Max { get; set; } = 100;

    [Category("Size")]
    public int Width { get; set; } = 320;

    [Category("Size")]
    public int Height { get; set; } = 100;

    [Category("Style")]
    public Color Color { get; set; } = Color.FromArgb(80, 190, 255);

    [Category("Style")]
    public Color Color2 { get; set; } = Color.FromArgb(255, 140, 60);

    [Category("Style"), Description("Change the first line's colour by its latest value.")]
    public ColorRule ValueColors { get; set; } = new();

    [Category("Style")]
    public float LineWidth { get; set; } = 2;

    [Category("Style"), Description("Box behind the graph. Transparent = none.")]
    public Color Background { get; set; } = Color.FromArgb(70, 0, 0, 0);

    [Category("Style"), Description("Faint horizontal guide lines.")]
    public bool Grid { get; set; } = true;

    [Category("Labels"), Description("Heading in the top-left corner (e.g. CPU load). Empty = none.")]
    public string Title { get; set; } = "";

    [Category("Labels"), Description("Show the latest value of each line in the top-right corner, in the line's colour.")]
    public bool ShowValues { get; set; } = true;

    [Category("Labels"), Description("Show the top and bottom of the scale along the left edge.")]
    public bool ShowScale { get; set; } = true;

    [Category("Labels"), Description("Decimal places for the values and scale.")]
    public int Decimals { get; set; }

    [Category("Labels"), Description("Label text size in pixels (0 = automatic).")]
    public float FontSize { get; set; }

    [Category("Labels")]
    public Color LabelColor { get; set; } = Color.FromArgb(200, 210, 225);

    [Browsable(false)]
    public string? AutoSensor { get; set; }

    [Browsable(false)]
    public string? AutoSensor2 { get; set; }
}

public enum GaugeStyle { Bar, Arc, Ring }

/// <summary>A sensor value as a progress bar, arc or ring.</summary>
public sealed class GaugeElement : LcdElement, ISensorElement, ISizedElement
{
    [Category("Gauge"), TypeConverter(typeof(SensorIdConverter))]
    public string SensorId { get; set; } = "";

    [Category("Gauge")]
    public GaugeStyle Style { get; set; } = GaugeStyle.Arc;

    [Category("Gauge"), Description("Value at the empty end.")]
    public float Min { get; set; }

    [Category("Gauge"), Description("Value at the full end.")]
    public float Max { get; set; } = 100;

    [Category("Gauge"), Description("Text drawn in the middle (empty = none). Same placeholders as text items.")]
    public string Label { get; set; } = "{value}{unit}";

    [Category("Gauge")]
    public int Decimals { get; set; }

    [Category("Size")]
    public int Width { get; set; } = 160;

    [Category("Size")]
    public int Height { get; set; } = 160;

    [Category("Style")]
    public Color Color { get; set; } = Color.FromArgb(80, 190, 255);

    [Category("Style")]
    public Color TrackColor { get; set; } = Color.FromArgb(70, 255, 255, 255);

    [Category("Style"), Description("Change colour when the value crosses a threshold.")]
    public ColorRule ValueColors { get; set; } = new();

    [Category("Style"), Description("Line thickness in pixels (bars use the full height).")]
    public float Thickness { get; set; } = 14;

    [Category("Style"), Description("Label font size in pixels (0 = automatic).")]
    public float FontSize { get; set; }

    [Category("Style")]
    public Color LabelColor { get; set; } = Color.White;

    [Browsable(false)]
    public string? AutoSensor { get; set; }
}

/// <summary>Cover art of whatever is playing (Spotify, browser, media players).</summary>
public sealed class AlbumArtElement : LcdElement, ISizedElement
{
    [Category("Size")]
    public int Width { get; set; } = 160;

    [Category("Size")]
    public int Height { get; set; } = 160;

    [Category("Style"), Description("Rounded corners in pixels.")]
    public int CornerRadius { get; set; } = 12;

    [Category("Style"), Description("0 = invisible, 100 = solid.")]
    public int Opacity { get; set; } = 100;

    [Category("Style"), Description("Show a music-note tile when nothing is playing (otherwise leave the space empty).")]
    public bool Placeholder { get; set; } = true;
}

/// <summary>How a video fills its box.</summary>
public enum VideoFit
{
    /// <summary>Fill the box, cutting off whatever sticks out.</summary>
    Crop,
    /// <summary>Show the whole video, with black bars if the shapes differ.</summary>
    Fit,
    /// <summary>Squash or stretch to the box.</summary>
    Stretch,
}

/// <summary>A looping video (or animated GIF) playing in a box. Decoded by ffmpeg.</summary>
public sealed class VideoElement : LcdElement, ISizedElement
{
    [Category("Video"), Editor(typeof(FileNameEditor), typeof(UITypeEditor)),
     Description("Video or animated GIF (anything ffmpeg can read: mp4, webm, mkv, mov, gif…). Loops forever.")]
    public string Path { get; set; } = "";

    [Category("Video"), Description("Box width in pixels.")]
    public int Width { get; set; } = 320;

    [Category("Video"), Description("Box height in pixels.")]
    public int Height { get; set; } = 180;

    [Category("Video"), Description("Crop = fill the box, Fit = whole video with bars, Stretch = distort to the box.")]
    public VideoFit Fit { get; set; } = VideoFit.Crop;

    [Category("Video"), Description("0 = invisible, 100 = solid.")]
    public int Opacity { get; set; } = 100;
}

/// <summary>A picture file (png, jpg, bmp, gif, ico).</summary>
public sealed class ImageElement : LcdElement, ISizedElement
{
    [Category("Image"), Editor(typeof(FileNameEditor), typeof(UITypeEditor))]
    public string Path { get; set; } = "";

    [Category("Image"), Description("Width in pixels. 0 = keep the aspect ratio from Height (or the file's own size if both are 0).")]
    public int Width { get; set; }

    [Category("Image"), Description("Height in pixels. 0 = keep the aspect ratio from Width.")]
    public int Height { get; set; }

    [Category("Image"), Description("0 = invisible, 100 = solid.")]
    public int Opacity { get; set; } = 100;

    [Category("Image"), Description("Recolour every pixel to this colour, keeping transparency (good for white PNG icons). Transparent = off.")]
    public Color Tint { get; set; } = Color.Transparent;
}

public enum VisualizerStyle
{
    /// <summary>Equaliser bars rising from the bottom.</summary>
    Bars,
    /// <summary>Bars mirrored up and down from the middle.</summary>
    Mirror,
    /// <summary>A smooth filled curve over the spectrum.</summary>
    Curve,
    /// <summary>The sound wave itself (oscilloscope).</summary>
    Wave,
}

/// <summary>Moves to whatever the PC is playing (any app, captured from the default speakers/headphones).</summary>
public sealed class VisualizerElement : LcdElement, ISizedElement
{
    [Category("Visualizer")]
    public VisualizerStyle Style { get; set; } = VisualizerStyle.Bars;

    [Category("Visualizer"), Description("Number of bars (frequency bands), 4-128.")]
    public int Bars { get; set; } = 48;

    [Category("Visualizer"), Description("Boost (positive) or calm (negative) the levels, in dB. Raise it if the bars barely move at low volume.")]
    public float Sensitivity { get; set; }

    [Category("Visualizer"), Description("0 = jumpy, 100 = very smooth. How slowly the bars fall back.")]
    public int Smoothing { get; set; } = 60;

    [Category("Visualizer"), Description("Little caps that mark each bar's recent peak and drift down.")]
    public bool Peaks { get; set; } = true;

    [Category("Progress"), Description("Make the visualizer the song's progress bar: bars up to the current position in full colour, the rest in Unplayed colour.")]
    public bool ShowProgress { get; set; }

    [Category("Progress"), Description("Colour of the part of the song still to come.")]
    public Color UnplayedColor { get; set; } = Color.FromArgb(70, 255, 255, 255);

    [Category("Progress"), Description("A line at the current position (uses Peak colour).")]
    public bool Playhead { get; set; } = true;

    [Category("Visualizer"), Description("Lowest frequency shown, in Hz.")]
    public float MinHz { get; set; } = 40;

    [Category("Visualizer"), Description("Highest frequency shown, in Hz.")]
    public float MaxHz { get; set; } = 14000;

    [Category("Size")]
    public int Width { get; set; } = 480;

    [Category("Size")]
    public int Height { get; set; } = 140;

    [Category("Style"), Description("Colour at the bottom of the bars.")]
    public Color Color { get; set; } = Color.FromArgb(80, 190, 255);

    [Category("Style"), Description("Colour at the top of tall bars (gradient). Same as Color = one colour.")]
    public Color Color2 { get; set; } = Color.FromArgb(200, 120, 255);

    [Category("Style")]
    public Color PeakColor { get; set; } = Color.White;

    [Category("Style"), Description("Space between bars in pixels.")]
    public int Gap { get; set; } = 3;

    [Category("Style"), Description("Rounded bar ends.")]
    public bool Rounded { get; set; } = true;

    [Category("Style"), Description("Box behind the visualizer. Transparent = none.")]
    public Color Background { get; set; } = Color.Transparent;
}

/// <summary>The next few days' weather for Screen › Weather location, with icons.</summary>
public sealed class ForecastElement : LcdElement, ISizedElement
{
    [Category("Forecast"), Description("How many days to show, 1-7.")]
    public int Days { get; set; } = 5;

    [Category("Forecast"), Description("Start with today (otherwise tomorrow).")]
    public bool IncludeToday { get; set; } = true;

    [Category("Forecast"), Description("Draw only an icon of the weather right now (day or night), e.g. next to a temperature text.")]
    public bool IconOnly { get; set; }

    [Category("Forecast"), Description("Show the chance of rain under each day.")]
    public bool ShowRain { get; set; } = true;

    [Category("Forecast"), Description("Lay the days out side by side (off = one row per day).")]
    public bool Horizontal { get; set; } = true;

    [Category("Size")]
    public int Width { get; set; } = 560;

    [Category("Size")]
    public int Height { get; set; } = 180;

    [Category("Style"), Description("Text size in pixels (0 = automatic).")]
    public float FontSize { get; set; }

    [Category("Style")]
    public Color TextColor { get; set; } = Color.White;

    [Category("Style"), Description("Day names, low temperatures and rain.")]
    public Color MutedColor { get; set; } = Color.FromArgb(170, 180, 200);

    [Category("Style"), Description("Rain chance colour.")]
    public Color RainColor { get; set; } = Color.FromArgb(90, 170, 255);

    [Category("Style"), Description("Highlight behind today. Transparent = none.")]
    public Color TodayHighlight { get; set; } = Color.FromArgb(40, 255, 255, 255);

    [Category("Style"), Description("Box behind the forecast. Transparent = none.")]
    public Color Background { get; set; } = Color.FromArgb(70, 0, 0, 0);
}
