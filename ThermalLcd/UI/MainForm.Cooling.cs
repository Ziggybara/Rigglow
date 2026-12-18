using ThermalLcd.Layout;

namespace ThermalLcd.UI;

/// <summary>The NZXT Kraken: pump and fan curves (its screen is one of the screen slots).</summary>
public sealed partial class MainForm
{
    private CoolingForm? _coolingForm;

    public static readonly string KrakenLayoutPath =
        SettingsFiles.PathOf("layout-kraken.json");

    private void ShowCooling()
    {
        if (!Visible) ShowFromTray();
        if (_coolingForm is { IsDisposed: false })
        {
            _coolingForm.Activate();
            return;
        }
        _coolingForm = new CoolingForm { Owner = this, Icon = Icon };
        _coolingForm.Show(this);
    }

    /// <summary>A first layout for the Kraken's round 640×640 screen: liquid temperature in a ring, CPU and GPU below, the time.</summary>
    internal static LayoutConfig CreateDefaultKraken()
    {
        var muted = Color.FromArgb(170, 180, 200);
        var cfg = new LayoutConfig
        {
            Screen = new ScreenSettings
            {
                BackgroundColor = Color.FromArgb(10, 12, 20),
                FallbackWidth = 640, FallbackHeight = 640,
                Fps = 5, Rotation = ScreenRotation.None, AutoSensorRepairDone = true,
            },
        };
        cfg.Elements.AddRange(
        [
            new GaugeElement
            {
                Name = "Liquid ring", AutoSensor = "liquid-temp", X = 20, Y = 20, Width = 600, Height = 600, Style = GaugeStyle.Ring,
                Color = Color.FromArgb(80, 170, 255), Thickness = 26, Min = 20, Max = 50, Label = "", ValueColors = ColorRule.Above(38, 44),
                Group = "Liquid",
            },
            new TextElement { Name = "Liquid", Template = "{value:0.0}°", AutoSensor = "liquid-temp", X = 320, Y = 150, FontSize = 150, Align = TextAlignment.Center, Group = "Liquid" },
            new TextElement { Name = "Liquid label", Template = "LIQUID", X = 320, Y = 345, FontSize = 30, Bold = false, Color = muted, Align = TextAlignment.Center, Group = "Liquid" },
            new TextElement { Name = "CPU", Template = "CPU {value}°", AutoSensor = "cpu-temp", X = 225, Y = 420, FontSize = 36, Align = TextAlignment.Center, Group = "Temperatures" },
            new TextElement { Name = "GPU", Template = "GPU {value}°", AutoSensor = "gpu-temp", X = 415, Y = 420, FontSize = 36, Align = TextAlignment.Center, Group = "Temperatures" },
            new TextElement { Name = "Time", Template = "{time:HH:mm}", X = 320, Y = 490, FontSize = 40, Bold = false, Color = muted, Align = TextAlignment.Center },
        ]);
        return cfg;
    }
}
