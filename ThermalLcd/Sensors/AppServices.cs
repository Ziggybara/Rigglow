using System.Globalization;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using Windows.Media.Control;

namespace ThermalLcd.Sensors;

/// <summary>Round-trip time to a host, measured every two seconds.</summary>
public static class PingService
{
    private static string _host = "";
    private static Task? _loop;
    private static float? _latest;

    public static float? LatestMs => _latest;
    public static string Host => _host;

    public static void Configure(string host)
    {
        _host = (host ?? "").Trim();
        _loop ??= Task.Run(LoopAsync);
    }

    private static async Task LoopAsync()
    {
        using var ping = new Ping();
        while (true)
        {
            var host = _host;
            if (host.Length == 0) { _latest = null; }
            else
            {
                try
                {
                    var reply = await ping.SendPingAsync(host, 1500);
                    _latest = reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
                }
                catch { _latest = null; }
            }
            await Task.Delay(1000);
        }
    }
}

/// <summary>Current weather from Open-Meteo (free, no account). Refreshed every 15 minutes.</summary>
public static class WeatherService
{
    /// <summary>One day of the forecast.</summary>
    public sealed record Day(DateTime Date, int Code, float High, float Low, int RainChance);

    public sealed record Weather(string Place, float Temp, float High, float Low, int Humidity, float Wind, int Code, bool IsDay, bool Fahrenheit,
        IReadOnlyList<Day> Days)
    {
        public string Unit => Fahrenheit ? "°F" : "°C";
        public string Description => Describe(Code);
        public string Emoji => Code switch
        {
            0 => IsDay ? "☀" : "🌙",
            1 => IsDay ? "🌤" : "🌙",
            2 => "⛅",
            3 => "☁",
            45 or 48 => "🌫",
            >= 51 and <= 57 => "🌦",
            >= 61 and <= 67 or >= 80 and <= 82 => "🌧",
            >= 71 and <= 77 or 85 or 86 => "🌨",
            >= 95 => "⛈",
            _ => "🌡",
        };
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static string _location = "";
    private static bool _fahrenheit;
    private static Task? _loop;
    private static readonly SemaphoreSlim Wake = new(0);

    public static Weather? Current { get; private set; }
    public static string? Error { get; private set; }

    static WeatherService() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("Rigglow/1.0");

    public static void Configure(string location, bool fahrenheit)
    {
        location = (location ?? "").Trim();
        bool changed = location != _location || fahrenheit != _fahrenheit;
        _location = location;
        _fahrenheit = fahrenheit;
        _loop ??= Task.Run(LoopAsync);
        if (changed)
        {
            Current = null;
            Wake.Release();
        }
    }

    private static async Task LoopAsync()
    {
        while (true)
        {
            var location = _location;
            if (location.Length > 0)
            {
                try
                {
                    Current = await FetchAsync(location, _fahrenheit);
                    Error = null;
                }
                catch (Exception ex) { Error = ex.Message; }
            }
            // Next refresh in 15 minutes (2 after a failure), or straight away when the settings change.
            await Wake.WaitAsync(TimeSpan.FromMinutes(Error == null ? 15 : 2));
            while (Wake.CurrentCount > 0) await Wake.WaitAsync();
        }
    }

    private static async Task<Weather> FetchAsync(string location, bool fahrenheit)
    {
        var inv = CultureInfo.InvariantCulture;
        var geo = await Http.GetStringAsync($"https://geocoding-api.open-meteo.com/v1/search?count=1&name={Uri.EscapeDataString(location)}");
        using var geoDoc = JsonDocument.Parse(geo);
        if (!geoDoc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
            throw new InvalidOperationException($"place “{location}” not found");
        var place = results[0];
        double lat = place.GetProperty("latitude").GetDouble(), lon = place.GetProperty("longitude").GetDouble();
        string name = place.GetProperty("name").GetString() ?? location;

        var url = string.Format(inv,
            "https://api.open-meteo.com/v1/forecast?latitude={0}&longitude={1}&timezone=auto&forecast_days=7" +
            "&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m,is_day" +
            "&daily=temperature_2m_max,temperature_2m_min,weather_code,precipitation_probability_max{2}",
            lat, lon, fahrenheit ? "&temperature_unit=fahrenheit" : "");
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        var cur = doc.RootElement.GetProperty("current");
        var daily = doc.RootElement.GetProperty("daily");
        var days = new List<Day>();
        var dates = daily.GetProperty("time");
        for (int i = 0; i < dates.GetArrayLength(); i++)
        {
            static float F(JsonElement a, int i) => a[i].ValueKind == JsonValueKind.Number ? a[i].GetSingle() : float.NaN;
            var rain = daily.GetProperty("precipitation_probability_max")[i];
            var code = daily.GetProperty("weather_code")[i];
            days.Add(new Day(DateTime.Parse(dates[i].GetString()!, inv),
                code.ValueKind == JsonValueKind.Number ? code.GetInt32() : -1,
                F(daily.GetProperty("temperature_2m_max"), i), F(daily.GetProperty("temperature_2m_min"), i),
                rain.ValueKind == JsonValueKind.Number ? (int)rain.GetDouble() : -1));
        }
        return new Weather(name,
            cur.GetProperty("temperature_2m").GetSingle(),
            daily.GetProperty("temperature_2m_max")[0].GetSingle(),
            daily.GetProperty("temperature_2m_min")[0].GetSingle(),
            (int)cur.GetProperty("relative_humidity_2m").GetDouble(),
            cur.GetProperty("wind_speed_10m").GetSingle(),
            cur.GetProperty("weather_code").GetInt32(),
            cur.GetProperty("is_day").GetInt32() == 1,
            fahrenheit,
            days);
    }

    public static string Describe(int code) => code switch
    {
        0 => "Clear",
        1 => "Mostly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        >= 51 and <= 55 => "Drizzle",
        56 or 57 => "Freezing drizzle",
        61 or 63 => "Rain",
        65 => "Heavy rain",
        66 or 67 => "Freezing rain",
        71 or 73 => "Snow",
        75 => "Heavy snow",
        77 => "Snow grains",
        80 or 81 => "Showers",
        82 => "Heavy showers",
        85 or 86 => "Snow showers",
        95 => "Thunderstorm",
        >= 96 => "Thunderstorm, hail",
        _ => "",
    };
}

/// <summary>What's playing in Windows' media controls (Spotify, browsers, media players), polled every second.</summary>
public static class MediaService
{
    public sealed record Track(string Title, string Artist, string Album, bool Playing, TimeSpan Position, TimeSpan Length);

    private static Task? _loop;
    private static Bitmap? _art;
    private static string _artKey = "";
    private static readonly object ArtLock = new();

    public static Track? Current { get; private set; }

    /// <summary>Playback progress in percent, when the player reports it.</summary>
    public static float? Progress =>
        Current is { Length.TotalSeconds: > 0 } t ? (float)Math.Clamp(t.Position.TotalSeconds / t.Length.TotalSeconds * 100, 0, 100) : null;

    public static void Start() => _loop ??= Task.Run(LoopAsync);

    /// <summary>Use the cover art under a lock (it can be replaced at any time by the poller).</summary>
    public static void WithArt(Action<Bitmap?> use)
    {
        lock (ArtLock) use(_art);
    }

    private static async Task LoopAsync()
    {
        GlobalSystemMediaTransportControlsSessionManager? manager = null;
        while (true)
        {
            try
            {
                manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                var session = manager.GetCurrentSession();
                if (session == null) { Current = null; SetArt(null, ""); }
                else
                {
                    var props = await session.TryGetMediaPropertiesAsync();
                    var info = session.GetPlaybackInfo();
                    var timeline = session.GetTimelineProperties();
                    bool playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                    // The reported position only updates now and then; move it along while playing.
                    var pos = timeline.Position;
                    if (playing && timeline.LastUpdatedTime.Year > 2000)
                        pos += DateTimeOffset.Now - timeline.LastUpdatedTime;
                    var length = timeline.EndTime - timeline.StartTime;
                    if (length > TimeSpan.Zero && pos > length) pos = length;
                    if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;

                    Current = new Track(props.Title ?? "", props.Artist ?? "", props.AlbumTitle ?? "", playing, pos, length);

                    var key = $"{props.Title}|{props.Artist}|{props.AlbumTitle}";
                    if (key != _artKey && props.Thumbnail != null)
                    {
                        using var stream = await props.Thumbnail.OpenReadAsync();
                        using var s = stream.AsStreamForRead();
                        using var img = Image.FromStream(s);
                        SetArt(new Bitmap(img), key);
                    }
                    else if (props.Thumbnail == null) SetArt(null, key);
                }
            }
            catch { /* player went away mid-call, or media controls unavailable: try again next second */ }
            await Task.Delay(1000);
        }
    }

    private static void SetArt(Bitmap? art, string key)
    {
        lock (ArtLock)
        {
            if (key == _artKey && art == null && _art == null) return;
            _art?.Dispose();
            _art = art;
            _artKey = key;
        }
    }
}
