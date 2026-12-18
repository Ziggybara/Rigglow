using ThermalLcd.Device;
using ThermalLcd.Layout;

namespace ThermalLcd.UI;

/// <summary>
/// Several screens in one app: each has its own layout file, engine (connection + drawing loop) and undo history.
/// All engines run all the time; the editor shows and edits one of them, picked in the toolbar.
/// </summary>
public sealed partial class MainForm
{
    private sealed class ScreenSlot(ScreenKind kind, string path, LayoutConfig cfg)
    {
        public ScreenKind Kind { get; } = kind;
        public string Path { get; } = path;
        public LayoutConfig Cfg { get; } = cfg;
        public DisplayEngine Engine { get; } = new(cfg, kind);
        public List<string> Undo { get; } = [];
        public List<string> Redo { get; } = [];
        public string Snapshot { get; set; } = "";
        public string Status { get; set; } = "Not connected";
        public string Name => ScreenDevices.DisplayName(Kind);
        public override string ToString() => $"{Name} – {(Status.StartsWith("Connected") ? "connected" : "not connected")}";
    }

    private readonly List<ScreenSlot> _slots = [];
    private ScreenSlot _active = null!;
    private readonly ToolStripComboBox _screenCombo = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 230,
        ToolTipText = "Which screen you're editing. Every screen keeps running.",
    };
    private bool _fillingScreens;

    public static readonly string Turing35LayoutPath =
        SettingsFiles.PathOf("layout-3.5.json");

    /// <summary>Load every screen's layout. The first one is active.</summary>
    private void CreateSlots()
    {
        _slots.Add(new ScreenSlot(ScreenKind.Thermalright, LayoutConfig.DefaultPath, LoadLayout(LayoutConfig.DefaultPath, LayoutConfig.CreateDefault)));
        _slots.Add(new ScreenSlot(ScreenKind.Turing35, Turing35LayoutPath, LoadLayout(Turing35LayoutPath, CreateDefault35)));
        _slots.Add(new ScreenSlot(ScreenKind.Kraken, KrakenLayoutPath, LoadLayout(KrakenLayoutPath, CreateDefaultKraken)));
        _active = _slots[0];
        _cfg = _active.Cfg;
        _engine = _active.Engine;
        _undo = _active.Undo;
        _redo = _active.Redo;
    }

    private LayoutConfig LoadLayout(string path, Func<LayoutConfig> fallback)
    {
        if (!File.Exists(path)) return fallback();
        try { return LayoutConfig.Load(path); }
        catch (Exception ex)
        {
            // Keep the unreadable file: the default replaces it on the next save.
            string keep = SettingsFiles.KeepUnreadable(path);
            MessageBox.Show($"Could not read {path}:\n{ex.Message}\n\nStarting with the default layout. The old file was kept as:\n{keep}", Text);
            return fallback();
        }
    }

    /// <summary>Preview, status and messages come from the screen being edited; the others draw unseen.</summary>
    private void WireEngines()
    {
        foreach (var slot in _slots)
        {
            var engine = slot.Engine;
            engine.FrameRendered += bmp =>
            {
                if (!IsHandleCreated || IsDisposed || slot != _active) { bmp.Dispose(); return; }
                try
                {
                    BeginInvoke(() =>
                    {
                        // In the tray, or switched away meanwhile: skip the preview, the screen still updates.
                        if (!Visible || slot != _active) { bmp.Dispose(); return; }
                        var old = _preview.Image;
                        _preview.Image = bmp;
                        old?.Dispose();
                    });
                }
                catch (InvalidOperationException) { bmp.Dispose(); }
            };
            engine.DeviceStatusChanged += s => UiPost(() =>
            {
                slot.Status = s;
                if (slot == _active) _deviceLabel.Text = $"{slot.Name}: {s}";
                RefreshScreenCombo();
            });
            engine.InfoChanged += s => UiPost(() => { if (slot == _active) _infoLabel.Text = s; });
        }
    }

    private void InitScreenCombo()
    {
        _screenCombo.SelectedIndexChanged += (_, _) =>
        {
            if (!_fillingScreens && _screenCombo.SelectedIndex >= 0) SwitchScreen(_slots[_screenCombo.SelectedIndex]);
        };
        RefreshScreenCombo();
    }

    private void RefreshScreenCombo()
    {
        _fillingScreens = true;
        _screenCombo.BeginUpdate();
        if (_screenCombo.Items.Count != _slots.Count)
        {
            _screenCombo.Items.Clear();
            foreach (var s in _slots) _screenCombo.Items.Add(s.ToString());
        }
        else
            for (int i = 0; i < _slots.Count; i++)
                if ((string)_screenCombo.Items[i]! != _slots[i].ToString()) _screenCombo.Items[i] = _slots[i].ToString();
        _screenCombo.SelectedIndex = _slots.IndexOf(_active);
        _screenCombo.EndUpdate();
        _fillingScreens = false;
    }

    private void SwitchScreen(ScreenSlot slot)
    {
        if (slot == _active) return;
        EndTextEdit(commit: true);
        _dragStart = null;
        _resize = null;
        _bandStart = null;
        SaveIfDirty();
        ClearGuides();

        _active.Snapshot = _snapshot;
        _active = slot;
        _cfg = slot.Cfg;
        _engine = slot.Engine;
        _undo = slot.Undo;
        _redo = slot.Redo;
        _snapshot = slot.Snapshot.Length > 0 ? slot.Snapshot : TakeSnapshot();

        var old = _preview.Image;
        _preview.Image = null;
        old?.Dispose();
        _deviceLabel.Text = $"{slot.Name}: {slot.Status}";
        _infoLabel.Text = $"Editing the {slot.Name}. The other screen keeps running.";
        RefreshList(_cfg.Screen);
        FillPageCombo();
        UpdateUndoButtons();
        RefreshScreenCombo();
        ApplyAutoSensors();
        _preview.Invalidate();
    }

    /// <summary>Keep auto items on screens that aren't being edited pointed at the right sensor too.</summary>
    private void ApplyAutoSensorsToOtherScreens()
    {
        var svc = Sensors.SensorService.Instance;
        foreach (var slot in _slots.Where(s => s != _active))
        {
            bool changed = false;
            lock (slot.Engine.ConfigLock)
            {
                foreach (var el in slot.Cfg.Elements.OfType<ISensorElement>().Where(e => e.AutoSensor != null))
                {
                    var id = svc.FindAuto(el.AutoSensor!)?.Id ?? "";
                    if (id != el.SensorId) { el.SensorId = id; changed = true; }
                }
                foreach (var gr in slot.Cfg.Elements.OfType<GraphElement>().Where(e => e.AutoSensor2 != null))
                {
                    var id = svc.FindAuto(gr.AutoSensor2!)?.Id ?? "";
                    if (id != gr.Sensor2Id) { gr.Sensor2Id = id; changed = true; }
                }
                if (changed)
                {
                    try { slot.Cfg.Save(slot.Path); } catch { /* retried on the next change */ }
                    slot.Snapshot = ""; // re-taken when switched to
                }
            }
        }
    }

    /// <summary>A first layout for the 320×480 portrait screen: clock, temperature rings and usage bars.</summary>
    internal static LayoutConfig CreateDefault35()
    {
        var muted = Color.FromArgb(170, 180, 200);
        var cfg = new LayoutConfig
        {
            Screen = new ScreenSettings
            {
                BackgroundColor = Color.FromArgb(16, 18, 28),
                FallbackWidth = 320, FallbackHeight = 480,
                Fps = 10, Rotation = ScreenRotation.None, AutoSensorRepairDone = true,
            },
        };
        var hot = ColorRule.Above(75, 88);
        var busy = ColorRule.Above(80, 95);
        TextElement Label(string name, string text, int x, int y, float size, bool center = true) =>
            new() { Name = name, Template = text, X = x, Y = y, FontSize = size, Bold = false, Color = muted, Align = center ? TextAlignment.Center : TextAlignment.Left };
        GaugeElement Ring(string name, string sensor, int x, Color color) =>
            new() { Name = name, AutoSensor = sensor, X = x, Y = 168, Width = 124, Height = 124, Style = GaugeStyle.Ring, Color = color, Thickness = 12, ValueColors = hot };

        cfg.Elements.AddRange(
        [
            new TextElement { Name = "Time", Template = "{time:HH:mm}", X = 160, Y = 14, FontSize = 84, Align = TextAlignment.Center, Group = "Clock" },
            new TextElement { Name = "Date", Template = "{date:dddd d MMMM}", X = 160, Y = 118, FontSize = 20, Bold = false, Color = muted, Align = TextAlignment.Center, Group = "Clock" },

            Ring("CPU temp ring", "cpu-temp", 24, Color.FromArgb(255, 140, 60)),
            Label("CPU ring label", "CPU", 86, 296, 18),
            Ring("GPU temp ring", "gpu-temp", 172, Color.FromArgb(90, 200, 120)),
            Label("GPU ring label", "GPU", 234, 296, 18),
        ]);
        foreach (var e in cfg.Elements.Skip(2)) e.Group = "Temperatures";

        string[] names = ["CPU", "GPU", "RAM"];
        string[] keys = ["cpu-load", "gpu-load", "ram-load"];
        Color[] colors = [Color.FromArgb(80, 190, 255), Color.FromArgb(90, 200, 120), Color.FromArgb(180, 140, 255)];
        for (int i = 0; i < 3; i++)
        {
            int y = 344 + i * 40;
            cfg.Elements.Add(Label(names[i] + " label", names[i], 24, y, 18, center: false));
            cfg.Elements.Add(new GaugeElement
            {
                Name = names[i] + " bar", AutoSensor = keys[i], X = 76, Y = y + 4, Width = 160, Height = 16, Style = GaugeStyle.Bar,
                Color = colors[i], Label = "", ValueColors = busy, Thickness = 0,
            });
            cfg.Elements.Add(new TextElement
            {
                Name = names[i] + " %", Template = "{value}%", AutoSensor = keys[i], X = 296, Y = y, FontSize = 18, Align = TextAlignment.Right,
            });
        }
        foreach (var e in cfg.Elements.Skip(6)) e.Group = "Usage";
        return cfg;
    }
}
