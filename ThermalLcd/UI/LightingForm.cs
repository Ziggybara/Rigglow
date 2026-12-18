using System.Text.RegularExpressions;
using ThermalLcd.Lighting;
using ThermalLcd.Sensors;

namespace ThermalLcd.UI;

/// <summary>
/// RGB lighting window: zone cards with live LEDs on the left; effect tiles, colours and sliders on the right.
/// "All zones" at the top of the list sets every zone at once.
/// </summary>
public sealed partial class LightingForm : Form
{
    private readonly LightingEngine _engine;
    private readonly Label _title = new() { Text = "Lighting", AutoSize = true, Font = Theme.Title, ForeColor = Theme.Text };
    private readonly Label _status = new() { AutoSize = true, Font = Theme.Small, ForeColor = Theme.Muted };
    private readonly ToggleSwitch _power = new("Lighting on") { Width = 140, BackColor = Theme.Bg };
    private readonly FlatButton _settings = new("Settings");
    private readonly FlatButton _reconnect = new("Reconnect");
    private readonly Panel _zones = new() { AutoScroll = true, BackColor = Theme.Bg };
    private readonly Panel _editor = new() { AutoScroll = true, BackColor = Theme.Panel };
    private readonly System.Windows.Forms.Timer _anim = new() { Interval = 40 };
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 500 };
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    // Editor parts
    private readonly Label _zoneTitle = Heading("");
    private readonly Label _zoneInfo = Note("");
    private readonly Label _hEffect = Heading("Effect");
    private readonly List<EffectTile> _tiles = [];
    private readonly Label _hColours = Heading("Colours");
    private readonly SwatchButton _color1 = new("Colour") { Active = true };
    private readonly SwatchButton _color2 = new("Second colour");
    private readonly List<PresetSwatch> _presets = [];
    private readonly Label _hAdjust = Heading("Adjust");
    private readonly FlatSlider _brightness = new("Brightness") { Format = v => v + "%" };
    private readonly FlatSlider _speed = new("Speed") { Minimum = 1, Format = v => v + "%" };
    private readonly ToggleSwitch _reverse = new("Reverse direction") { Width = 220 };
    private readonly Label _hSensor = Heading("Follows");
    private readonly ComboBox _sensor = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Theme.Card, ForeColor = Theme.Text, Font = Theme.Body };
    private readonly FlatSlider _low = new("Coolest colour at") { Maximum = 120 };
    private readonly FlatSlider _high = new("Hottest colour at") { Maximum = 120 };
    private readonly ToggleSwitch _asBar = new("Fill like a bar (more LEDs as it rises)") { Width = 340 };
    private readonly Label _hMusic = Heading("Music");
    private readonly FlatSlider _sensitivity = new("Sensitivity") { Minimum = -20, Maximum = 30, Format = v => (v > 0 ? "+" : "") + v + " dB" };
    private readonly Label _hLeds = Heading("LEDs on this header");
    private readonly Stepper _leds = new() { Minimum = 0, Maximum = 300 };
    private readonly Label _ledsNote = Note("");

    private readonly List<ZoneCard> _cards = [];
    private (RgbDevice Device, RgbZone Zone)? _target; // null = all zones (or the group below)
    private LightingGroup? _group;                       // a group being edited (then _target is null)
    private static readonly object NewGroupCard = new();
    private readonly FlatButton _editGroup = new("Edit group"), _deleteGroup = new("Delete group");
    private ZoneLighting _edit = new();
    private bool _loading;
    private SwatchButton _activeSwatch;

    private static readonly (LightEffect Effect, string Name, string Group)[] EffectList =
    [
        (LightEffect.Static, "Static", "Basic"), (LightEffect.Gradient, "Gradient", "Basic"), (LightEffect.Breathing, "Breathing", "Basic"),
        (LightEffect.ColorCycle, "Colour cycle", "Basic"), (LightEffect.Off, "Off", "Basic"), (LightEffect.None, "Don't control", "Basic"),
        (LightEffect.Rainbow, "Rainbow wave", "Animated"), (LightEffect.Comet, "Comet", "Animated"), (LightEffect.Fire, "Fire", "Animated"),
        (LightEffect.Starfield, "Starfield", "Animated"), (LightEffect.Ripple, "Ripple", "Animated"), (LightEffect.Matrix, "Matrix", "Animated"),
        (LightEffect.Sensor, "Temperature", "Reacts to your PC"), (LightEffect.Music, "Music pulse", "Reacts to your PC"),
        (LightEffect.Spectrum, "Music spectrum", "Reacts to your PC"), (LightEffect.Beat, "Beat", "Reacts to your PC"),
        (LightEffect.ScreenMatch, "Screen match", "Reacts to your PC"), (LightEffect.AlbumArt, "Album art", "Reacts to your PC"),
        (LightEffect.Weather, "Weather", "Reacts to your PC"),
        (LightEffect.KrakenSpectrum, "Spectrum", KrakenGroup), (LightEffect.KrakenRainbowFlow, "Rainbow flow", KrakenGroup),
        (LightEffect.KrakenSuperRainbow, "Super rainbow", KrakenGroup), (LightEffect.KrakenRainbowPulse, "Rainbow pulse", KrakenGroup),
        (LightEffect.KrakenFading, "Fading", KrakenGroup), (LightEffect.KrakenBreathing, "Breathing", KrakenGroup),
        (LightEffect.KrakenPulse, "Pulse", KrakenGroup), (LightEffect.KrakenMarquee, "Marquee", KrakenGroup),
        (LightEffect.KrakenCoverMarquee, "Covering marquee", KrakenGroup), (LightEffect.KrakenAlternating, "Alternating", KrakenGroup),
        (LightEffect.KrakenCandle, "Candle", KrakenGroup), (LightEffect.KrakenStarryNight, "Starry night", KrakenGroup),
    ];
    private const string KrakenGroup = "Built into the Kraken (smoothest on the Kraken)";

    /// <summary>The Kraken's own effects are offered when what's being edited includes a Kraken zone.</summary>
    private bool KrakenInSelection() => SelectedZones().Any(x => x.Device.Index == LightingEngine.KrakenIndex);
    private readonly Dictionary<string, Label> _groupHeads = [];
    private readonly Label _effectNote = Note("");
    private readonly Label _fansLabel = Note("Fans on this header");
    private readonly Stepper _fans = new() { Minimum = 1, Maximum = 12 };
    private readonly TabBar _tabs = new("Effects", "Scenes", "Automation");

    private static readonly Color[] PresetColors =
    [
        Color.FromArgb(255, 255, 255), Color.FromArgb(255, 40, 40), Color.FromArgb(255, 120, 0), Color.FromArgb(255, 210, 0),
        Color.FromArgb(60, 255, 60), Color.FromArgb(0, 230, 200), Color.FromArgb(0, 140, 255), Color.FromArgb(40, 60, 255),
        Color.FromArgb(150, 50, 255), Color.FromArgb(255, 40, 200), Color.FromArgb(255, 160, 120),
    ];

    public LightingForm(LightingEngine engine)
    {
        _engine = engine;
        _activeSwatch = _color1;
        Text = "Lighting";
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Body;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1040, 700);
        MinimumSize = new Size(820, 520);
        DoubleBuffered = true;

        Controls.AddRange([_title, _status, _tabs, _power, _settings, _reconnect, _zones, _editor]);
        BuildEditor();
        BuildPages();
        _tabs.SelectedChanged += () =>
        {
            if (_tabs.Selected == 1) RebuildScenes();
            if (_tabs.Selected == 2) RebuildAutomation();
            LayoutAll();
        };

        _power.Checked = engine.Config.Enabled;
        _power.CheckedChanged += () =>
        {
            lock (_engine.ConfigLock) _engine.Config.Enabled = _power.Checked;
            _engine.Save();
            _engine.Restart();
        };
        _settings.Click += (_, _) => ShowSettings();
        _reconnect.Click += (_, _) => _engine.Restart();
        _editGroup.Click += (_, _) => EditGroup(_group);
        _deleteGroup.Click += (_, _) => DeleteGroup();

        int ticks = 0;
        _anim.Tick += (_, _) =>
        {
            if (_tabs.Selected == 0)
            {
                foreach (var t in _tiles) t.Invalidate();
                foreach (var c in _cards) c.Invalidate();
            }
            else if (_tabs.Selected == 1) foreach (var c in _sceneCards) c.Invalidate();
            if (++ticks % 25 == 0) UpdateStatus();
        };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _engine.Save(); };

        _engine.DevicesChanged += OnDevicesChanged;
        _engine.StatusChanged += OnStatusChanged;
        _engine.ZonesReplaced += OnZonesReplaced;
        _engine.EditorOpen = true;
        _status.Text = _engine.Status;
        Resize += (_, _) => LayoutAll();
        Shown += (_, _) => { LayoutAll(); _anim.Start(); };
        FillZones();
        Theme.DarkTitleBar(this);
        foreach (Control c in new Control[] { _zones, _editor, _sensor }) Theme.DarkScrollbars(c);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _engine.DevicesChanged -= OnDevicesChanged;
        _engine.StatusChanged -= OnStatusChanged;
        _engine.ZonesReplaced -= OnZonesReplaced;
        _engine.EditorOpen = false;
        _anim.Dispose();
        if (_saveTimer.Enabled) _engine.Save();
        _saveTimer.Dispose();
        base.OnFormClosed(e);
    }

    private void OnDevicesChanged() => Post(FillZones);
    private void OnStatusChanged(string s) => Post(UpdateStatus);
    private void OnZonesReplaced() => Post(() => { RefreshCards(); LoadEditor(); RebuildScenes(); });

    /// <summary>Status line: connection, plus a game scene or alert taking over.</summary>
    private void UpdateStatus()
    {
        var text = _engine.Status;
        if (_engine.Override.Length > 0) text += " · " + _engine.Override;
        if (_engine.ActiveAlert is { } a) text += $" · Alert: {AlertLabel(a)}";
        if (_status.Text != text) { _status.Text = text; LayoutHeader(); }
    }

    private void Post(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); } catch (InvalidOperationException) { /* closing */ }
    }

    private int S(int v) => (int)Math.Round(v * DeviceDpi / 96f);

    private static Label Heading(string text) => new() { Text = text, AutoSize = true, Font = Theme.Heading, ForeColor = Theme.Text, BackColor = Color.Transparent };
    private static Label Note(string text) => new() { Text = text, AutoSize = false, Font = Theme.Small, ForeColor = Theme.Muted, BackColor = Color.Transparent };

    // ---------- zones ----------

    /// <summary>"ARGB_V2_1" → "ARGB header 1", "12V RGB Strip" → "12V RGB header".</summary>
    internal static string FriendlyZone(string name)
    {
        var m = Regex.Match(name, @"^ARGB(?:[_ ]?V\d)?[_ ]?(\d+)$", RegexOptions.IgnoreCase);
        if (m.Success) return $"ARGB header {m.Groups[1].Value}";
        if (name.Contains("12V", StringComparison.OrdinalIgnoreCase)) return "12V RGB header";
        return name;
    }

    private IEnumerable<(RgbDevice Device, RgbZone Zone)> AllZones() =>
        _engine.Devices.SelectMany(d => d.Zones.Select(z => (d, z)));

    /// <summary>The zones of a group that are present now.</summary>
    private IEnumerable<(RgbDevice Device, RgbZone Zone)> ZonesOf(LightingGroup g) =>
        AllZones().Where(x => g.Contains(x.Device.Name, x.Zone.Name));

    /// <summary>What the editor changes: the selected zone, the selected group's zones, or every zone.</summary>
    private IEnumerable<(RgbDevice Device, RgbZone Zone)> SelectedZones() =>
        _target is { } t ? [t] : _group != null ? ZonesOf(_group) : AllZones();

    private void FillZones()
    {
        var keep = _target is { } t ? (t.Device.Name, t.Zone.Name) : default((string, string)?);
        var keepGroup = _group?.Name;
        foreach (var c in _cards) { _zones.Controls.Remove(c); c.Dispose(); }
        _cards.Clear();

        var all = new ZoneCard { Title = "All zones", Target = null };
        all.Leds = () => AllZones().SelectMany(z => ZoneLeds(z.Device, z.Zone, 6)).ToList();
        _cards.Add(all);
        List<LightingGroup> groups;
        lock (_engine.ConfigLock) groups = [.. _engine.Config.Groups];
        foreach (var g in groups)
        {
            var card = new ZoneCard { Title = g.Name, Target = g };
            card.Leds = () => ZonesOf(g).SelectMany(z => ZoneLeds(z.Device, z.Zone, 6)).ToList();
            _cards.Add(card);
        }
        _cards.Add(new ZoneCard { Title = "+  New group", Subtitle = "Control zones from several devices together", Target = NewGroupCard });
        foreach (var (d, z) in AllZones())
        {
            var card = new ZoneCard { Title = FriendlyZone(z.Name), Target = (d, z) };
            card.Leds = () => ZoneLeds(d, z, 24);
            _cards.Add(card);
        }
        foreach (var c in _cards)
        {
            c.Click += (_, _) => { if (c.Target == NewGroupCard) EditGroup(null); else SelectCard(c); };
            _zones.Controls.Add(c);
        }

        _group = keepGroup == null ? null : groups.FirstOrDefault(g => g.Name == keepGroup);
        _target = keep is { } k ? AllZones().Where(x => x.Device.Name == k.Item1 && x.Zone.Name == k.Item2).Select(x => ((RgbDevice, RgbZone)?)x).FirstOrDefault() : null;
        RefreshCards();
        LoadEditor();
        LayoutAll();
    }

    private void SelectCard(ZoneCard card)
    {
        _target = card.Target as (RgbDevice, RgbZone)?;
        _group = card.Target as LightingGroup;
        RefreshCards();
        LoadEditor();
        LayoutAll();
    }

    private ZoneLighting? RuleFor(RgbDevice d, RgbZone z)
    {
        lock (_engine.ConfigLock) return _engine.Config.Find(d.Name, z.Name)?.Clone();
    }

    /// <summary>What a zone's LEDs show: the real colours while running, otherwise a preview of its effect.</summary>
    private IReadOnlyList<Color> ZoneLeds(RgbDevice d, RgbZone z, int previewCount)
    {
        var shown = _engine.Shown(d.Index, z.Index);
        if (shown is { Length: > 0 }) return shown;
        var rule = RuleFor(d, z);
        if (rule == null || rule.Effect == LightEffect.None) return Enumerable.Repeat(Color.FromArgb(45, 48, 58), Math.Max(1, Math.Min(previewCount, z.LedsCount > 0 ? z.LedsCount : previewCount))).ToList();
        return Preview(rule, Math.Max(1, Math.Min(previewCount, z.LedsCount > 0 ? z.LedsCount : previewCount)), (d.Name, z.Name, previewCount));
    }

    private readonly Dictionary<(object Key, int Fan), EffectState> _previewState = [];

    private Color[] Preview(ZoneLighting rule, int n, object? key = null)
    {
        key ??= rule;
        var colors = Effects.RenderZone(rule, n, _clock.ElapsedMilliseconds / 1000f, fan =>
        {
            if (!_previewState.TryGetValue((key, fan), out var st)) _previewState[(key, fan)] = st = new EffectState();
            return st;
        }, preview: true);
        if (rule.Reverse) Array.Reverse(colors);
        float k = Math.Clamp(rule.Brightness, 0, 100) / 100f;
        for (int i = 0; i < colors.Length; i++) colors[i] = Effects.Scale(colors[i], 0.15f + 0.85f * k);
        return colors;
    }

    private static string EffectName(LightEffect e) => EffectList.FirstOrDefault(x => x.Effect == e).Name ?? e.ToString();

    /// <summary>The effect a set of zones runs, "Mixed" if they differ.</summary>
    private string BadgeFor(IEnumerable<(RgbDevice Device, RgbZone Zone)> zones)
    {
        var effects = zones.Select(z => RuleFor(z.Device, z.Zone)?.Effect ?? LightEffect.None).Distinct().ToList();
        return effects.Count == 1 ? EffectName(effects[0]) : effects.Count == 0 ? "" : "Mixed";
    }

    private void RefreshCards()
    {
        foreach (var c in _cards)
        {
            if (c.Target == NewGroupCard) continue;
            if (c.Target is LightingGroup g)
            {
                var members = ZonesOf(g).ToList();
                c.Selected = g == _group;
                var devices = members.Select(m => m.Device.Name).Distinct().ToList();
                c.Subtitle = members.Count == 0 ? "No zones connected"
                    : $"{members.Count} zone{(members.Count == 1 ? "" : "s")} · {(devices.Count == 1 ? devices[0] : $"{devices.Count} devices")}";
                c.Badge = BadgeFor(members);
                continue;
            }
            var t = c.Target as (RgbDevice Device, RgbZone Zone)?;
            c.Selected = Equals(t, _target) || (t == null && _target == null && _group == null);
            if (t is not { } dz)
            {
                int n = AllZones().Count();
                c.Subtitle = $"{n} zone{(n == 1 ? "" : "s")} · set everything at once";
                c.Badge = BadgeFor(AllZones());
                continue;
            }
            var rule = RuleFor(dz.Device, dz.Zone);
            int leds = dz.Zone.LedsCount;
            string count = dz.Zone.Resizable
                ? rule?.LedCount > 0 ? $"{rule.LedCount} LEDs" : leds > 0 ? $"{leds} LEDs" : "LED count: auto"
                : $"{leds} LED{(leds == 1 ? "" : "s")}";
            c.Subtitle = $"{dz.Device.Name} · {count}";
            c.Badge = EffectName(rule?.Effect ?? LightEffect.None);
        }
    }

    // ---------- editor ----------

    private void BuildEditor()
    {
        _editor.Controls.AddRange([_zoneTitle, _zoneInfo, _hEffect, _effectNote, _editGroup, _deleteGroup]);
        _zoneTitle.Font = Theme.Title;
        foreach (var group in EffectList.Select(x => x.Group).Distinct())
        {
            var head = Note(group);
            head.AutoSize = true;
            _groupHeads[group] = head;
            _editor.Controls.Add(head);
        }
        foreach (var (effect, name, _) in EffectList)
        {
            var tile = new EffectTile(effect, name);
            var sample = new ZoneLighting();
            tile.Preview = () =>
            {
                sample.Effect = effect;
                sample.Color = _edit.Color;
                sample.Color2 = _edit.Color2;
                sample.Speed = effect is LightEffect.Breathing or LightEffect.ColorCycle or LightEffect.Rainbow or LightEffect.Comet ? Math.Max(_edit.Speed, 35) : _edit.Speed;
                sample.Brightness = 100;
                return effect == LightEffect.None ? Enumerable.Repeat(Color.FromArgb(45, 48, 58), 10).ToArray() : Preview(sample, 10, tile);
            };
            tile.Click += (_, _) => Apply(r => r.Effect = effect);
            _tiles.Add(tile);
            _editor.Controls.Add(tile);
        }

        _editor.Controls.AddRange([_hColours, _color1, _color2]);
        _color1.Click += (_, _) => PickColor(_color1);
        _color2.Click += (_, _) => PickColor(_color2);
        foreach (var c in PresetColors)
        {
            var p = new PresetSwatch(c);
            p.Click += (_, _) => SetSwatch(_activeSwatch, c);
            _presets.Add(p);
            _editor.Controls.Add(p);
        }

        _editor.Controls.AddRange([_hAdjust, _brightness, _speed, _reverse]);
        _brightness.ValueChanged += () => Apply(r => r.Brightness = _brightness.Value);
        _speed.ValueChanged += () => Apply(r => r.Speed = _speed.Value);
        _reverse.CheckedChanged += () => Apply(r => r.Reverse = _reverse.Checked);

        _editor.Controls.AddRange([_hSensor, _sensor, _low, _high, _asBar]);
        _sensor.SelectedIndexChanged += (_, _) =>
        {
            if (_sensor.SelectedItem is SensorChoice s) Apply(r => r.SensorId = s.Id);
        };
        _sensor.DropDown += (_, _) => FillSensors();
        _low.ValueChanged += () => Apply(r => r.Low = _low.Value);
        _high.ValueChanged += () => Apply(r => r.High = _high.Value);
        _asBar.CheckedChanged += () => Apply(r => r.AsBar = _asBar.Checked);

        _editor.Controls.AddRange([_hMusic, _sensitivity]);
        _sensitivity.ValueChanged += () => Apply(r => r.Sensitivity = _sensitivity.Value);

        _editor.Controls.AddRange([_hLeds, _leds, _ledsNote, _fansLabel, _fans]);
        _fans.Format = v => v == 1 ? "1 (one strip)" : $"{v} fans";
        _fans.ValueChanged += () => Apply(r => r.Fans = _fans.Value);
        _leds.Format = v => v == 0 ? $"Auto ({ZoneLighting.AutoLeds})" : v.ToString();
        _leds.ValueChanged += () => Apply(r => r.LedCount = _leds.Value, refreshCards: true);
    }

    private sealed record SensorChoice(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private void FillSensors()
    {
        var current = _edit.SensorId;
        _loading = true;
        _sensor.BeginUpdate();
        _sensor.Items.Clear();
        _sensor.Items.Add(new SensorChoice("", "CPU temperature (automatic)"));
        var gpu = SensorService.Instance.FindAuto("gpu-temp");
        if (gpu != null) _sensor.Items.Add(new SensorChoice(gpu.Id, "GPU temperature"));
        foreach (var r in SensorService.Instance.All
                     .Where(r => r.Type is LibreHardwareMonitor.Hardware.SensorType.Temperature or LibreHardwareMonitor.Hardware.SensorType.Load)
                     .OrderBy(r => r.Type).ThenBy(r => r.Hardware).ThenBy(r => r.Name))
            _sensor.Items.Add(new SensorChoice(r.Id, $"{r.Hardware} › {r.Name}{(r.Type == LibreHardwareMonitor.Hardware.SensorType.Load ? " (load %)" : "")}"));
        var sel = _sensor.Items.Cast<SensorChoice>().FirstOrDefault(s => s.Id == current);
        if (sel == null && current.Length > 0)
        {
            sel = new SensorChoice(current, SensorService.Instance.TryGet(current)?.DisplayName ?? current);
            _sensor.Items.Add(sel);
        }
        _sensor.SelectedItem = sel ?? _sensor.Items[0];
        _sensor.EndUpdate();
        _loading = false;
    }

    /// <summary>Show the selected zone's (or the first zone's, for All) settings.</summary>
    private void LoadEditor()
    {
        _loading = true;
        if (_target is { } t)
        {
            _edit = RuleFor(t.Device, t.Zone) ?? new ZoneLighting { Device = t.Device.Name, Zone = t.Zone.Name };
            _zoneTitle.Text = FriendlyZone(t.Zone.Name);
            _zoneInfo.Text = t.Zone.Resizable
                ? $"{t.Device.Name} · addressable header ({t.Zone.Name})"
                : $"{t.Device.Name} · {t.Zone.Name}";
        }
        else if (_group != null)
        {
            var members = ZonesOf(_group).ToList();
            _edit = members.Select(z => RuleFor(z.Device, z.Zone)).FirstOrDefault(r => r is { Effect: not LightEffect.None })
                    ?? new ZoneLighting { Effect = LightEffect.None };
            _zoneTitle.Text = _group.Name;
            _zoneInfo.Text = members.Count == 0
                ? "None of this group's zones are connected right now."
                : "Changes here apply to: " + string.Join(", ", members.Select(m => $"{FriendlyZone(m.Zone.Name)} ({m.Device.Name})")) + ".";
        }
        else
        {
            _edit = AllZones().Select(z => RuleFor(z.Device, z.Zone)).FirstOrDefault(r => r is { Effect: not LightEffect.None })
                    ?? new ZoneLighting { Effect = LightEffect.None };
            _zoneTitle.Text = "All zones";
            _zoneInfo.Text = _engine.Devices.Count == 0
                ? "Waiting for OpenRGB to find your lighting…"
                : "Changes here apply to every zone below. Pick a single zone to give it its own look.";
        }
        _editGroup.Visible = _deleteGroup.Visible = _group != null;
        foreach (var tile in _tiles) tile.Selected = tile.Effect == _edit.Effect;
        _color1.Color = _edit.Color;
        _color2.Color = _edit.Color2;
        _brightness.Load(_edit.Brightness);
        _speed.Load(_edit.Speed);
        _reverse.Checked = _edit.Reverse;
        _low.Load((int)_edit.Low);
        _high.Load((int)_edit.High);
        _asBar.Checked = _edit.AsBar;
        _sensitivity.Load(_edit.Sensitivity);
        _leds.Load(_edit.LedCount);
        _fans.Load(_edit.Fans);
        FillSensors();
        _loading = false;
        UpdateSections();
    }

    /// <summary>Change the selected zone (or every zone), save soon, and refresh the parts that depend on it.</summary>
    private void Apply(Action<ZoneLighting> change, bool refreshCards = true)
    {
        if (_loading) return;
        change(_edit);
        lock (_engine.ConfigLock)
        {
            if (_target is { } t) change(_engine.Config.Get(t.Device.Name, t.Zone.Name));
            else
                foreach (var (d, z) in SelectedZones())
                {
                    var r = _engine.Config.Get(d.Name, z.Name);
                    int leds = r.LedCount;
                    change(r);
                    r.LedCount = leds; // LED counts stay per header
                }
        }
        _saveTimer.Stop();
        _saveTimer.Start();
        foreach (var tile in _tiles) tile.Selected = tile.Effect == _edit.Effect;
        if (refreshCards) RefreshCards();
        UpdateSections();
    }

    private void PickColor(SwatchButton swatch)
    {
        _activeSwatch = swatch;
        _color1.Active = swatch == _color1;
        _color2.Active = swatch == _color2;
        var start = swatch.Color;
        var picked = ColorPickerDialog.Show(this, start, live => SetSwatch(swatch, live));
        SetSwatch(swatch, picked ?? start);
    }

    private void SetSwatch(SwatchButton swatch, Color c)
    {
        c = Color.FromArgb(255, c);
        swatch.Color = c;
        if (swatch == _color1) Apply(r => r.Color = c, refreshCards: false);
        else Apply(r => r.Color2 = c, refreshCards: false);
    }

    /// <summary>Only show the settings the chosen effect uses, with words that fit it.</summary>
    private void UpdateSections()
    {
        var e = _edit.Effect;
        bool on = e is not (LightEffect.None or LightEffect.Off);
        bool hw = e >= LightEffect.KrakenSpectrum;
        bool hwColour = e is LightEffect.KrakenFading or LightEffect.KrakenBreathing or LightEffect.KrakenPulse or LightEffect.KrakenMarquee
            or LightEffect.KrakenCoverMarquee or LightEffect.KrakenAlternating or LightEffect.KrakenCandle or LightEffect.KrakenStarryNight;
        bool hwColour2 = e is LightEffect.KrakenFading or LightEffect.KrakenBreathing or LightEffect.KrakenPulse
            or LightEffect.KrakenCoverMarquee or LightEffect.KrakenAlternating;
        bool hwDirection = e is LightEffect.KrakenRainbowFlow or LightEffect.KrakenSuperRainbow or LightEffect.KrakenMarquee
            or LightEffect.KrakenCoverMarquee or LightEffect.KrakenAlternating or LightEffect.KrakenSpectrum or LightEffect.KrakenRainbowPulse;
        bool c1 = e is LightEffect.Static or LightEffect.Gradient or LightEffect.Breathing or LightEffect.Sensor or LightEffect.Music or LightEffect.Spectrum
            or LightEffect.Comet or LightEffect.Starfield or LightEffect.Ripple or LightEffect.Beat or LightEffect.ScreenMatch or LightEffect.AlbumArt or LightEffect.Weather
            || hwColour;
        bool c2 = e is LightEffect.Gradient or LightEffect.Sensor or LightEffect.Music or LightEffect.Spectrum
            or LightEffect.Comet or LightEffect.Starfield or LightEffect.Ripple or LightEffect.Beat
            || hwColour2;
        bool speed = e is LightEffect.Breathing or LightEffect.ColorCycle or LightEffect.Rainbow or LightEffect.Music or LightEffect.Spectrum
            or LightEffect.Comet or LightEffect.Fire or LightEffect.Starfield or LightEffect.Ripple or LightEffect.Matrix or LightEffect.Beat
            || hw;
        bool reverse = e is LightEffect.Gradient or LightEffect.Rainbow or LightEffect.Spectrum or LightEffect.Comet or LightEffect.Fire or LightEffect.Matrix
            || (e == LightEffect.Sensor && _edit.AsBar) || hwDirection;
        _effectNote.Text = e switch
        {
            LightEffect.ScreenMatch => "Takes the main colours of what's on your Thermalright screen right now. Colour is used until a picture has been drawn.",
            LightEffect.AlbumArt => "Takes the colours of the album cover of whatever's playing (Spotify, browser, media player). Nothing playing → Colour.",
            LightEffect.Weather => "Warm amber when it's sunny, stars at night, drifting grey for clouds, falling drops for rain, flashes for storms. " +
                                   "Uses the weather town set in the screen settings; without one it shows Colour.",
            LightEffect.Beat => "Flashes and swaps between the two colours on every kick/bass hit. Same colour twice = a new colour each beat.",
            LightEffect.Fire => "Flickering flames in real fire colours. Set Fans if the header drives fans, so each fan gets its own fire.",
            LightEffect.Matrix => "Green digital rain: bright drops fall along the strip leaving fading trails, with specks flashing in between. " +
                                  "Direction flips which way it falls; set Fans so each fan rains on its own.",
            _ when hw => "Runs inside the Kraken itself: perfectly smooth, like in NZXT CAM. Speed has 5 steps. " +
                         "Zones on other devices get a look-alike drawn by Rigglow, which won't stay exactly in step.",
            _ => "",
        };
        _effectNote.Visible = _effectNote.Text.Length > 0;

        (_color1.Text, _color2.Text) = e switch
        {
            LightEffect.Gradient => ("Start", "End"),
            LightEffect.Sensor => ("Cool", "Hot"),
            LightEffect.Music => ("Quiet", "Loud"),
            LightEffect.Spectrum => ("Bass", "Peaks"),
            LightEffect.Comet => ("Head", "Tail"),
            LightEffect.Starfield => ("Stars", "Other stars"),
            LightEffect.Ripple => ("Drops", "Other drops"),
            LightEffect.Beat => ("Beat colour", "Next beat"),
            LightEffect.ScreenMatch or LightEffect.AlbumArt or LightEffect.Weather => ("Fallback", "Second colour"),
            _ => ("Colour", "Second colour"),
        };
        if (!c2 && _activeSwatch == _color2) { _activeSwatch = _color1; _color1.Active = true; _color2.Active = false; }

        bool isLoad = _edit.SensorId.Length > 0 && SensorService.Instance.TryGet(_edit.SensorId)?.Type == LibreHardwareMonitor.Hardware.SensorType.Load;
        string unit = isLoad ? "%" : "°C";
        _low.Text = isLoad ? "Cool colour at" : "Coolest colour at";
        _high.Text = isLoad ? "Hot colour at" : "Hottest colour at";
        _low.Format = v => v + unit;
        _high.Format = v => v + unit;
        _speed.Text = e is LightEffect.Music or LightEffect.Spectrum or LightEffect.Beat ? "Fade" : "Speed";

        SetVisible(c1, _hColours, _color1);
        SetVisible(c1, [.. _presets]);
        SetVisible(c2, _color2);
        SetVisible(on, _hAdjust, _brightness);
        SetVisible(speed, _speed);
        SetVisible(reverse, _reverse);
        SetVisible(e == LightEffect.Sensor, _hSensor, _sensor, _low, _high, _asBar);
        SetVisible(e is LightEffect.Music or LightEffect.Spectrum or LightEffect.Beat, _hMusic, _sensitivity);

        bool leds = _target is { Zone.Resizable: true } && on;
        SetVisible(leds, _hLeds, _leds, _ledsNote, _fansLabel, _fans);
        _ledsNote.Text = "How many LEDs are plugged into this header in total: add up the fans and strips on it (a typical ARGB fan has 8–24). " +
                         $"Auto sends {ZoneLighting.AutoLeds}, which lights most setups; set the real number so effects like Rainbow spread out properly.";
        LayoutEditor();
        _color1.Invalidate();
        _color2.Invalidate();
    }

    private static void SetVisible(bool v, params Control[] controls)
    {
        foreach (var c in controls) c.Visible = v;
    }

    private void ShowSettings()
    {
        using var dlg = new Form
        {
            Text = "Lighting settings", ClientSize = new Size(S(520), S(400)), StartPosition = FormStartPosition.CenterParent,
            Font = SystemFonts.MessageBoxFont, ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false,
        };
        var grid = new PropertyGrid { Dock = DockStyle.Fill, ToolbarVisible = false, SelectedObject = _engine.Config };
        var ok = new Button { Text = "Close", Dock = DockStyle.Bottom, Height = S(34), DialogResult = DialogResult.OK };
        dlg.Controls.AddRange([grid, ok]);
        dlg.AcceptButton = ok;
        Theme.Apply(dlg);
        dlg.ShowDialog(this);
        _power.Checked = _engine.Config.Enabled;
        _engine.Save();
        _engine.Restart();
    }

    /// <summary>Create a group (existing == null) or change one's name and zones.</summary>
    private void EditGroup(LightingGroup? existing)
    {
        var zones = AllZones().ToList();
        using var dlg = new Form
        {
            Text = existing == null ? "New group" : "Edit group", ClientSize = new Size(S(420), S(440)),
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            Font = Theme.Body, ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false,
        };
        var nameLabel = new Label { Text = "Name", AutoSize = true, Location = new Point(S(16), S(14)) };
        var name = new TextBox { Text = existing?.Name ?? NextGroupName(), Location = new Point(S(16), S(38)), Width = S(388) };
        var listLabel = new Label { Text = "Zones in this group", AutoSize = true, Location = new Point(S(16), S(76)) };
        var list = new CheckedListBox
        {
            Location = new Point(S(16), S(100)), Size = new Size(S(388), S(276)), CheckOnClick = true,
            BorderStyle = BorderStyle.FixedSingle, IntegralHeight = false,
        };
        foreach (var (d, z) in zones)
            list.Items.Add($"{FriendlyZone(z.Name)}  ({d.Name})", existing?.Contains(d.Name, z.Name) == true);
        var ok = new Button { Text = existing == null ? "Create" : "Save", Size = new Size(S(96), S(32)), Location = new Point(S(204), S(392)), FlatStyle = FlatStyle.Flat };
        var cancel = new Button { Text = "Cancel", Size = new Size(S(96), S(32)), Location = new Point(S(308), S(392)), DialogResult = DialogResult.Cancel, FlatStyle = FlatStyle.Flat };
        var error = new Label { AutoSize = false, Location = new Point(S(16), S(380)), Size = new Size(S(180), S(44)), ForeColor = Color.FromArgb(255, 120, 120), Font = Theme.Small };
        ok.Click += (_, _) =>
        {
            string n = name.Text.Trim();
            List<LightingGroup> others;
            lock (_engine.ConfigLock) others = _engine.Config.Groups.Where(g => g != existing).ToList();
            if (n.Length == 0) error.Text = "Give the group a name.";
            else if (others.Any(g => g.Name.Equals(n, StringComparison.OrdinalIgnoreCase))) error.Text = "A group with this name already exists.";
            else if (list.CheckedIndices.Count == 0) error.Text = "Tick at least one zone.";
            else { dlg.DialogResult = DialogResult.OK; return; }
        };
        dlg.Controls.AddRange([nameLabel, name, listLabel, list, error, ok, cancel]);
        dlg.CancelButton = cancel;
        Theme.Apply(dlg);
        list.BackColor = Theme.Card;
        list.ForeColor = Theme.Text;
        name.BackColor = Theme.Card;
        name.ForeColor = Theme.Text;
        error.ForeColor = Color.FromArgb(255, 120, 120);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var picked = list.CheckedIndices.Cast<int>().Select(i => new ZoneRef { Device = zones[i].Device.Name, Zone = zones[i].Zone.Name });
        // Keep members whose device isn't connected right now; they weren't in the list.
        var absent = existing?.Zones.Where(r => !zones.Any(x => x.Device.Name == r.Device && x.Zone.Name == r.Zone)) ?? [];
        var group = existing ?? new LightingGroup();
        lock (_engine.ConfigLock)
        {
            group.Name = name.Text.Trim();
            group.Zones = [.. picked, .. absent];
            if (existing == null) _engine.Config.Groups.Add(group);
        }
        _engine.Save();
        _group = group;
        _target = null;
        FillZones();
    }

    private string NextGroupName()
    {
        lock (_engine.ConfigLock)
            for (int i = 1; ; i++)
                if (!_engine.Config.Groups.Any(g => g.Name == $"Group {i}")) return $"Group {i}";
    }

    private void DeleteGroup()
    {
        if (_group is not { } g) return;
        if (MessageBox.Show(this, $"Delete the group \"{g.Name}\"?\nIts zones keep their current effects.", "Delete group",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        lock (_engine.ConfigLock) _engine.Config.Groups.Remove(g);
        _engine.Save();
        _group = null;
        FillZones();
    }

    // ---------- layout ----------

    private void LayoutAll()
    {
        if (ClientSize.Width == 0) return;
        LayoutHeader();
        int top = S(72), zonesW = S(320);
        bool effects = _tabs.Selected == 0;
        _zones.Visible = _editor.Visible = effects;
        _scenesPage.Visible = _tabs.Selected == 1;
        _autoPage.Visible = _tabs.Selected == 2;
        var page = new Rectangle(S(16), top, ClientSize.Width - S(32), ClientSize.Height - top - S(16));
        _scenesPage.Bounds = page;
        _autoPage.Bounds = page;
        if (_scenesPage.Visible) LayoutScenes();
        if (_autoPage.Visible) LayoutAutomation();
        _zones.SetBounds(S(16), top, zonesW, ClientSize.Height - top - S(16));
        _editor.SetBounds(_zones.Right + S(16), top, ClientSize.Width - zonesW - S(48), ClientSize.Height - top - S(16));

        int CardHeight(ZoneCard c) => S(c.Target == NewGroupCard ? 58 : c.Target is null or LightingGroup ? 84 : 92);
        // Leave room for the scroll bar whenever the cards will need one, or they end up too wide for it and a
        // sideways scroll bar appears.
        bool scrolls = _cards.Sum(c => CardHeight(c) + S(10)) > _zones.Height;
        int y = _zones.AutoScrollPosition.Y, w = _zones.Width - (scrolls ? System.Windows.Forms.SystemInformation.VerticalScrollBarWidth : 0) - S(4);
        foreach (var c in _cards)
        {
            c.SetBounds(0, y, w, CardHeight(c));
            y += c.Height + S(10);
        }
        LayoutEditor();
    }

    private void LayoutHeader()
    {
        _title.Location = new Point(S(16), S(14));
        _status.Location = new Point(S(18), _title.Bottom + S(2));
        _reconnect.Size = new Size(TextRenderer.MeasureText(_reconnect.Text, Theme.Body).Width + S(28), S(34));
        _settings.Size = new Size(TextRenderer.MeasureText(_settings.Text, Theme.Body).Width + S(28), S(34));
        _settings.Location = new Point(ClientSize.Width - _settings.Width - S(16), S(20));
        _reconnect.Location = new Point(_settings.Left - _reconnect.Width - S(10), S(20));
        _power.SetBounds(_reconnect.Left - S(160), S(23), S(140), S(28));
        int tabsW = S(340);
        int tabsX = Math.Clamp((ClientSize.Width - tabsW) / 2, _title.Right + S(140), Math.Max(_title.Right + S(140), _power.Left - S(16) - tabsW));
        _tabs.SetBounds(tabsX, S(19), tabsW, S(38));
        // The status line (which can get long with alerts) stays left of the tabs.
        _status.AutoSize = false;
        _status.AutoEllipsis = true;
        _status.SetBounds(S(18), _title.Bottom + S(2), Math.Max(S(80), tabsX - S(30)), S(18));
    }

    private void LayoutEditor()
    {
        if (_editor.ClientSize.Width == 0) return;
        var scroll = _editor.AutoScrollPosition;
        _editor.SuspendLayout();
        int pad = S(20), w = _editor.Width - pad * 2 - System.Windows.Forms.SystemInformation.VerticalScrollBarWidth, y = pad + scroll.Y, x0 = pad + scroll.X;

        void Place(Control c, int height, int gap = 10, int? width = null)
        {
            if (!c.Visible) return;
            c.SetBounds(x0, y, width ?? w, height);
            y += height + S(gap);
        }

        _zoneTitle.Location = new Point(x0, y);
        if (_group != null)
        {
            foreach (var b in new[] { _editGroup, _deleteGroup })
                b.Size = new Size(TextRenderer.MeasureText(b.Text, Theme.Body).Width + S(24), S(30));
            _deleteGroup.Location = new Point(x0 + w - _deleteGroup.Width, y + S(2));
            _editGroup.Location = new Point(_deleteGroup.Left - _editGroup.Width - S(8), y + S(2));
        }
        y += _zoneTitle.Height + S(2);
        Place(_zoneInfo, S(20), 16);

        Place(_hEffect, _hEffect.PreferredHeight, 4, _hEffect.PreferredWidth);
        int tileW = S(128), tileH = S(76), gap = S(10);
        int perRow = Math.Max(1, (w + gap) / (tileW + gap));
        tileW = (w - gap * (perRow - 1)) / perRow;
        bool kraken = KrakenInSelection();
        foreach (var group in _groupHeads)
        {
            bool show = group.Key != KrakenGroup || kraken;
            group.Value.Visible = show;
            foreach (var tl in _tiles.Where(tl => EffectList.First(x => x.Effect == tl.Effect).Group == group.Key)) tl.Visible = show;
            if (!show) continue;
            group.Value.Location = new Point(x0, y + S(4));
            y += group.Value.Height + S(10);
            var tiles = _tiles.Where(tl => EffectList.First(x => x.Effect == tl.Effect).Group == group.Key).ToList();
            for (int i = 0; i < tiles.Count; i++)
            {
                int col = i % perRow, row = i / perRow;
                tiles[i].SetBounds(x0 + col * (tileW + gap), y + row * (tileH + gap), tileW, tileH);
            }
            y += ((tiles.Count + perRow - 1) / perRow) * (tileH + gap) + S(4);
        }
        y += S(4);
        Place(_effectNote, S(36), 12, Math.Min(w, S(620)));

        if (_hColours.Visible)
        {
            Place(_hColours, _hColours.PreferredHeight, 8, _hColours.PreferredWidth);
            int sw = Math.Min(S(210), (w - S(10)) / 2);
            _color1.SetBounds(x0, y, sw, S(58));
            _color2.SetBounds(x0 + sw + S(10), y, sw, S(58));
            y += S(58) + S(10);
            int px = x0;
            foreach (var p in _presets)
            {
                p.SetBounds(px, y, S(30), S(30));
                px += S(36);
            }
            y += S(30) + S(20);
        }

        int sliderW = Math.Min(w, S(460));
        Place(_hAdjust, _hAdjust.PreferredHeight, 6, _hAdjust.PreferredWidth);
        Place(_brightness, S(54), 6, sliderW);
        Place(_speed, S(54), 6, sliderW);
        Place(_reverse, S(30), 14, S(260));

        if (_hSensor.Visible)
        {
            y += S(6);
            Place(_hSensor, _hSensor.PreferredHeight, 8, _hSensor.PreferredWidth);
            Place(_sensor, _sensor.PreferredHeight, 10, sliderW);
            Place(_low, S(54), 6, sliderW);
            Place(_high, S(54), 6, sliderW);
            Place(_asBar, S(30), 14, S(380));
        }
        if (_hMusic.Visible)
        {
            y += S(6);
            Place(_hMusic, _hMusic.PreferredHeight, 6, _hMusic.PreferredWidth);
            Place(_sensitivity, S(54), 14, sliderW);
        }
        if (_hLeds.Visible)
        {
            y += S(6);
            Place(_hLeds, _hLeds.PreferredHeight, 8, _hLeds.PreferredWidth);
            Place(_leds, S(42), 8, S(190));
            Place(_ledsNote, S(52), 10, sliderW);
            Place(_fansLabel, S(18), 4, sliderW);
            Place(_fans, S(42), 14, S(190));
        }
        _editor.ResumeLayout();
    }
}
