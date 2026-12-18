using System.ComponentModel;
using System.Text;
using ThermalLcd.Layout;

namespace ThermalLcd.UI;

/// <summary>
/// Shows property names in the settings panel as words ("BlankAfterIdleMinutes" → "Blank after idle minutes")
/// without renaming anything in the saved layout. Register once with <see cref="Register"/>.
/// </summary>
public static class FriendlyNames
{
    private static readonly Dictionary<string, string> Special = new()
    {
        ["SensorId"] = "Sensor",
        ["Sensor2Id"] = "Second sensor",
        ["Color2"] = "Second colour",
        ["Fps"] = "FPS",
        ["JpegQuality"] = "JPEG quality",
        ["FfmpegPath"] = "ffmpeg path",
        ["ImagePath"] = "Image file",
        ["VideoPath"] = "Video file",
        ["Path"] = "File",
        ["BackgroundColor"] = "Background colour",
        ["Color"] = "Colour",
        ["LabelColor"] = "Label colour",
        ["TrackColor"] = "Track colour",
        ["WarnColor"] = "Warning colour",
        ["CriticalColor"] = "Critical colour",
        ["ValueColors"] = "Value colours",
        ["WarnAt"] = "Warning at",
        ["Snap"] = "Snap while dragging",
        ["PageSeconds"] = "Seconds per page",
        ["GamePrograms"] = "Game programs",
        ["PeakColor"] = "Peak colour",
        ["UnplayedColor"] = "Unplayed colour",
        ["ShowProgress"] = "Show song progress",
        ["TextColor"] = "Text colour",
        ["MutedColor"] = "Muted colour",
        ["RainColor"] = "Rain colour",
        ["MinHz"] = "Lowest frequency (Hz)",
        ["MaxHz"] = "Highest frequency (Hz)",
        ["Sensitivity"] = "Sensitivity (dB)",
        ["OpenRgbPath"] = "OpenRGB path",
        ["StartOpenRgb"] = "Start OpenRGB",
        ["FollowScreenDimming"] = "Follow screen dimming",
        ["X"] = "X",
        ["Y"] = "Y",
    };

    public static void Register()
    {
        foreach (var t in new[]
                 {
                     typeof(ScreenSettings), typeof(ColorRule), typeof(TextElement), typeof(IconElement), typeof(ImageElement),
                     typeof(VideoElement), typeof(GraphElement), typeof(GaugeElement), typeof(AlbumArtElement),
                     typeof(VisualizerElement), typeof(ForecastElement),
                     typeof(Lighting.LightingConfig),
                 })
            TypeDescriptor.AddProvider(new Provider(TypeDescriptor.GetProvider(t)), t);
    }

    public static string For(string name)
    {
        if (Special.TryGetValue(name, out var s)) return s;
        var sb = new StringBuilder(name.Length + 8);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (i > 0 && char.IsUpper(c) && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])))
                sb.Append(' ').Append(char.ToLowerInvariant(c));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private sealed class Provider(TypeDescriptionProvider parent) : TypeDescriptionProvider(parent)
    {
        public override ICustomTypeDescriptor? GetTypeDescriptor(Type objectType, object? instance) =>
            new Descriptor(base.GetTypeDescriptor(objectType, instance));
    }

    private sealed class Descriptor(ICustomTypeDescriptor? parent) : CustomTypeDescriptor(parent)
    {
        public override PropertyDescriptorCollection GetProperties() => Wrap(base.GetProperties());
        public override PropertyDescriptorCollection GetProperties(Attribute[]? attributes) => Wrap(base.GetProperties(attributes));

        private static PropertyDescriptorCollection Wrap(PropertyDescriptorCollection props) =>
            new([.. props.Cast<PropertyDescriptor>().Select(p => (PropertyDescriptor)new Named(p))]);
    }

    /// <summary>Option names shown differently from their saved name ("Rotate180" → "180°").</summary>
    private static readonly Dictionary<string, string> ValueWords = new()
    {
        ["Rotate90"] = "90°",
        ["Rotate180"] = "180°",
        ["Rotate270"] = "270°",
        ["Center"] = "Centre",
    };

    /// <summary>Yes/no settings read On/Off and options read as words; anything with its own converter keeps it.</summary>
    private static TypeConverter FriendlyConverter(PropertyDescriptor p)
    {
        var c = p.Converter;
        if (p.PropertyType == typeof(bool) && c.GetType() == typeof(BooleanConverter)) return OnOff;
        if (p.PropertyType.IsEnum && c.GetType() == typeof(EnumConverter) && !p.PropertyType.IsDefined(typeof(FlagsAttribute), false))
            return EnumWords.GetOrAdd(p.PropertyType, t => new WordsEnumConverter(t));
        return c;
    }

    private static readonly OnOffConverter OnOff = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, WordsEnumConverter> EnumWords = new();

    private sealed class OnOffConverter : BooleanConverter
    {
        public override object? ConvertTo(ITypeDescriptorContext? context, System.Globalization.CultureInfo? culture, object? value, Type destinationType) =>
            destinationType == typeof(string) && value is bool b ? (b ? "On" : "Off") : base.ConvertTo(context, culture, value, destinationType);

        public override object? ConvertFrom(ITypeDescriptorContext? context, System.Globalization.CultureInfo? culture, object value) =>
            value is string s && (s.Equals("On", StringComparison.OrdinalIgnoreCase) || s.Equals("Off", StringComparison.OrdinalIgnoreCase))
                ? s.Equals("On", StringComparison.OrdinalIgnoreCase)
                : base.ConvertFrom(context, culture, value);
    }

    private sealed class WordsEnumConverter(Type type) : EnumConverter(type)
    {
        private static string Words(string name) => ValueWords.TryGetValue(name, out var v) ? v : For(name);

        public override object? ConvertTo(ITypeDescriptorContext? context, System.Globalization.CultureInfo? culture, object? value, Type destinationType) =>
            destinationType == typeof(string) && value != null && value.GetType() == EnumType ? Words(value.ToString()!) : base.ConvertTo(context, culture, value, destinationType);

        public override object? ConvertFrom(ITypeDescriptorContext? context, System.Globalization.CultureInfo? culture, object value)
        {
            if (value is string s)
                foreach (var name in Enum.GetNames(EnumType))
                    if (Words(name).Equals(s.Trim(), StringComparison.OrdinalIgnoreCase)) return Enum.Parse(EnumType, name);
            return base.ConvertFrom(context, culture, value);
        }
    }

    /// <summary>Same property, friendlier label.</summary>
    private sealed class Named(PropertyDescriptor inner) : PropertyDescriptor(inner)
    {
        public override string DisplayName => For(inner.Name);
        public override Type ComponentType => inner.ComponentType;
        public override bool IsReadOnly => inner.IsReadOnly;
        public override Type PropertyType => inner.PropertyType;
        public override TypeConverter Converter => FriendlyConverter(inner);
        public override bool CanResetValue(object component) => inner.CanResetValue(component);
        public override object? GetValue(object? component) => inner.GetValue(component);
        public override void ResetValue(object component) => inner.ResetValue(component);
        public override void SetValue(object? component, object? value) => inner.SetValue(component, value);
        public override bool ShouldSerializeValue(object component) => inner.ShouldSerializeValue(component);
        public override object? GetEditor(Type editorBaseType) => inner.GetEditor(editorBaseType);
        public override bool SupportsChangeEvents => inner.SupportsChangeEvents;
        public override void AddValueChanged(object component, EventHandler handler) => inner.AddValueChanged(component, handler);
        public override void RemoveValueChanged(object component, EventHandler handler) => inner.RemoveValueChanged(component, handler);
    }
}
