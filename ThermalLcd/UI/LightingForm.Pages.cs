using ThermalLcd.Lighting;
using ThermalLcd.Sensors;

namespace ThermalLcd.UI;

/// <summary>The lighting window's Scenes and Automation tabs.</summary>
public sealed partial class LightingForm
{
    private readonly Panel _scenesPage = new() { AutoScroll = true, BackColor = Theme.Panel, Visible = false };
    private readonly Panel _autoPage = new() { AutoScroll = true, BackColor = Theme.Panel, Visible = false };
    private readonly List<SceneCard> _sceneCards = [];
    private readonly List<Control> _sceneRowControls = [];
    private readonly List<Control> _autoControls = [];
    private readonly TextBox _sceneName = new() { BorderStyle = BorderStyle.FixedSingle, BackColor = Theme.Card, ForeColor = Theme.Text, Font = Theme.Body, PlaceholderText = "Name, e.g. Gaming, Chill, Night" };
    private readonly FlatButton _saveScene = new("Save current look as scene");

    private void BuildPages()
    {
        Controls.Add(_scenesPage);
        Controls.Add(_autoPage);
        _scenesPage.Controls.AddRange([_sceneName, _saveScene]);
        _saveScene.Click += (_, _) => SaveSceneFromBox();
        _sceneName.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            SaveSceneFromBox();
        };
        HandleCreated += (_, _) => { Theme.DarkScrollbars(_scenesPage); Theme.DarkScrollbars(_autoPage); };
    }

    /// <summary>Open a tab (0 Effects, 1 Scenes, 2 Automation).</summary>
    internal void ShowTab(int index) => _tabs.Selected = index;

    private void Changed()
    {
        _engine.Save();
        _engine.NotifySettingsChanged();
    }

    // ---------- scenes ----------

    private void SaveSceneFromBox()
    {
        var name = _sceneName.Text.Trim();
        if (name.Length == 0)
        {
            _sceneName.Focus();
            return;
        }
        _engine.SaveScene(name);
        _engine.NotifySettingsChanged();
        _sceneName.Clear();
        RebuildScenes();
    }

    private void RebuildScenes()
    {
        foreach (var c in _sceneRowControls) { _scenesPage.Controls.Remove(c); c.Dispose(); }
        _sceneRowControls.Clear();
        _sceneCards.Clear();

        List<LightingScene> scenes;
        lock (_engine.ConfigLock) scenes = _engine.Config.Scenes.ToList();
        bool hotkeys = _engine.Config.SceneHotkeys;

        for (int i = 0; i < scenes.Count; i++)
        {
            var scene = scenes[i];
            var card = new SceneCard
            {
                Title = scene.Name,
                Hint = (hotkeys && i < 9 ? $"Ctrl+Alt+{i + 1}  ·  " : "") +
                       $"{scene.Zones.Count(z => z.Effect != LightEffect.None)} zones · " +
                       string.Join(", ", scene.Zones.Where(z => z.Effect != LightEffect.None).Select(z => EffectName(z.Effect)).Distinct().Take(3)),
            };
            var zones = scene.Zones;
            card.Leds = () => zones.Where(z => z.Effect != LightEffect.None)
                .SelectMany(z => Preview(z, 8, (scene.Name, z.Device, z.Zone))).ToList();
            var apply = new FlatButton("Apply");
            var update = new FlatButton("Update");
            var delete = new FlatButton("Delete");
            apply.Click += (_, _) => _engine.ApplyScene(scene.Name);
            update.Click += (_, _) =>
            {
                if (MessageBox.Show(this, $"Replace \"{scene.Name}\" with how the lights are set now?", "Update scene",
                        MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                _engine.SaveScene(scene.Name);
                RebuildScenes();
            };
            delete.Click += (_, _) =>
            {
                if (MessageBox.Show(this, $"Delete the scene \"{scene.Name}\"?", "Delete scene",
                        MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                lock (_engine.ConfigLock) _engine.Config.Scenes.Remove(scene);
                Changed();
                RebuildScenes();
            };
            _sceneCards.Add(card);
            _sceneRowControls.AddRange([apply, update, delete, card]); // buttons first: they sit on top of the card
        }
        if (scenes.Count == 0)
        {
            var empty = Note("No scenes yet. Set the lights up on the Effects tab, then save the look here — for example \"Gaming\", " +
                             "\"Chill\" and \"Night\". Scenes can be switched from here, the tray menu, a hotkey, a schedule or when a game starts.");
            _sceneRowControls.Add(empty);
        }
        foreach (var c in _sceneRowControls) _scenesPage.Controls.Add(c);
        LayoutScenes();
    }

    private void LayoutScenes()
    {
        if (!_scenesPage.Visible || _scenesPage.ClientSize.Width == 0) return;
        int pad = S(20), x0 = pad + _scenesPage.AutoScrollPosition.X, y = pad + _scenesPage.AutoScrollPosition.Y;
        int w = _scenesPage.Width - pad * 2 - SystemInformation.VerticalScrollBarWidth;

        _sceneName.SetBounds(x0, y + S(3), Math.Min(S(320), w / 2), S(28));
        _saveScene.SetBounds(_sceneName.Right + S(10), y, TextRenderer.MeasureText(_saveScene.Text, Theme.Body).Width + S(28), S(34));
        y += S(34) + S(18);

        for (int i = 0; i < _sceneRowControls.Count; i++)
        {
            var c = _sceneRowControls[i];
            if (c is Label empty)
            {
                empty.SetBounds(x0, y, Math.Min(w, S(640)), S(60));
                continue;
            }
            if (c is not SceneCard card) continue;
            card.SetBounds(x0, y, w, S(96));
            // The three buttons before this card in the list.
            int bx = card.Right - S(16);
            for (int b = i - 1; b >= i - 3; b--)
            {
                var btn = _sceneRowControls[b];
                btn.Size = new Size(TextRenderer.MeasureText(btn.Text, Theme.Body).Width + S(28), S(34));
                bx -= btn.Width;
                btn.Location = new Point(bx, card.Top + (card.Height - btn.Height) / 2);
                btn.BackColor = Theme.Card;
                btn.BringToFront();
                bx -= S(8);
            }
            y += card.Height + S(12);
        }
    }

    // ---------- automation ----------

    private sealed record SceneChoice(string Name, string Label)
    {
        public override string ToString() => Label;
    }

    private static ComboBox DarkCombo() =>
        new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Theme.Card, ForeColor = Theme.Text, Font = Theme.Body };

    private ComboBox SceneCombo(string current, string none)
    {
        var cb = DarkCombo();
        cb.Items.Add(new SceneChoice("", none));
        lock (_engine.ConfigLock)
            foreach (var s in _engine.Config.Scenes) cb.Items.Add(new SceneChoice(s.Name, s.Name));
        cb.SelectedItem = cb.Items.Cast<SceneChoice>().FirstOrDefault(c => c.Name.Equals(current, StringComparison.OrdinalIgnoreCase)) ?? cb.Items[0];
        return cb;
    }

    private ComboBox SensorCombo(string current)
    {
        var cb = DarkCombo();
        cb.Items.Add(new SensorChoice("", "CPU temperature"));
        var gpu = SensorService.Instance.FindAuto("gpu-temp");
        if (gpu != null) cb.Items.Add(new SensorChoice(gpu.Id, "GPU temperature"));
        var ping = SensorService.Instance.FindAuto("ping");
        if (ping != null) cb.Items.Add(new SensorChoice(ping.Id, "Ping (ms)"));
        foreach (var r in SensorService.Instance.All
                     .Where(r => r.Type is LibreHardwareMonitor.Hardware.SensorType.Temperature or LibreHardwareMonitor.Hardware.SensorType.Load)
                     .OrderBy(r => r.Type).ThenBy(r => r.Hardware).ThenBy(r => r.Name))
            cb.Items.Add(new SensorChoice(r.Id, $"{r.Hardware} › {r.Name}"));
        var sel = cb.Items.Cast<SensorChoice>().FirstOrDefault(s => s.Id == current);
        if (sel == null)
        {
            sel = new SensorChoice(current, SensorService.Instance.TryGet(current)?.DisplayName ?? current);
            cb.Items.Add(sel);
        }
        cb.SelectedItem = sel;
        return cb;
    }

    private static string AlertLabel(AlertRule a)
    {
        var name = a.SensorId.Length == 0 ? "CPU temperature" : SensorService.Instance.TryGet(a.SensorId)?.Name ?? "sensor";
        return $"{name} ≥ {a.Above:0.#}";
    }

    /// <summary>Lay out the Automation tab as a list of (control, height, indent) rows; rebuilt whenever something is added or removed.</summary>
    private readonly List<(Control Control, int Height, int X, int Width, bool NewRow)> _autoLayout = [];

    private void AutoRow(Control c, int height, int x, int width, bool newRow)
    {
        _autoControls.Add(c);
        _autoLayout.Add((c, height, x, width, newRow));
    }

    private void RebuildAutomation()
    {
        _autoPage.SuspendLayout();
        foreach (var c in _autoControls) { _autoPage.Controls.Remove(c); c.Dispose(); }
        _autoControls.Clear();
        _autoLayout.Clear();
        var cfg = _engine.Config;

        // Game mode
        AutoRow(Heading("Game mode"), S(26), 0, S(300), true);
        AutoRow(Note("While a game is running (detected the same way as the screen's game page), show this scene. Back to normal when the game closes."), S(36), 0, S(640), true);
        var game = SceneCombo(cfg.GameScene, "Off — keep the normal look");
        game.SelectedIndexChanged += (_, _) =>
        {
            lock (_engine.ConfigLock) cfg.GameScene = ((SceneChoice)game.SelectedItem!).Name;
            Changed();
        };
        AutoRow(game, S(30), 0, S(300), true);

        // Schedule
        AutoRow(Heading("Schedule"), S(26), 0, S(300), true);
        AutoRow(Note("Switch scene at a time of day, e.g. bright in the morning, warm in the evening, off at bedtime. Changes you make by hand stay until the next time."), S(36), 0, S(640), true);
        List<ScheduleEntry> schedule;
        lock (_engine.ConfigLock) schedule = cfg.Schedule.ToList();
        foreach (var entry in schedule)
        {
            var time = new TextBox { Text = entry.Time, BorderStyle = BorderStyle.FixedSingle, BackColor = Theme.Card, ForeColor = Theme.Text, Font = Theme.Body, TextAlign = HorizontalAlignment.Center };
            time.Leave += (_, _) =>
            {
                if (TimeOnly.TryParse(time.Text, out var t))
                {
                    time.Text = t.ToString("HH:mm");
                    lock (_engine.ConfigLock) entry.Time = time.Text;
                    Changed();
                }
                else time.Text = entry.Time;
            };
            var scene = SceneCombo(entry.Scene, "(pick a scene)");
            scene.SelectedIndexChanged += (_, _) =>
            {
                lock (_engine.ConfigLock) entry.Scene = ((SceneChoice)scene.SelectedItem!).Name;
                Changed();
            };
            var remove = new FlatButton("Remove");
            remove.Click += (_, _) =>
            {
                lock (_engine.ConfigLock) cfg.Schedule.Remove(entry);
                Changed();
                RebuildAutomation();
            };
            AutoRow(time, S(28), 0, S(80), true);
            AutoRow(scene, S(30), S(92), S(260), false);
            AutoRow(remove, S(32), S(364), 0, false);
        }
        var addTime = new FlatButton("Add a time");
        addTime.Click += (_, _) =>
        {
            lock (_engine.ConfigLock) cfg.Schedule.Add(new ScheduleEntry { Time = "22:00", Scene = cfg.Scenes.FirstOrDefault()?.Name ?? "" });
            Changed();
            RebuildAutomation();
        };
        AutoRow(addTime, S(32), 0, 0, true);

        // Alerts
        AutoRow(Heading("Alerts"), S(26), 0, S(300), true);
        AutoRow(Note("Take over all the lights while a reading is too high — CPU too hot, ping too high, GPU maxed out."), S(22), 0, S(640), true);
        List<AlertRule> alerts;
        lock (_engine.ConfigLock) alerts = cfg.Alerts.ToList();
        foreach (var alert in alerts)
        {
            var on = new ToggleSwitch("") { Checked = alert.Enabled, BackColor = Theme.Panel };
            on.CheckedChanged += () => { lock (_engine.ConfigLock) alert.Enabled = on.Checked; Changed(); };
            var sensor = SensorCombo(alert.SensorId);
            sensor.SelectedIndexChanged += (_, _) => { lock (_engine.ConfigLock) alert.SensorId = ((SensorChoice)sensor.SelectedItem!).Id; Changed(); };
            var at = new Label { Text = "at or above", AutoSize = false, ForeColor = Theme.Muted, Font = Theme.Small, TextAlign = ContentAlignment.MiddleCenter };
            var above = new Stepper { Minimum = 0, Maximum = 10000 };
            above.Load((int)MathF.Round(alert.Above));
            above.ValueChanged += () => { lock (_engine.ConfigLock) alert.Above = above.Value; Changed(); };
            var color = new SwatchButton("Colour") { Color = alert.Color };
            color.Click += (_, _) =>
            {
                var picked = ColorPickerDialog.Show(this, alert.Color);
                if (picked is not { } c) return;
                color.Color = Color.FromArgb(255, c);
                lock (_engine.ConfigLock) alert.Color = color.Color;
                Changed();
            };
            var style = DarkCombo();
            style.Items.AddRange(["Flash", "Pulse", "Solid"]);
            style.SelectedIndex = (int)alert.Style;
            style.SelectedIndexChanged += (_, _) => { lock (_engine.ConfigLock) alert.Style = (AlertStyle)style.SelectedIndex; Changed(); };
            var remove = new FlatButton("Remove");
            remove.Click += (_, _) =>
            {
                lock (_engine.ConfigLock) cfg.Alerts.Remove(alert);
                Changed();
                RebuildAutomation();
            };
            AutoRow(on, S(28), 0, S(46), true);
            AutoRow(sensor, S(30), S(56), S(240), false);
            AutoRow(at, S(28), S(302), S(80), false);
            AutoRow(above, S(34), S(386), S(120), false);
            AutoRow(color, S(40), S(518), S(130), false);
            AutoRow(style, S(30), S(658), S(90), false);
            AutoRow(remove, S(32), S(758), 0, false);
        }
        var addAlert = new FlatButton("Add an alert");
        addAlert.Click += (_, _) =>
        {
            lock (_engine.ConfigLock) cfg.Alerts.Add(new AlertRule());
            Changed();
            RebuildAutomation();
        };
        AutoRow(addAlert, S(32), 0, 0, true);

        // Notifications
        AutoRow(Heading("Notifications"), S(26), 0, S(300), true);
        AutoRow(Note("Pulse the lights when a Windows notification pops up (Discord, Teams, mail…). Windows asks once whether Rigglow may see them."), S(36), 0, S(640), true);
        var pulse = new ToggleSwitch("Pulse on new notifications") { Checked = cfg.NotificationPulse, BackColor = Theme.Panel };
        pulse.CheckedChanged += () => { lock (_engine.ConfigLock) cfg.NotificationPulse = pulse.Checked; Changed(); };
        var pulseColor = new SwatchButton("Pulse colour") { Color = cfg.NotificationColor };
        pulseColor.Click += (_, _) =>
        {
            var picked = ColorPickerDialog.Show(this, cfg.NotificationColor);
            if (picked is not { } c) return;
            pulseColor.Color = Color.FromArgb(255, c);
            lock (_engine.ConfigLock) cfg.NotificationColor = pulseColor.Color;
            Changed();
        };
        var test = new FlatButton("Try it");
        test.Click += (_, _) => _engine.TestNotification();
        var status = Note(_engine.NotificationStatus);
        AutoRow(pulse, S(28), 0, S(250), true);
        AutoRow(pulseColor, S(40), S(260), S(150), false);
        AutoRow(test, S(32), S(420), 0, false);
        AutoRow(status, S(20), 0, S(640), true);

        // Hotkeys
        AutoRow(Heading("Hotkeys"), S(26), 0, S(300), true);
        var keys = new ToggleSwitch("Ctrl+Alt+1 … 9 switch to scene 1 … 9") { Checked = cfg.SceneHotkeys, BackColor = Theme.Panel };
        keys.CheckedChanged += () => { lock (_engine.ConfigLock) cfg.SceneHotkeys = keys.Checked; Changed(); };
        AutoRow(keys, S(28), 0, S(340), true);

        foreach (var c in _autoControls) _autoPage.Controls.Add(c);
        foreach (var c in _autoControls.OfType<ComboBox>()) Theme.DarkScrollbars(c);
        _autoPage.ResumeLayout();
        LayoutAutomation();
    }

    private void LayoutAutomation()
    {
        if (!_autoPage.Visible || _autoPage.ClientSize.Width == 0) return;
        int pad = S(20), x0 = pad + _autoPage.AutoScrollPosition.X, y = pad + _autoPage.AutoScrollPosition.Y;
        // Group into rows, then centre each control in its row's height.
        var rows = new List<List<(Control Control, int Height, int X, int Width, bool NewRow)>>();
        foreach (var item in _autoLayout)
        {
            if (item.NewRow || rows.Count == 0) rows.Add([]);
            rows[^1].Add(item);
        }
        foreach (var row in rows)
        {
            if (row[0].Control.Font == Theme.Heading && y > pad) y += S(14); // air above each section
            int rowH = row.Max(r => r.Height);
            foreach (var (c, height, x, width, _) in row)
            {
                int w = width > 0 ? width : TextRenderer.MeasureText(c.Text, Theme.Body).Width + S(28);
                c.SetBounds(x0 + x, y + (rowH - height) / 2, w, height);
            }
            y += rowH + S(8);
        }
    }
}
