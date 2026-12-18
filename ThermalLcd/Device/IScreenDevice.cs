namespace ThermalLcd.Device;

/// <summary>Which kind of screen an engine drives.</summary>
public enum ScreenKind
{
    /// <summary>Thermalright USB LCD (HID 0416:5302), JPEG frames.</summary>
    Thermalright,
    /// <summary>Turing Smart Screen 3.5" rev A (USB serial 1A86:5722, "USB35INCHIPSV2"), raw RGB565 rectangles.</summary>
    Turing35,
    /// <summary>NZXT Kraken Elite / Kraken round screen (USB 1E71:3012 and family), raw pictures into its memory.</summary>
    Kraken,
}

/// <summary>Per-frame settings the device may use.</summary>
/// <param name="Quality">JPEG quality, for screens that take JPEG.</param>
/// <param name="Backlight">Backlight 0-100, for screens with their own brightness control.</param>
public readonly record struct FrameOptions(int Quality, int Backlight);

/// <summary>A frame ready to send, produced on the drawing thread. <see cref="Bytes"/> is for the stats line.</summary>
public abstract class ScreenFrame
{
    public abstract int Bytes { get; }
}

/// <summary>A connected screen.</summary>
public interface IScreenDevice : IDisposable
{
    /// <summary>Panel size before rotation; empty when the model isn't recognised.</summary>
    Size NativeSize { get; }

    /// <summary>For the status bar, e.g. "1280×480 (type 0x80)".</summary>
    string Description { get; }

    /// <summary>
    /// Turn a rendered frame (already rotated and dimmed, at <see cref="NativeSize"/>) into what goes over the wire.
    /// Called on the drawing thread, in order; every frame returned is sent. Null = nothing to send (unchanged).
    /// </summary>
    ScreenFrame? Prepare(Bitmap native, FrameOptions options);

    /// <summary>Send a prepared frame. Called on the sending thread, one at a time, in order.</summary>
    Task SendAsync(ScreenFrame frame, CancellationToken ct);
}

public static class ScreenDevices
{
    public static async Task<IScreenDevice> OpenAsync(ScreenKind kind, CancellationToken ct, bool valuesOnly = false) => kind switch
    {
        ScreenKind.Turing35 when valuesOnly => await ValueScreen.OpenAsync(ct),
        ScreenKind.Turing35 => await TuringDevice.OpenAsync(ct),
        ScreenKind.Kraken => await KrakenScreen.OpenAsync(ct),
        _ => await LcdDevice.OpenAsync(ct),
    };

    public static string DisplayName(ScreenKind kind) => kind switch
    {
        ScreenKind.Turing35 => "3.5\" screen",
        ScreenKind.Kraken => "Kraken screen",
        _ => "Thermalright",
    };
}
