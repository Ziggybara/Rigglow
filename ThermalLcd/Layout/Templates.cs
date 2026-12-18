namespace ThermalLcd.Layout;

/// <summary>
/// Ready-made blocks of items. Positions are relative to the block's top-left corner; the editor offsets them
/// to where you add the block and groups them. Sensors are filled in automatically via the items' AutoSensor key.
/// </summary>
public sealed record LayoutTemplate(string Name, string Description, Func<List<LcdElement>> Create, string Category = "");

public static class Templates
{
    private static readonly Color Muted = Color.FromArgb(170, 180, 200);
    private static readonly Color Orange = Color.FromArgb(255, 140, 60);
    private static readonly Color Green = Color.FromArgb(90, 200, 120);
    private static readonly Color Cyan = Color.FromArgb(80, 190, 255);
    private static readonly Color Purple = Color.FromArgb(180, 140, 255);
    private static readonly Color Yellow = Color.FromArgb(255, 210, 70);

    private static ColorRule Hot => ColorRule.Above(75, 88);
    private static ColorRule Busy => ColorRule.Above(80, 95);

    private static TextElement Label(string text, int x, int y, float size = 20) =>
        new() { Name = text, Template = text, X = x, Y = y, FontSize = size, Bold = false, Color = Muted };

    private static TextElement Value(string name, string template, string sensor, int x, int y, float size, Color color,
        int decimals = 0, ColorRule? rule = null) =>
        new()
        {
            Name = name, Template = template, AutoSensor = sensor, X = x, Y = y, FontSize = size, Color = color,
            Decimals = decimals, ValueColors = rule ?? new(),
        };

    private static IconElement Icon(string name, string glyph, int x, int y, float size, Color color) =>
        new() { Name = name, Glyph = glyph, X = x, Y = y, Size = size, Color = color };

    private static GraphElement Graph(string name, string sensor, int x, int y, int w, int h, Color color,
        bool percent, string? sensor2 = null, Color? color2 = null, ColorRule? rule = null, string title = "", bool values = true) =>
        new()
        {
            Name = name, Title = title, ShowValues = values, AutoSensor = sensor, AutoSensor2 = sensor2, X = x, Y = y, Width = w, Height = h, Color = color,
            Color2 = color2 ?? Orange, AutoRange = !percent, Min = 0, Max = 100, ValueColors = rule ?? new(),
        };

    private static GaugeElement Gauge(string name, string sensor, int x, int y, int w, int h, GaugeStyle style, Color color,
        string label = "{value}{unit}", ColorRule? rule = null, float max = 100) =>
        new()
        {
            Name = name, AutoSensor = sensor, X = x, Y = y, Width = w, Height = h, Style = style, Color = color,
            Label = label, ValueColors = rule ?? new(), Max = max, Thickness = style == GaugeStyle.Bar ? 0 : Math.Max(8, w / 11f),
        };

