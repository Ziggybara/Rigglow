using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;
using LibreHardwareMonitor.Hardware;
using ThermalLcd.Layout;
using ThermalLcd.Sensors;

namespace ThermalLcd.UI;

/// <summary>Layout editor: live preview (drag text to move it), item list, and a property grid for the selected item.</summary>
public sealed partial class MainForm : Form
{
    // The screen being edited (see MainForm.Screens.cs); switched with the toolbar's screen picker.
    private LayoutConfig _cfg = null!;
    private DisplayEngine _engine = null!;

    private readonly PictureBox _preview = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Theme.Bg };
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false, SelectionMode = SelectionMode.MultiExtended };
    private readonly PropertyGrid _grid = new() { Dock = DockStyle.Fill, ToolbarVisible = false, PropertySort = PropertySort.Categorized };
    private readonly ToolStripStatusLabel _deviceLabel = new() { Text = "Screen: starting…" };
    private readonly ToolStripStatusLabel _infoLabel = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _sensorLabel = new() { Text = "Sensors: reading…" };
    private readonly ToolStripButton _sendButton = new("Send to screen") { CheckOnClick = true, Checked = true, ToolTipText = "Untick to release the screen (e.g. for TRCC)" };
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 1000 };

    private static readonly (string Label, ScreenRotation Rotation)[] Orientations =
    [
        ("Landscape", ScreenRotation.None),
        ("Portrait (90°)", ScreenRotation.Rotate90),
        ("Landscape flipped (180°)", ScreenRotation.Rotate180),
        ("Portrait flipped (270°)", ScreenRotation.Rotate270),
    ];
    private PointF? _menuPoint;        // canvas point of the last right-click on the preview
    private PointF? _pendingPlacement; // where the next added item goes (set only while a context-menu add runs)

    private bool _dirty;
    private bool _updatingSelection;

    // Dragging the selection on the preview.
    private Dictionary<LcdElement, Point>? _dragStart;
    private PointF _dragStartCanvas;

    // Resizing a single selected item by one of its handles.
    private enum ResizeHandle { None, TopLeft, Top, TopRight, Right, BottomRight, Bottom, BottomLeft, Left }
    /// <summary>A resize in progress. <paramref name="Group"/> is set when several items are scaled together.</summary>
    private sealed record ResizeState(LcdElement Element, ResizeHandle ResizeHandle, RectangleF StartBox, float StartSize,
        IReadOnlyList<(LcdElement El, LcdElement Start, RectangleF Box)>? Group = null);
    private ResizeState? _resize;
    /// <summary>The item under the cursor at the last right-click on the preview.</summary>
    private LcdElement? _menuHit;
    private const float HandleRadius = 5f;

    // Rubber-band selection on the preview (canvas coordinates).
    private PointF? _bandStart;
    private PointF _bandEnd;
    private bool _bandAdditive;

    public MainForm(bool startInTray = false)
    {
        Text = "Rigglow";
        Size = new Size(1280, 800);
        StartPosition = FormStartPosition.CenterScreen;
        _startInTray = startInTray;
        if (startInTray)
        {
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
        }

        CreateSlots();

        BuildUi();
        WireEngine();
        RefreshList(_cfg.Screen);
        InitUndo();
    }

    private void BuildUi()
    {
        var tools = BuildToolbar();

        var status = new StatusStrip();
        status.Items.AddRange([_deviceLabel, new ToolStripSeparator(), _infoLabel, _pageLabel, _sensorLabel]);

        var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, FixedPanel = FixedPanel.Panel1 };
        right.Panel1.Controls.Add(_list);
        right.Panel2.Controls.Add(_grid);

        var main = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2 };
        main.Panel1.Controls.Add(_preview);
        main.Panel2.Controls.Add(right);

        Controls.Add(main);
        Controls.Add(tools);
        Controls.Add(status);

        // Place the dividers once the window has a real size. Started in the tray (--tray) it is created minimized,
        // where any splitter distance is out of range and WinForms throws.
        bool splitsPlaced = false;
        void PlaceSplits()
        {
            if (splitsPlaced || WindowState == FormWindowState.Minimized || main.Width < 600 || right.Height < 300) return;
            main.SplitterDistance = Math.Max(300, main.Width - 430);
            right.SplitterDistance = 200;
            splitsPlaced = true;
        }
        Load += (_, _) => PlaceSplits();
        Resize += (_, _) => PlaceSplits();
        VisibleChanged += (_, _) => PlaceSplits();

        _list.SelectedIndexChanged += (_, _) => { if (!_updatingSelection) OnSelectionChanged(); };
        _grid.PropertyValueChanged += (_, e) =>
        {
            if (e.ChangedItem?.PropertyDescriptor?.Name == nameof(ScreenSettings.Rotation) && e.OldValue is ScreenRotation old)
            {
                RescaleForRotation(old, _cfg.Screen.Rotation);
            }
            // Choosing a sensor yourself stops the item following the automatic pick.
            var changed = e.ChangedItem?.PropertyDescriptor?.Name;
            if (changed == nameof(ISensorElement.SensorId))
                foreach (var t in _grid.SelectedObjects.OfType<ISensorElement>()) t.AutoSensor = null;
            if (changed == nameof(GraphElement.Sensor2Id))
                foreach (var t in _grid.SelectedObjects.OfType<GraphElement>()) t.AutoSensor2 = null;
            if (_grid.SelectedObject is ScreenSettings) ConfigureServices();
            if (changed == nameof(LcdElement.Page)) FillPageCombo();
            RefreshSelectedItemsText();
            MarkDirty();
        };

        _preview.ContextMenuStrip = CreateContextMenu(fromPreview: true);
        _list.ContextMenuStrip = CreateContextMenu(fromPreview: false);
        _list.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            int i = _list.IndexFromPoint(e.Location);
            // Keep a multi-selection when right-clicking inside it; otherwise select just the clicked row.
            if (i >= 0 && !_list.GetSelected(i)) SetSelection([_list.Items[i]]);
        };

        _preview.MouseDown += Preview_MouseDown;
        _preview.MouseMove += Preview_MouseMove;
        _preview.MouseUp += Preview_MouseUp;
        _preview.MouseDoubleClick += Preview_MouseDoubleClick;
        _preview.Resize += (_, _) => EndTextEdit(commit: true);
        _preview.Paint += Preview_Paint;

        _saveTimer.Tick += (_, _) => { SaveIfDirty(); UpdatePageStatus(); };
        _saveTimer.Start();

        ApplyTheme(main, right, status);
    }


    private void WireEngine()
    {
        WireEngines();
        SensorService.Instance.Updated += () => UiPost(OnSensorsUpdated);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        BuildTray();
        ConfigureServices();
        SensorService.Instance.Start();
        Device.KrakenService.Instance.Start(); // pump/fan curves and readings; the Kraken screen uses its connection
        foreach (var slot in _slots) slot.Engine.Start();
        StartLighting();
        SystemEvents.SessionSwitch += OnSessionSwitch;
        Task.Run(RefreshStartupEntry);
        TakeScreenshotIfAsked();
        if (_startInTray)
        {
            Hide();
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
        }
    }

    // ---------- system tray ----------

    private readonly NotifyIcon _tray = new() { Text = "Rigglow" };
    private readonly bool _startInTray;
    private bool _exiting;
    private bool _trayTipShown;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private void BuildTray()
    {
        Icon = AppIcon();
        _tray.Icon = AppIcon(System.Windows.Forms.SystemInformation.SmallIconSize);
        var menu = new ContextMenuStrip();
        var show = new ToolStripMenuItem("Show editor", null, (_, _) => ShowFromTray()) { Font = new Font(menu.Font, FontStyle.Bold) };
        var send = new ToolStripMenuItem("Send to screen", null, (_, _) => _sendButton.Checked = !_sendButton.Checked);
        var closeToTray = new ToolStripMenuItem("Close button keeps running in tray", null, (_, _) =>
        {
            _cfg.Screen.CloseToTray = !_cfg.Screen.CloseToTray;
            _grid.Refresh();
            MarkDirty();
        });
        var startup = new ToolStripMenuItem("Start with Windows (in tray)", null, (_, _) => SetStartWithWindows(!StartsWithWindows()));
        var lighting = new ToolStripMenuItem("RGB lighting…", null, (_, _) => ShowLighting());
        var cooling = new ToolStripMenuItem("Cooling…", null, (_, _) => ShowCooling());
        menu.Items.AddRange([show, lighting, cooling, CreateSceneMenu(), new ToolStripSeparator(), send, closeToTray, startup, new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitApp())]);
        menu.Opening += (_, _) =>
        {
            send.Checked = _sendButton.Checked;
            closeToTray.Checked = _cfg.Screen.CloseToTray;
            startup.Checked = StartsWithWindows();
            startup.Text = IsAdministrator() ? "Start with Windows (as admin, in tray)" : "Start with Windows (in tray)";
        };
        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowFromTray(); };
        _tray.Visible = true;

        // Minimise goes to the tray.
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) HideToTray(); };
    }

    private void HideToTray()
    {
        Hide();
        ResetPageToAuto(); // the screen goes back to cycling pages
        if (!_trayTipShown)
        {
            _trayTipShown = true;
            _tray.ShowBalloonTip(3000, "Rigglow is still running", "The screen keeps updating. Click the tray icon to open the editor.", ToolTipIcon.Info);
        }
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    /// <summary>A small "screen" glyph for the tray: dark panel with a coloured bar.</summary>
    /// <summary>The app icon (app.ico, embedded), at the best size for <paramref name="size"/> if given.</summary>
    internal static Icon AppIcon(Size? size = null)
    {
        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("ThermalLcd.app.ico");
        if (stream == null) return SystemIcons.Application;
        return size is { } s ? new Icon(stream, s) : new Icon(stream);
    }

    private void UiPost(Action a)
    {
        if (!IsHandleCreated || IsDisposed) return;
        try { BeginInvoke(a); } catch (InvalidOperationException) { /* closing */ }
    }

    private void OnSensorsUpdated()
    {
        var svc = SensorService.Instance;
        if (svc.Error != null) { _sensorLabel.Text = "Sensors: " + svc.Error; return; }
        var all = svc.All;
        bool cpuTemp = all.Any(r => r.HardwareType == HardwareType.Cpu && r.Type == SensorType.Temperature && r.Value > 0);
        _sensorLabel.Text = $"Sensors: {all.Count}" + (cpuTemp ? "" : " (no CPU temperature: install the PawnIO driver and run as admin)");

        ApplyAutoSensors();
        ApplyAutoSensorsToOtherScreens();
    }

    /// <summary>
    /// Bind items that ask for a sensor automatically (default layout, templates). Items whose sensor isn't
    /// available yet (e.g. CPU temperature without admin) keep asking and get bound once it appears.
    /// </summary>
    private void ApplyAutoSensors()
    {
        var svc = SensorService.Instance;
        if (!svc.IsReady) return;
        bool changed = false;
        lock (_engine.ConfigLock)
        {
            if (!_cfg.Screen.AutoSensorRepairDone)
            {
                RestoreAutoSensors();
                _cfg.Screen.AutoSensorRepairDone = true;
                changed = true;
            }

            // Auto items follow the best sensor (e.g. the real CPU clock once the driver is there); picking a sensor
            // yourself in the property panel turns this off for that item.
            foreach (var el in _cfg.Elements.OfType<ISensorElement>().Where(e => e.AutoSensor != null))
            {
                var id = svc.FindAuto(el.AutoSensor!)?.Id ?? "";
                if (id == el.SensorId) continue;
                el.SensorId = id; // empty = not available, shows "--" instead of a misleading 0
                changed = true;
            }
            foreach (var gr in _cfg.Elements.OfType<GraphElement>().Where(e => e.AutoSensor2 != null))
            {
                var id = svc.FindAuto(gr.AutoSensor2!)?.Id ?? "";
                if (id == gr.Sensor2Id) continue;
                gr.Sensor2Id = id;
                changed = true;
            }
        }
        if (changed) { _grid.Refresh(); MarkDirtySilently(); }
    }

    /// <summary>
    /// One-off repair for items added before auto items kept following their sensor: give template and default-layout
    /// items back their auto sensor, recognised by name and text, so they get re-pointed (e.g. at the graphics card
    /// rather than integrated graphics, or physical rather than virtual memory).
    /// </summary>
    private void RestoreAutoSensors()
    {
        var known = Templates.All.SelectMany(t => t.Create()).Concat(LayoutConfig.CreateDefault().Elements)
            .OfType<TextElement>().Where(e => e.AutoSensor != null)
            .GroupBy(e => (e.Name, e.Template)).ToDictionary(g => g.Key, g => g.First().AutoSensor);
        foreach (var el in _cfg.Elements.OfType<TextElement>().Where(e => e.AutoSensor == null))
            if (known.TryGetValue((el.Name, el.Template), out var key))
                el.AutoSensor = key;
    }

    // ---------- templates ----------

    /// <summary>Template menu, one submenu per category (Text, Graphs, Gauges, Media).</summary>
    private ToolStripItem[] CreateTemplateItems(Func<PointF?> placement) =>
        Templates.All.GroupBy(t => t.Category).Select(g =>
        {
            var sub = new ToolStripMenuItem(g.Key.Length > 0 ? g.Key : "Other");
            sub.DropDownItems.AddRange(g.Select(t => (ToolStripItem)new ToolStripMenuItem(t.Name, null, (_, _) => AddTemplate(t, placement()))
            { ToolTipText = t.Description }).ToArray());
            return (ToolStripItem)sub;
        }).ToArray();

    /// <summary>Add a template's items as a new group, at the given canvas point (or near the top-left).</summary>
    private void AddTemplate(LayoutTemplate template, PointF? at)
    {
        var items = template.Create();
        int ox = (int)(at?.X ?? 40), oy = (int)(at?.Y ?? 40);
        string group;
        lock (_engine.ConfigLock)
        {
            var used = _cfg.Elements.Select(e => e.Group).ToHashSet();
            int n = 1;
            while (used.Contains($"{template.Name} {n}")) n++;
            group = $"{template.Name} {n}";
            foreach (var el in items)
            {
                el.X += ox;
                el.Y += oy;
                el.Group = group;
                if (el.Page == 0) el.Page = _engine.ForcedPage;
                _cfg.Elements.Add(el);
            }
        }
        RefreshList(items);
        ApplyAutoSensors();
        var missing = items.OfType<ISensorElement>().Where(e => e.AutoSensor != null && string.IsNullOrEmpty(e.SensorId))
            .Select(e => ((LcdElement)e).Name).Distinct().ToList();
        _infoLabel.Text = missing.Count == 0
            ? $"Added “{group}”. Drag it into place; Alt+click edits a single part."
            : $"Added “{group}”; not readable yet: {string.Join(", ", missing)}"
              + (missing.Any(n => n.StartsWith("CPU")) ? " (CPU sensors need the PawnIO driver and admin)." : ".");
        MarkDirty();
    }

    // ---------- list / editing ----------

    private void RefreshList(object? select) => RefreshList(select == null ? null : [select]);

    private void RefreshList(IEnumerable<object>? select)
    {
        _updatingSelection = true;
        _list.BeginUpdate();
        _list.Items.Clear();
        _list.Items.Add(_cfg.Screen);
        lock (_engine.ConfigLock)
            foreach (var el in _cfg.Elements) _list.Items.Add(el);
        _list.EndUpdate();
        _updatingSelection = false;
        SetSelection(select ?? [_cfg.Screen]);
    }

    /// <summary>Re-read the list text (name, group, hidden) of the selected rows, keeping the selection.</summary>
    private void RefreshSelectedItemsText()
    {
        var selected = _list.SelectedIndices.Cast<int>().ToList();
        _updatingSelection = true;
        foreach (int i in selected) _list.Items[i] = _list.Items[i]; // re-reads ToString()
        foreach (int i in selected) _list.SetSelected(i, true);
        _updatingSelection = false;
    }

    private List<LcdElement> SelectedElements => _list.SelectedItems.OfType<LcdElement>().ToList();

    private void SetSelection(IEnumerable<object> items)
    {
        _updatingSelection = true;
        _list.BeginUpdate();
        _list.ClearSelected();
        int first = -1;
        foreach (var item in items)
        {
            int i = _list.Items.IndexOf(item);
            if (i < 0) continue;
            _list.SetSelected(i, true);
            if (first < 0) first = i;
        }
        if (first >= 0) _list.TopIndex = Math.Min(_list.TopIndex, first);
        _list.EndUpdate();
        _updatingSelection = false;
        OnSelectionChanged();
    }

    private void OnSelectionChanged()
    {
        var elements = SelectedElements;
        // The property grid edits every selected item at once (only the properties they share).
        if (elements.Count > 1) _grid.SelectedObjects = [.. elements];
        else _grid.SelectedObject = elements.Count == 1 ? elements[0] : _list.SelectedItems.Count > 0 ? _cfg.Screen : null;
        _preview.Invalidate();
    }

    /// <summary>The element plus the rest of its group (unless <paramref name="single"/>).</summary>
    private List<LcdElement> WithGroup(LcdElement el, bool single)
    {
        if (single || string.IsNullOrEmpty(el.Group)) return [el];
        lock (_engine.ConfigLock) return _cfg.Elements.Where(e => e.Group == el.Group).ToList();
    }

    private void SelectAll()
    {
        List<LcdElement> all;
        lock (_engine.ConfigLock) all = [.. _cfg.Elements];
        SetSelection(all);
    }

    private void GroupSelected()
    {
        var sel = SelectedElements;
        if (sel.Count < 2) { _infoLabel.Text = "Select two or more items to group them (Ctrl+click)."; return; }
        string name;
        lock (_engine.ConfigLock)
        {
            var used = _cfg.Elements.Select(e => e.Group).ToHashSet();
            int n = 1;
            while (used.Contains($"Group {n}")) n++;
            name = $"Group {n}";
            foreach (var el in sel) el.Group = name;
        }
        RefreshList(sel);
        _infoLabel.Text = $"Grouped {sel.Count} items as “{name}”. Alt+click picks a single member.";
        MarkDirty();
    }

    private void UngroupSelected()
    {
        var sel = SelectedElements;
        if (!sel.Any(e => e.Group.Length > 0)) return;
        lock (_engine.ConfigLock)
            foreach (var el in sel) el.Group = "";
        RefreshList(sel);
        MarkDirty();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Leave typing in the property grid alone.
        if (_grid.ContainsFocus || _textEditor != null) return base.ProcessCmdKey(ref msg, keyData);
        switch (keyData)
        {
            case Keys.Control | Keys.Z: Undo(); return true;
            case Keys.Control | Keys.Y:
            case Keys.Control | Keys.Shift | Keys.Z: Redo(); return true;
            case Keys.Control | Keys.A: SelectAll(); return true;
            case Keys.Control | Keys.C: CopySelected(); return true;
            case Keys.Control | Keys.X: CopySelected(cut: true); return true;
            case Keys.Control | Keys.V: Paste(); return true;
            case Keys.Control | Keys.D: DuplicateSelected(); return true;
            case Keys.Control | Keys.G: GroupSelected(); return true;
            case Keys.Control | Keys.Shift | Keys.G: UngroupSelected(); return true;
            case Keys.Delete: RemoveSelected(); return true;
            case Keys.F2: EditSelectedText(); return true;
            case Keys.Control | Keys.Oemplus:
            case Keys.Control | Keys.Add: ScaleSelected(1.1f); return true;
            case Keys.Control | Keys.OemMinus:
            case Keys.Control | Keys.Subtract: ScaleSelected(1 / 1.1f); return true;
        }
        // Arrow keys nudge the selection (Shift = 10 px), unless the item list has focus.
        if (!_list.Focused && SelectedElements.Count > 0)
        {
            int step = (keyData & Keys.Shift) != 0 ? 10 : 1;
            switch (keyData & ~Keys.Shift)
            {
                case Keys.Left: NudgeSelected(-step, 0); return true;
                case Keys.Right: NudgeSelected(step, 0); return true;
                case Keys.Up: NudgeSelected(0, -step); return true;
                case Keys.Down: NudgeSelected(0, step); return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private Size Canvas => _engine.CanvasSize.IsEmpty ? new Size(_cfg.Screen.FallbackWidth, _cfg.Screen.FallbackHeight) : _engine.CanvasSize;

    private void AddText()
    {
        var c = Canvas;
        var el = new TextElement { Name = "Text", Template = "Hello", X = c.Width / 2, Y = c.Height / 2 - 20, Align = TextAlignment.Center };
        AddElement(el);
    }

    private void AddSensor()
    {
        using var dlg = new SensorPickerForm();
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Selected is not { } r) return;
        AddElement(new TextElement
        {
            Name = r.Name,
            Template = "{name} {value}{unit}",
            SensorId = r.Id,
            Decimals = r.Type is SensorType.Voltage or SensorType.Throughput or SensorType.Current ? 2 : 0,
            X = 20,
            Y = 20,
            FontSize = 28,
        });
    }

    private void AddIcon()
    {
        using var dlg = new IconPickerForm(IconElement.DefaultFont, null);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.SelectedGlyph.Length == 0) return;
        var c = Canvas;
        AddElement(new IconElement
        {
            Name = "Icon " + dlg.SelectedGlyph,
            Glyph = dlg.SelectedGlyph,
            FontFamily = dlg.SelectedFont,
            Size = 64,
            X = c.Width / 2 - 32,
            Y = c.Height / 2 - 32,
        });
    }

    private void AddImage()
    {
        using var dlg = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.ico|All files|*.*" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        int w = 0, h = 0;
        try
        {
            // Fit large pictures to half the canvas so they don't swamp the screen.
            using var img = Image.FromFile(dlg.FileName);
            var c = Canvas;
            float s = Math.Min(1f, Math.Min(c.Width / 2f / img.Width, c.Height / 2f / img.Height));
            if (s < 1f) { w = (int)(img.Width * s); h = (int)(img.Height * s); }
        }
        catch (Exception ex) { MessageBox.Show(this, "Can't read that image: " + ex.Message, Text); return; }
        AddElement(new ImageElement { Name = Path.GetFileNameWithoutExtension(dlg.FileName), Path = dlg.FileName, Width = w, Height = h, X = 20, Y = 20 });
    }

    private const string VideoFilter = "Videos & GIFs|*.mp4;*.mkv;*.webm;*.mov;*.avi;*.wmv;*.m4v;*.gif|All files|*.*";

    private void AddVideo()
    {
        using var dlg = new OpenFileDialog { Filter = VideoFilter };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var c = Canvas;
        int w = Math.Max(64, c.Width / 3), h = Math.Max(36, w * 9 / 16);
        AddElement(new VideoElement { Name = Path.GetFileNameWithoutExtension(dlg.FileName), Path = dlg.FileName, Width = w, Height = h, X = 20, Y = 20 });
    }

    // ---------- background ----------

    private ToolStripItem[] CreateBackgroundItems() =>
    [
        new ToolStripMenuItem("Solid colour…", null, (_, _) => SetBackgroundColor()),
        new ToolStripMenuItem("Image…", null, (_, _) => SetBackgroundFile(BackgroundMode.Image)),
        new ToolStripMenuItem("Looping video / GIF…", null, (_, _) => SetBackgroundFile(BackgroundMode.Video)),
    ];

    private void SetBackgroundColor()
    {
        var oldColor = _cfg.Screen.BackgroundColor;
        var oldMode = _cfg.Screen.Mode;
        // Preview on the screen while picking; put things back if cancelled.
        var picked = ColorPickerDialog.Show(this, oldColor, live =>
        {
            lock (_engine.ConfigLock)
            {
                _cfg.Screen.BackgroundColor = live;
                _cfg.Screen.Mode = BackgroundMode.Color;
            }
        });
        lock (_engine.ConfigLock)
        {
            _cfg.Screen.BackgroundColor = picked ?? oldColor;
            _cfg.Screen.Mode = picked == null ? oldMode : BackgroundMode.Color;
        }
        if (picked == null) return;
        _grid.Refresh();
        MarkDirty();
    }

    private void SetBackgroundFile(BackgroundMode mode)
    {
        using var dlg = new OpenFileDialog
        {
            Filter = mode == BackgroundMode.Video ? VideoFilter : "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif|All files|*.*",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        lock (_engine.ConfigLock)
        {
            if (mode == BackgroundMode.Video) _cfg.Screen.VideoPath = dlg.FileName;
            else _cfg.Screen.ImagePath = dlg.FileName;
            _cfg.Screen.Mode = mode;
        }
        _grid.Refresh();
        MarkDirty();
    }

    private void AddElement(LcdElement el)
    {
        if (_pendingPlacement is { } p)
        {
            el.X = (int)p.X;
            el.Y = (int)p.Y;
        }
        el.Page = _engine.ForcedPage; // on the page being edited (0 = every page)
        lock (_engine.ConfigLock) _cfg.Elements.Add(el);
        RefreshList(el);
        MarkDirty();
    }

    private void RemoveSelected()
    {
        var sel = SelectedElements;
        if (sel.Count == 0) return;
        lock (_engine.ConfigLock)
            foreach (var el in sel) _cfg.Elements.Remove(el);
        RefreshList((object?)null);
        MarkDirty();
    }

    /// <summary>Move every selected item one step earlier (-1, drawn behind) or later (+1, drawn on top), keeping their order.</summary>
    private void MoveSelected(int delta)
    {
        var sel = SelectedElements.ToHashSet();
        if (sel.Count == 0) return;
        lock (_engine.ConfigLock)
        {
            var list = _cfg.Elements;
            if (delta < 0)
            {
                for (int i = 1; i < list.Count; i++)
                    if (sel.Contains(list[i]) && !sel.Contains(list[i - 1])) (list[i], list[i - 1]) = (list[i - 1], list[i]);
            }
            else
            {
                for (int i = list.Count - 2; i >= 0; i--)
                    if (sel.Contains(list[i]) && !sel.Contains(list[i + 1])) (list[i], list[i + 1]) = (list[i + 1], list[i]);
            }
        }
        RefreshList(sel);
        MarkDirty();
    }

    // ---------- orientation ----------

    private void SetRotation(ScreenRotation rotation)
    {
        var old = _cfg.Screen.Rotation;
        if (old == rotation) return;
        lock (_engine.ConfigLock) _cfg.Screen.Rotation = rotation;
        RescaleForRotation(old, rotation);
        _grid.Refresh();
        MarkDirty();
    }

    private static bool IsPortrait(ScreenRotation r) => r is ScreenRotation.Rotate90 or ScreenRotation.Rotate270;

    /// <summary>
    /// Switching between landscape and portrait swaps the canvas width and height
    /// (1280×480 becomes 480×1280), so move every item proportionally to keep it on screen.
    /// </summary>
    private void RescaleForRotation(ScreenRotation oldRotation, ScreenRotation newRotation)
    {
        if (IsPortrait(oldRotation) == IsPortrait(newRotation)) return;
        var native = _engine.NativeSize.IsEmpty
            ? new Size(_cfg.Screen.FallbackWidth, _cfg.Screen.FallbackHeight)
            : _engine.NativeSize;
        var from = IsPortrait(oldRotation) ? new Size(native.Height, native.Width) : native;
        var to = new Size(from.Height, from.Width);
        if (from.Width <= 0 || from.Height <= 0) return;

        lock (_engine.ConfigLock)
            foreach (var el in _cfg.Elements)
            {
                el.X = (int)Math.Round(el.X * (double)to.Width / from.Width);
                el.Y = (int)Math.Round(el.Y * (double)to.Height / from.Height);
            }
    }

    // ---------- preview drag ----------

    private RectangleF ImageRect()
    {
        var c = _engine.CanvasSize;
        if (c.IsEmpty) return RectangleF.Empty;
        var cs = _preview.ClientSize;
        float s = Math.Min(cs.Width / (float)c.Width, cs.Height / (float)c.Height);
        float w = c.Width * s, h = c.Height * s;
        return new RectangleF((cs.Width - w) / 2, (cs.Height - h) / 2, w, h);
    }

    private PointF ToCanvas(Point p)
    {
        var r = ImageRect();
        if (r.IsEmpty) return PointF.Empty;
        float s = r.Width / _engine.CanvasSize.Width;
        return new PointF((p.X - r.X) / s, (p.Y - r.Y) / s);
    }

    private LcdElement? HitTest(PointF canvasPoint)
    {
        var boxes = _engine.Hitboxes;
        for (int i = boxes.Length - 1; i >= 0; i--)
            if (boxes[i].Box.Contains(canvasPoint)) return boxes[i].Element;
        return null;
    }

    private void Preview_MouseDown(object? sender, MouseEventArgs e)
    {
        if (_textEditor != null) { EndTextEdit(commit: true); if (e.Clicks > 1) return; }
        var pt = ToCanvas(e.Location);
        var hit = HitTest(pt);
        bool single = (ModifierKeys & Keys.Alt) != 0;
        bool additive = (ModifierKeys & (Keys.Control | Keys.Shift)) != 0;
        var selected = SelectedElements;

        if (e.Button == MouseButtons.Right)
        {
            // Select what's under the cursor (keeping an existing multi-selection), and remember where to add new items.
            _menuPoint = pt;
            _menuHit = hit;
            if (hit == null) SetSelection([_cfg.Screen]);
            else if (!selected.Contains(hit)) SetSelection(WithGroup(hit, single));
            return;
        }
        if (e.Button != MouseButtons.Left) return;

        if (HandleAt(e.Location, out var handleOwner, out var handleBox) is var handle && handle != ResizeHandle.None)
        {
            float startSize = handleOwner switch { IconElement i => i.Size, TextElement t => t.FontSize, _ => 0 };
            var group = selected.Count > 1
                ? selected.Select(el => (el, el.ShallowCopy(), BoxOf(el) ?? RectangleF.Empty)).ToList()
                : null;
            _resize = new ResizeState(handleOwner!, handle, handleBox, startSize, group);
            CaptureSnapLines(group != null ? selected : [handleOwner!]);
            return;
        }

        if (hit == null)
        {
            // Empty space: start a selection box.
            _bandStart = pt;
            _bandEnd = pt;
            _bandAdditive = additive;
            return;
        }

        var unit = WithGroup(hit, single);
        if (additive)
        {
            // Ctrl/Shift+click toggles the item (or its whole group) in the selection.
            SetSelection(unit.All(selected.Contains) ? selected.Except(unit) : selected.Union(unit));
            return;
        }

        if (!unit.All(selected.Contains)) { SetSelection(unit); selected = unit; }
        _dragStart = selected.ToDictionary(el => el, el => new Point(el.X, el.Y));
        _dragStartCanvas = pt;
        _dragStartBox = Union(selected.Select(BoxOf).OfType<RectangleF>());
        CaptureSnapLines(selected);
        if (_list.Focused) ActiveControl = null; // so arrow keys nudge instead of moving through the list
    }

    private void Preview_MouseMove(object? sender, MouseEventArgs e)
    {
        var pt = ToCanvas(e.Location);
        if (_resize != null)
        {
            ApplyResize(_resize, SnapResizePoint(pt, _resize.ResizeHandle), (ModifierKeys & Keys.Shift) != 0);
            _preview.Invalidate();
        }
        else if (_dragStart != null)
        {
            var (dx, dy) = SnapDrag((int)Math.Round(pt.X - _dragStartCanvas.X), (int)Math.Round(pt.Y - _dragStartCanvas.Y));
            lock (_engine.ConfigLock)
                foreach (var (el, start) in _dragStart)
                {
                    el.X = start.X + dx;
                    el.Y = start.Y + dy;
                }
            _preview.Invalidate();
        }
        else if (_bandStart != null)
        {
            _bandEnd = pt;
            _preview.Invalidate();
        }
        else
        {
            _preview.Cursor = HandleAt(e.Location, out _, out _) switch
            {
                ResizeHandle.TopLeft or ResizeHandle.BottomRight => Cursors.SizeNWSE,
                ResizeHandle.TopRight or ResizeHandle.BottomLeft => Cursors.SizeNESW,
                ResizeHandle.Left or ResizeHandle.Right => Cursors.SizeWE,
                ResizeHandle.Top or ResizeHandle.Bottom => Cursors.SizeNS,
                _ => HitTest(pt) != null ? Cursors.SizeAll : Cursors.Default,
            };
        }
    }

    private void Preview_MouseUp(object? sender, MouseEventArgs e)
    {
        if (_resize != null)
        {
            _resize = null;
            ClearGuides();
            _preview.Invalidate();
            _grid.Refresh();
            MarkDirty();
            return;
        }
        if (_dragStart != null)
        {
            _dragStart = null;
            ClearGuides();
            _preview.Invalidate();
            _grid.Refresh();
            MarkDirty();
            return;
        }
        if (_bandStart is not { } start) return;
        _bandStart = null;
        var band = NormalizedRect(start, _bandEnd);
        _preview.Invalidate();

        if (band.Width < 3 && band.Height < 3)
        {
            // A plain click on empty space.
            if (!_bandAdditive) SetSelection([_cfg.Screen]);
            return;
        }
        var inBand = _engine.Hitboxes.Where(h => h.Box.IntersectsWith(band))
            .SelectMany(h => WithGroup(h.Element, (ModifierKeys & Keys.Alt) != 0))
            .Distinct().ToList();
        SetSelection(_bandAdditive ? SelectedElements.Union(inBand) : inBand.Count > 0 ? inBand : [_cfg.Screen]);
    }

    // ---------- resizing ----------

    private RectangleF CanvasToScreen(RectangleF box)
    {
        var r = ImageRect();
        float s = r.IsEmpty ? 1 : r.Width / _engine.CanvasSize.Width;
        return new RectangleF(r.X + box.X * s, r.Y + box.Y * s, box.Width * s, box.Height * s);
    }

    private RectangleF? BoxOf(LcdElement el)
    {
        foreach (var (e, box) in _engine.Hitboxes)
            if (e == el) return box;
        return null;
    }

    /// <summary>ResizeHandle positions around a box; edge handles only for images (icons and text scale uniformly).</summary>
    private static IEnumerable<(ResizeHandle, PointF)> HandlePoints(RectangleF b, bool edges)
    {
        float cx = b.X + b.Width / 2, cy = b.Y + b.Height / 2;
        yield return (ResizeHandle.TopLeft, new PointF(b.Left - 2, b.Top - 2));
        yield return (ResizeHandle.TopRight, new PointF(b.Right + 2, b.Top - 2));
        yield return (ResizeHandle.BottomRight, new PointF(b.Right + 2, b.Bottom + 2));
        yield return (ResizeHandle.BottomLeft, new PointF(b.Left - 2, b.Bottom + 2));
        if (!edges) yield break;
        yield return (ResizeHandle.Top, new PointF(cx, b.Top - 2));
        yield return (ResizeHandle.Right, new PointF(b.Right + 2, cy));
        yield return (ResizeHandle.Bottom, new PointF(cx, b.Bottom + 2));
        yield return (ResizeHandle.Left, new PointF(b.Left - 2, cy));
    }

    /// <summary>
    /// Where resize handles go: around the one selected item (edge handles too for boxed items), or around
    /// the whole selection when several are selected (corners only: the group scales evenly).
    /// </summary>
    private (RectangleF Box, bool Edges)? HandleFrame()
    {
        var sel = SelectedElements;
        if (sel.Count == 1) return BoxOf(sel[0]) is { } one ? (one, sel[0] is ISizedElement) : null;
        if (sel.Count < 2) return null;
        var all = Union(sel.Select(BoxOf).OfType<RectangleF>());
        return all.IsEmpty ? null : (all, false);
    }

    /// <summary>The resize handle under a preview (screen) point.</summary>
    private ResizeHandle HandleAt(Point screenPoint, out LcdElement? element, out RectangleF canvasBox)
    {
        element = null;
        canvasBox = RectangleF.Empty;
        var sel = SelectedElements;
        if (HandleFrame() is not { } frame) return ResizeHandle.None;
        var (box, edges) = frame;
        foreach (var (h, p) in HandlePoints(CanvasToScreen(box), edges))
        {
            if (Math.Abs(screenPoint.X - p.X) <= HandleRadius + 1 && Math.Abs(screenPoint.Y - p.Y) <= HandleRadius + 1)
            {
                element = sel[0];
                canvasBox = box;
                return h;
            }
        }
        return ResizeHandle.None;
    }

    private void ApplyResize(ResizeState rs, PointF p, bool freeAspect)
    {
        var b = rs.StartBox;
        if (b.Width <= 0 || b.Height <= 0) return;
        var h = rs.ResizeHandle;
        bool moveL = h is ResizeHandle.TopLeft or ResizeHandle.Left or ResizeHandle.BottomLeft;
        bool moveR = h is ResizeHandle.TopRight or ResizeHandle.Right or ResizeHandle.BottomRight;
        bool moveT = h is ResizeHandle.TopLeft or ResizeHandle.Top or ResizeHandle.TopRight;
        bool moveB = h is ResizeHandle.BottomLeft or ResizeHandle.Bottom or ResizeHandle.BottomRight;
        const float min = 4;

        float left = b.Left, top = b.Top, right = b.Right, bottom = b.Bottom;
        if (moveL) left = Math.Min(p.X, right - min);
        if (moveR) right = Math.Max(p.X, left + min);
        if (moveT) top = Math.Min(p.Y, bottom - min);
        if (moveB) bottom = Math.Max(p.Y, top + min);
        float w = right - left, ht = bottom - top;

        bool corner = (moveL || moveR) && (moveT || moveB);
        bool free = rs.Group == null && rs.Element is ISizedElement && (!corner || freeAspect);
        if (!free)
        {
            // Keep proportions, anchored at the opposite corner.
            float s = Math.Max(w / b.Width, ht / b.Height);
            s = Math.Max(s, min / Math.Min(b.Width, b.Height));
            w = b.Width * s;
            ht = b.Height * s;
            left = moveL ? b.Right - w : b.Left;
            top = moveT ? b.Bottom - ht : b.Top;
        }

        lock (_engine.ConfigLock)
        {
            if (rs.Group != null)
            {
                // Scale every item about the corner opposite the handle.
                float s = w / b.Width, ax = moveL ? b.Right : b.Left, ay = moveT ? b.Bottom : b.Top;
                foreach (var (el, start, box) in rs.Group) ScaleElement(el, start, box, s, ax, ay);
                return;
            }
            switch (rs.Element)
            {
                case ISizedElement img:
                    img.Width = (int)Math.Round(w);
                    img.Height = (int)Math.Round(ht);
                    rs.Element.X = (int)Math.Round(left);
                    rs.Element.Y = (int)Math.Round(top);
                    break;
                case IconElement icon:
                    icon.Size = (float)Math.Round(rs.StartSize * w / b.Width, 1);
                    icon.X = (int)Math.Round(left);
                    icon.Y = (int)Math.Round(top);
                    break;
                case TextElement text:
                    text.FontSize = (float)Math.Round(rs.StartSize * ht / b.Height, 1);
                    // X is the left edge, centre or right edge depending on alignment.
                    text.X = (int)Math.Round(text.Align switch
                    {
                        TextAlignment.Center => left + w / 2,
                        TextAlignment.Right => left + w,
                        _ => left,
                    });
                    text.Y = (int)Math.Round(top);
                    break;
            }
        }
    }

    /// <summary>Scale the selection by a factor (Ctrl + / Ctrl -) about its top-left corner, keeping the layout between items.</summary>
    private void ScaleSelected(float factor)
    {
        var sel = SelectedElements;
        if (sel.Count == 0) return;
        var all = Union(sel.Select(BoxOf).OfType<RectangleF>());
        lock (_engine.ConfigLock)
            foreach (var el in sel)
                ScaleElement(el, el.ShallowCopy(), BoxOf(el) ?? RectangleF.Empty, factor, all.Left, all.Top);
        _grid.Refresh();
        MarkDirty();
    }

    /// <summary>
    /// Set <paramref name="el"/> to <paramref name="start"/> scaled by <paramref name="s"/> about the point (ax, ay):
    /// position, size, text size and the little measurements that should grow with it (line widths, gaps, corners).
    /// </summary>
    private static void ScaleElement(LcdElement el, LcdElement start, RectangleF startBox, float s, float ax, float ay)
    {
        static int I(float v) => (int)Math.Round(v);
        static float F(float v) => (float)Math.Round(Math.Clamp(v, 1, 400), 1);
        el.X = I(ax + (start.X - ax) * s);
        el.Y = I(ay + (start.Y - ay) * s);
        switch (el, start)
        {
            case (TextElement t, TextElement t0):
                t.FontSize = Math.Max(4, F(t0.FontSize * s));
                if (t0.MaxWidth > 0) t.MaxWidth = Math.Max(8, I(t0.MaxWidth * s));
                return;
            case (IconElement i, IconElement i0):
                i.Size = Math.Max(4, F(i0.Size * s));
                return;
        }
        if (el is ISizedElement sized && start is ISizedElement sized0)
        {
            // 0 means "automatic" for images: fix the size from what was on screen when needed.
            int w0 = sized0.Width > 0 ? sized0.Width : sized0.Height > 0 ? 0 : I(startBox.Width);
            int h0 = sized0.Height > 0 ? sized0.Height : sized0.Width > 0 ? 0 : I(startBox.Height);
            sized.Width = w0 > 0 ? Math.Max(4, I(w0 * s)) : 0;
            sized.Height = h0 > 0 ? Math.Max(4, I(h0 * s)) : 0;
        }
        switch (el, start)
        {
            case (GaugeElement g, GaugeElement g0):
                g.Thickness = g0.Thickness > 0 ? F(g0.Thickness * s) : 0;
                if (g0.FontSize > 0) g.FontSize = F(g0.FontSize * s);
                break;
            case (GraphElement g, GraphElement g0):
                g.LineWidth = F(g0.LineWidth * s);
                if (g0.FontSize > 0) g.FontSize = F(g0.FontSize * s);
                break;
            case (VisualizerElement v, VisualizerElement v0):
                v.Gap = I(v0.Gap * s);
                break;
            case (ForecastElement f, ForecastElement f0):
                if (f0.FontSize > 0) f.FontSize = F(f0.FontSize * s);
                break;
            case (AlbumArtElement a, AlbumArtElement a0):
                a.CornerRadius = I(a0.CornerRadius * s);
                break;
        }
    }

    private static RectangleF NormalizedRect(PointF a, PointF b) =>
        RectangleF.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    private void Preview_Paint(object? sender, PaintEventArgs e)
    {
        var r = ImageRect();
        if (r.IsEmpty) return;
        float s = r.Width / _engine.CanvasSize.Width;
        RectangleF ToScreen(RectangleF box) => new(r.X + box.X * s, r.Y + box.Y * s, box.Width * s, box.Height * s);

        var selected = SelectedElements.ToHashSet();
        if (selected.Count > 0)
        {
            using var pen = new Pen(Color.DeepSkyBlue, 1) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            foreach (var (el, box) in _engine.Hitboxes)
            {
                if (!selected.Contains(el)) continue;
                var b = ToScreen(box);
                e.Graphics.DrawRectangle(pen, b.X - 2, b.Y - 2, b.Width + 4, b.Height + 4);
            }

            // Resize handles: around the one selected item, or around the whole selection (scales the group).
            if (_bandStart == null && HandleFrame() is { } hf)
            {
                var (frame, edges) = hf;
                using var fill = new SolidBrush(Color.White);
                using var edge = new Pen(Color.DeepSkyBlue, 1.5f);
                if (selected.Count > 1)
                {
                    var f = ToScreen(frame);
                    using var outline = new Pen(Color.FromArgb(160, Color.DeepSkyBlue), 1);
                    e.Graphics.DrawRectangle(outline, f.X - 2, f.Y - 2, f.Width + 4, f.Height + 4);
                }
                foreach (var (_, p) in HandlePoints(ToScreen(frame), edges))
                {
                    var hr = new RectangleF(p.X - HandleRadius + 1, p.Y - HandleRadius + 1, HandleRadius * 2 - 2, HandleRadius * 2 - 2);
                    e.Graphics.FillRectangle(fill, hr);
                    e.Graphics.DrawRectangle(edge, hr.X, hr.Y, hr.Width, hr.Height);
                }
            }
        }

        if (_bandStart is { } start)
        {
            var b = ToScreen(NormalizedRect(start, _bandEnd));
            using var fill = new SolidBrush(Color.FromArgb(40, Color.DeepSkyBlue));
            using var pen = new Pen(Color.DeepSkyBlue, 1);
            e.Graphics.FillRectangle(fill, b);
            e.Graphics.DrawRectangle(pen, b.X, b.Y, b.Width, b.Height);
        }
        DrawGuides(e.Graphics, r, s);
    }

    // ---------- files ----------

    private void SaveIfDirty()
    {
        if (!_dirty) return;
        _dirty = false;
        try { lock (_engine.ConfigLock) _cfg.Save(_active.Path); }
        catch (Exception ex) { _infoLabel.Text = "Save failed: " + ex.Message; }
    }

    private void ImportLayout()
    {
        using var dlg = new OpenFileDialog { Filter = "Layout (*.json)|*.json|All files|*.*" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var loaded = LayoutConfig.Load(dlg.FileName);
            lock (_engine.ConfigLock)
            {
                _cfg.Screen = loaded.Screen;
                _cfg.Elements = loaded.Elements;
            }
            RefreshList(null);
            ConfigureServices();
            MarkDirty();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Import failed"); }
    }

    private void ExportLayout()
    {
        using var dlg = new SaveFileDialog { Filter = "Layout (*.json)|*.json", FileName = "layout.json" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try { lock (_engine.ConfigLock) _cfg.Save(dlg.FileName); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Export failed"); }
    }

    // ---------- all settings ----------

    /// <summary>Make sure what's on screen is on disk before it's archived.</summary>
    private void FlushSettings()
    {
        EndTextEdit(commit: true);
        SaveIfDirty();
        _lighting.Save();
    }

    private void BackUpSettings()
    {
        FlushSettings();
        using var dlg = new SaveFileDialog
        {
            Filter = "Rigglow settings (*.zip)|*.zip", FileName = $"Rigglow settings {DateTime.Now:yyyy-MM-dd}.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            int n = SettingsBackup.Export(dlg.FileName);
            _infoLabel.Text = $"Saved {n} settings files to {Path.GetFileName(dlg.FileName)}.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Backup failed"); }
    }

    private void RestoreSettings()
    {
        using var dlg = new OpenFileDialog
        {
            Filter = "Rigglow settings (*.zip)|*.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        List<string> names;
        try { names = SettingsBackup.Check(dlg.FileName); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Can't restore this file"); return; }

        if (MessageBox.Show(this,
                "Restore these settings?\n\n  " + string.Join("\n  ", names) +
                "\n\nThey replace your current ones (anything not in the file stays as it is). " +
                "Your current settings are backed up first, and Rigglow restarts.",
                "Restore settings", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

        FlushSettings();
        try { SettingsBackup.StageRestore(dlg.FileName); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Restore failed"); return; }
        // The new copy waits for this one to exit, then puts the files in place before loading anything.
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restarted") { UseShellExecute = false });
        ExitApp();
    }

    private void OpenBackupsFolder()
    {
        Directory.CreateDirectory(SettingsBackup.BackupFolder);
        Process.Start(new ProcessStartInfo(SettingsBackup.BackupFolder) { UseShellExecute = true });
    }

    // ---------- admin ----------

    private static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void RestartAsAdmin()
    {
        SaveIfDirty();
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restarted") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception)
        {
            return; // elevation cancelled: keep running as we are
        }
        // Closing releases the screen; the elevated copy keeps retrying until it gets it.
        ExitApp();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing && _cfg.Screen.CloseToTray)
        {
            e.Cancel = true;
            SaveIfDirty();
            HideToTray();
            return;
        }
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _tray.Visible = false;
        _tray.Dispose();
        _saveTimer.Stop();
        foreach (var slot in _slots) slot.Engine.Dispose();
        StopLighting();
        Device.KrakenService.Instance.RestoreLiquidCurves();
        _dirty = true;
        SaveIfDirty();
        SensorService.Instance.Dispose();
        base.OnFormClosing(e);
    }
}
