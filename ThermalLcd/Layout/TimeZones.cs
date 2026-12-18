using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ThermalLcd.Layout;

/// <summary>
/// Turns what you type in a Time zone setting into a zone: a city ("Tokyo"), an IANA name ("Asia/Tokyo"),
/// a Windows name ("Tokyo Standard Time") or a fixed offset ("UTC+5:30"). Daylight saving is handled by Windows.
/// </summary>
public static partial class TimeZones
{
    /// <summary>Cities offered in the drop-down, with their IANA zone.</summary>
    public static readonly (string City, string Zone)[] Cities =
    [
        ("London", "Europe/London"), ("Dublin", "Europe/Dublin"), ("Lisbon", "Europe/Lisbon"),
        ("Paris", "Europe/Paris"), ("Berlin", "Europe/Berlin"), ("Amsterdam", "Europe/Amsterdam"), ("Madrid", "Europe/Madrid"),
        ("Rome", "Europe/Rome"), ("Stockholm", "Europe/Stockholm"), ("Warsaw", "Europe/Warsaw"), ("Prague", "Europe/Prague"),
        ("Vienna", "Europe/Vienna"), ("Zurich", "Europe/Zurich"), ("Athens", "Europe/Athens"), ("Helsinki", "Europe/Helsinki"),
        ("Riga", "Europe/Riga"), ("Vilnius", "Europe/Vilnius"), ("Tallinn", "Europe/Tallinn"), ("Kyiv", "Europe/Kyiv"),
        ("Istanbul", "Europe/Istanbul"), ("Moscow", "Europe/Moscow"),
        ("Dubai", "Asia/Dubai"), ("Tehran", "Asia/Tehran"), ("Karachi", "Asia/Karachi"), ("Mumbai", "Asia/Kolkata"),
        ("Delhi", "Asia/Kolkata"), ("Kathmandu", "Asia/Kathmandu"), ("Dhaka", "Asia/Dhaka"), ("Bangkok", "Asia/Bangkok"),
        ("Jakarta", "Asia/Jakarta"), ("Singapore", "Asia/Singapore"), ("Hong Kong", "Asia/Hong_Kong"), ("Shanghai", "Asia/Shanghai"),
        ("Beijing", "Asia/Shanghai"), ("Taipei", "Asia/Taipei"), ("Manila", "Asia/Manila"), ("Seoul", "Asia/Seoul"), ("Tokyo", "Asia/Tokyo"),
        ("Perth", "Australia/Perth"), ("Adelaide", "Australia/Adelaide"), ("Brisbane", "Australia/Brisbane"),
        ("Sydney", "Australia/Sydney"), ("Melbourne", "Australia/Melbourne"), ("Auckland", "Pacific/Auckland"),
        ("Honolulu", "Pacific/Honolulu"), ("Anchorage", "America/Anchorage"), ("Los Angeles", "America/Los_Angeles"),
        ("San Francisco", "America/Los_Angeles"), ("Seattle", "America/Los_Angeles"), ("Vancouver", "America/Vancouver"),
        ("Phoenix", "America/Phoenix"), ("Denver", "America/Denver"), ("Chicago", "America/Chicago"), ("Dallas", "America/Chicago"),
        ("Mexico City", "America/Mexico_City"), ("Toronto", "America/Toronto"), ("New York", "America/New_York"),
        ("Miami", "America/New_York"), ("Bogotá", "America/Bogota"), ("Lima", "America/Lima"), ("Santiago", "America/Santiago"),
        ("Buenos Aires", "America/Argentina/Buenos_Aires"), ("São Paulo", "America/Sao_Paulo"),
        ("Reykjavik", "Atlantic/Reykjavik"), ("Cairo", "Africa/Cairo"), ("Lagos", "Africa/Lagos"),
        ("Nairobi", "Africa/Nairobi"), ("Johannesburg", "Africa/Johannesburg"), ("UTC", "UTC"),
    ];

    private static readonly Dictionary<string, TimeZoneInfo?> Cache = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(?:UTC|GMT)?\s*([+-])\s*(\d{1,2})(?::?(\d{2}))?$", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetRegex();

    /// <summary>The zone for <paramref name="text"/>, or null if empty (this PC's zone) or not recognised.</summary>
    public static TimeZoneInfo? Find(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(text, out var cached)) return cached;
            var zone = Resolve(text);
            Cache[text] = zone;
            return zone;
        }
    }

    private static TimeZoneInfo? Resolve(string text)
    {
        foreach (var (city, zone) in Cities)
            if (string.Equals(city, text, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Fold(city), Fold(text), StringComparison.OrdinalIgnoreCase))
                return TryId(zone);
        if (TryId(text) is { } byId) return byId;
        if (TryId(text.Replace(' ', '_')) is { } underscored) return underscored; // "America/New York"

        var m = OffsetRegex().Match(text);
        if (m.Success)
        {
            var offset = new TimeSpan(int.Parse(m.Groups[2].Value), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0, 0);
            if (m.Groups[1].Value == "-") offset = -offset;
            if (offset.Duration() <= TimeSpan.FromHours(14))
                return TimeZoneInfo.CreateCustomTimeZone(text, offset, text, text);
        }
        return null;
    }

    private static TimeZoneInfo? TryId(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { return null; }
    }

    /// <summary>"São Paulo" matches "Sao Paulo".</summary>
    private static string Fold(string s) =>
        string.Concat(s.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));

    /// <summary>The current time in <paramref name="zoneText"/> (this PC's time when empty or unknown).</summary>
    public static DateTime Now(string? zoneText) =>
        Find(zoneText) is { } zone ? TimeZoneInfo.ConvertTime(DateTime.UtcNow, zone) : DateTime.Now;
}

/// <summary>Drop-down of cities for a Time zone setting; anything else can still be typed.</summary>
public sealed class TimeZoneNameConverter : StringConverter
{
    public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
    public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context) => false;

    public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context) =>
        new(new[] { "" }.Concat(TimeZones.Cities.Select(c => c.City).OrderBy(c => c, StringComparer.CurrentCulture)).ToArray());
}