    public static IReadOnlyList<LayoutTemplate> All { get; } =
    [
        // ----- text blocks -----
        new("Network speed", "Download and upload speed with arrow icons (busiest network adapter).", () =>
        [
            Icon("Download icon", "E896", 0, 4, 40, Cyan),
            Value("Download speed", "{auto}", "net-down", 52, 0, 34, Cyan),
            Icon("Upload icon", "E898", 0, 58, 40, Orange),
            Value("Upload speed", "{auto}", "net-up", 52, 54, 34, Orange),
        ], "Text"),

        new("Network speed (Mbit/s)", "Like Network speed, but in bits per second as ISPs quote it.", () =>
        [
            Icon("Download icon", "E896", 0, 4, 40, Cyan),
            Value("Download speed", "{bits}", "net-down", 52, 0, 34, Cyan),
            Icon("Upload icon", "E898", 0, 58, 40, Orange),
            Value("Upload speed", "{bits}", "net-up", 52, 54, 34, Orange),
        ], "Text"),

        new("CPU", "CPU temperature (turns orange/red when hot), load and clock.", () =>
        [
            Label("CPU", 0, 0),
            Value("CPU temp", "{value}{unit}", "cpu-temp", 0, 26, 54, Orange, rule: Hot),
            Value("CPU load", "{value}{unit} load", "cpu-load", 0, 96, 22, Color.White),
            Value("CPU clock", "{value}{unit}", "cpu-clock", 0, 126, 22, Color.White),
        ], "Text"),

        new("GPU", "GPU temperature (turns orange/red when hot), load and memory used.", () =>
        [
            Label("GPU", 0, 0),
            Value("GPU temp", "{value}{unit}", "gpu-temp", 0, 26, 54, Green, rule: Hot),
            Value("GPU load", "{value}{unit} load", "gpu-load", 0, 96, 22, Color.White),
            Value("GPU memory", "{auto} VRAM", "gpu-mem", 0, 126, 22, Color.White),
        ], "Text"),

        new("Memory", "RAM usage percentage and amount used.", () =>
        [
            Label("RAM", 0, 0),
            Value("RAM load", "{value}{unit}", "ram-load", 0, 26, 54, Purple, rule: Busy),
            Value("RAM used", "{auto} used", "ram-used", 0, 96, 22, Color.White),
        ], "Text"),

        new("Clock & date", "Large time with the date underneath.", () =>
        [
            new TextElement { Name = "Time", Template = "{time:HH:mm}", X = 0, Y = 0, FontSize = 96 },
            new TextElement { Name = "Date", Template = "{date:dddd d MMMM}", X = 4, Y = 120, FontSize = 24, Bold = false, Color = Muted },
        ], "Time"),

        new("World clocks", "Time in three cities. Change a city via each time's Time zone setting (and its label text).", () =>
        [
            .. WorldClock("London", 90), .. WorldClock("New York", 290), .. WorldClock("Tokyo", 490),
        ], "Time"),

        new("Power draw", "CPU and GPU power with a lightning icon.", () =>
        [
            Icon("Power icon", "E945", 0, 6, 48, Yellow),
            Value("CPU power", "CPU {value}{unit}", "cpu-power", 60, 0, 28, Color.White),
            Value("GPU power", "GPU {value}{unit}", "gpu-power", 60, 36, 28, Color.White),
        ], "Text"),

        new("Disk activity", "Read and write speed of a drive (switch drives via each item's Sensor setting).", () =>
        [
            Label("DISK", 0, 0),
            Value("Disk read", "R  {auto}", "disk-read", 0, 28, 28, Cyan),
            Value("Disk write", "W  {auto}", "disk-write", 0, 66, 28, Orange),
        ], "Text"),

        new("Fan speed", "First spinning fan reported by the motherboard or GPU (needs admin for most boards).", () =>
        [
            Icon("Fan icon", "E895", 0, 2, 40, Cyan),
            Value("Fan speed", "{value} RPM", "fan", 52, 0, 32, Color.White),
        ], "Text"),

        new("FPS counter", "Frames per second from the graphics driver (shows -- outside fullscreen games), with a graph.", () =>
        [
            Icon("FPS icon", "E7FC", 0, 4, 40, Green),
            Value("FPS", "{value} FPS", "fps", 54, 0, 40, Color.White, rule: ColorRule.Under(60, 30)),
            Graph("FPS graph", "fps", 0, 60, 300, 90, Green, percent: false, rule: ColorRule.Under(60, 30), values: false),
        ], "Text"),

        new("Ping", "Latency to the Ping host (Screen › Network), green / orange / red.", () =>
        [
            Icon("Ping icon", "E701", 0, 2, 36, Cyan),
            Value("Ping", "{value} ms", "ping", 48, 0, 32, Green, rule: ColorRule.Above(60, 120)),
        ], "Text"),

        new("Weather", "Current weather for Screen › Weather location (set that first).", () =>
        [
            new TextElement { Name = "Weather icon", Template = "{weather:emoji}", FontFamily = "Segoe UI Emoji", FontSize = 64, Bold = false, X = 0, Y = 0, Shadow = false },
            new TextElement { Name = "Weather temp", Template = "{weather:temp}", FontSize = 48, X = 96, Y = 0 },
            new TextElement { Name = "Weather desc", Template = "{weather:desc}", FontSize = 22, Bold = false, Color = Muted, X = 98, Y = 62 },
            new TextElement { Name = "Weather high/low", Template = "H {weather:high}  L {weather:low}  ·  {weather:place}", FontSize = 18, Bold = false, Color = Muted, X = 2, Y = 100 },
        ], "Weather"),

        new("Weather forecast", "The next five days with icons, highs / lows and chance of rain (set Screen › Weather location first).", () =>
        [
            new ForecastElement { Name = "Weather forecast", X = 0, Y = 0 },
        ], "Weather"),

        new("Weather + forecast", "Current weather on the left, the coming days on the right.", () =>
        [
            new ForecastElement { Name = "Weather icon", X = 0, Y = 0, Width = 130, Height = 130, IconOnly = true, Background = Color.Transparent },
            new TextElement { Name = "Weather temp", Template = "{weather:temp}", FontSize = 52, X = 136, Y = 6 },
            new TextElement { Name = "Weather desc", Template = "{weather:desc}", FontSize = 20, Bold = false, Color = Muted, X = 140, Y = 72, MaxWidth = 200 },
            new TextElement { Name = "Weather place", Template = "{weather:place}", FontSize = 16, Bold = false, Color = Muted, X = 140, Y = 100, MaxWidth = 200 },
            new ForecastElement { Name = "Weather forecast", X = 350, Y = 0, Width = 480, Height = 150, Days = 4, IncludeToday = false },
        ], "Weather"),

        // ----- graphs -----
        new("CPU load graph", "CPU load over the last minute.", () =>
        [
            Graph("CPU load graph", "cpu-load", 0, 0, 380, 150, Cyan, percent: true, rule: Busy, title: "CPU load"),
        ], "Graphs"),

        new("GPU load graph", "GPU load over the last minute.", () =>
        [
            Graph("GPU load graph", "gpu-load", 0, 0, 380, 150, Green, percent: true, rule: Busy, title: "GPU load"),
        ], "Graphs"),

        new("Temperature graph", "CPU and GPU temperatures over the last two minutes.", () =>
        [
            new GraphElement
            {
                Name = "Temperature graph", Title = "CPU / GPU temp", AutoSensor = "cpu-temp", AutoSensor2 = "gpu-temp", Seconds = 120, Style = GraphStyle.Line,
                AutoRange = false, Min = 20, Max = 100, X = 0, Y = 0, Width = 380, Height = 150, Color = Orange, Color2 = Green,
            },
        ], "Graphs"),

        new("Network graph", "Download (blue) and upload (orange) over the last minute.", () =>
        [
            Graph("Network graph", "net-down", 0, 0, 380, 150, Cyan, percent: false, sensor2: "net-up", color2: Orange, title: "Network ↓↑"),
        ], "Graphs"),

        new("Ping graph", "Latency to the Ping host over the last two minutes; gaps are lost pings.", () =>
        [
            new GraphElement
            {
                Name = "Ping graph", Title = "Ping", AutoSensor = "ping", Seconds = 120, Style = GraphStyle.Area, X = 0, Y = 0, Width = 380, Height = 150,
                Color = Green, ValueColors = ColorRule.Above(60, 120),
            },
        ], "Graphs"),

        // ----- gauges -----
        new("CPU gauge", "Arc gauge of CPU load with the temperature underneath.", () =>
        [
            Gauge("CPU load gauge", "cpu-load", 0, 0, 170, 170, GaugeStyle.Arc, Cyan, rule: Busy),
            new TextElement { Name = "CPU gauge label", Template = "CPU", X = 85, Y = 118, Align = TextAlignment.Center, FontSize = 18, Bold = false, Color = Muted },
            Center(Value("CPU temp", "{value}{unit}", "cpu-temp", 85, 170, 26, Orange, rule: Hot)),
        ], "Gauges"),

        new("GPU gauge", "Arc gauge of GPU load with the temperature underneath.", () =>
        [
            Gauge("GPU load gauge", "gpu-load", 0, 0, 170, 170, GaugeStyle.Arc, Green, rule: Busy),
            new TextElement { Name = "GPU gauge label", Template = "GPU", X = 85, Y = 118, Align = TextAlignment.Center, FontSize = 18, Bold = false, Color = Muted },
            Center(Value("GPU temp", "{value}{unit}", "gpu-temp", 85, 170, 26, Green, rule: Hot)),
        ], "Gauges"),

        new("Temperature rings", "CPU and GPU temperatures as rings that change colour when hot.", () =>
        [
            Gauge("CPU temp ring", "cpu-temp", 0, 0, 150, 150, GaugeStyle.Ring, Orange, rule: Hot),
            new TextElement { Name = "CPU ring label", Template = "CPU", X = 75, Y = 156, Align = TextAlignment.Center, FontSize = 18, Bold = false, Color = Muted },
            Gauge("GPU temp ring", "gpu-temp", 180, 0, 150, 150, GaugeStyle.Ring, Green, rule: Hot),
            new TextElement { Name = "GPU ring label", Template = "GPU", X = 255, Y = 156, Align = TextAlignment.Center, FontSize = 18, Bold = false, Color = Muted },
        ], "Gauges"),

        new("Usage bars", "RAM, VRAM, CPU and GPU usage as bars.", () =>
        [
            Label("CPU", 0, 0, 18), Gauge("CPU bar", "cpu-load", 64, 4, 260, 18, GaugeStyle.Bar, Cyan, "", Busy), Value("CPU %", "{value}%", "cpu-load", 334, 0, 18, Color.White),
            Label("GPU", 0, 32, 18), Gauge("GPU bar", "gpu-load", 64, 36, 260, 18, GaugeStyle.Bar, Green, "", Busy), Value("GPU %", "{value}%", "gpu-load", 334, 32, 18, Color.White),
            Label("RAM", 0, 64, 18), Gauge("RAM bar", "ram-load", 64, 68, 260, 18, GaugeStyle.Bar, Purple, "", Busy), Value("RAM %", "{value}%", "ram-load", 334, 64, 18, Color.White),
            Label("VRAM", 0, 96, 18), Gauge("VRAM bar", "vram-load", 64, 100, 260, 18, GaugeStyle.Bar, Yellow, "", Busy), Value("VRAM %", "{value}%", "vram-load", 334, 96, 18, Color.White),
        ], "Gauges"),

        // ----- media -----
        new("Now playing", "Album art, song, artist and a progress bar (Spotify, browsers, media players).", () =>
        [
            new AlbumArtElement { Name = "Album art", X = 0, Y = 0, Width = 140, Height = 140 },
            new TextElement { Name = "Song title", Template = "{media:title}", X = 160, Y = 14, FontSize = 30, MaxWidth = 420 },
            new TextElement { Name = "Artist", Template = "{media:artist}", X = 160, Y = 58, FontSize = 22, Bold = false, Color = Muted, MaxWidth = 420 },
            WithTrack(Gauge("Song progress", "media-progress", 160, 108, 420, 8, GaugeStyle.Bar, Color.White, "")),
            new TextElement { Name = "Song time", Template = "{media:time}", X = 580, Y = 120, Align = TextAlignment.Right, FontSize = 16, Bold = false, Color = Muted },
        ], "Media"),

        new("Audio visualizer", "Bars that move to whatever your PC is playing (any app).", () =>
        [
            new VisualizerElement { Name = "Audio visualizer", X = 0, Y = 0, Width = 600, Height = 160 },
        ], "Media"),

        new("Audio visualizer (mirror)", "Mirrored bars from the middle, like a sound wave.", () =>
        [
            new VisualizerElement { Name = "Audio visualizer", Style = VisualizerStyle.Mirror, Bars = 64, Gap = 2, Peaks = false, X = 0, Y = 0, Width = 600, Height = 160, Color = Cyan, Color2 = Purple },
        ], "Media"),

        new("Visualizer progress bar", "A wide visualizer that fills up as the song plays, with the time underneath.", () =>
        [
            new VisualizerElement
            {
                Name = "Song progress visualizer", X = 0, Y = 0, Width = 600, Height = 90, Style = VisualizerStyle.Mirror, Bars = 72, Gap = 2,
                Peaks = false, ShowProgress = true,
            },
            new TextElement { Name = "Song position", Template = "{media:position}", X = 0, Y = 96, FontSize = 16, Bold = false, Color = Muted },
            new TextElement { Name = "Song length", Template = "{media:length}", X = 600, Y = 96, Align = TextAlignment.Right, FontSize = 16, Bold = false, Color = Muted },
        ], "Media"),

        new("Now playing + visualizer", "Song, artist and art; the visualizer underneath doubles as the progress bar.", () =>
        [
            new AlbumArtElement { Name = "Album art", X = 0, Y = 0, Width = 140, Height = 140 },
            new TextElement { Name = "Song title", Template = "{media:title}", X = 160, Y = 8, FontSize = 30, MaxWidth = 440 },
            new TextElement { Name = "Artist", Template = "{media:artist}", X = 160, Y = 50, FontSize = 22, Bold = false, Color = Muted, MaxWidth = 440 },
            new VisualizerElement
            {
                Name = "Song progress visualizer", X = 160, Y = 84, Width = 440, Height = 48, Style = VisualizerStyle.Mirror, Bars = 56, Gap = 2,
                Peaks = false, ShowProgress = true, PeakColor = Color.White,
            },
            new TextElement { Name = "Song time", Template = "{media:time}", X = 600, Y = 136, Align = TextAlignment.Right, FontSize = 16, Bold = false, Color = Muted },
        ], "Media"),
    ];

    private static TextElement[] WorldClock(string city, int centre) =>
    [
        new() { Name = city + " label", Template = city.ToUpperInvariant(), X = centre, Y = 0, Align = TextAlignment.Center, FontSize = 18, Bold = false, Color = Muted },
        new() { Name = city + " time", Template = "{time:HH:mm}", TimeZone = city, X = centre, Y = 22, Align = TextAlignment.Center, FontSize = 52 },
        new() { Name = city + " date", Template = "{date:ddd d MMM}", TimeZone = city, X = centre, Y = 90, Align = TextAlignment.Center, FontSize = 18, Bold = false, Color = Muted },
    ];

    private static TextElement Center(TextElement t)
    {
        t.Align = TextAlignment.Center;
        return t;
    }

    private static GaugeElement WithTrack(GaugeElement g)
    {
        g.TrackColor = Color.FromArgb(60, 255, 255, 255);
        return g;
    }
}
