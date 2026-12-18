using ThermalLcd.Layout;

namespace ThermalLcd.UI;

/// <summary>
/// Toolbar and right-click menu, built from the same few groups:
/// File · Undo/Redo · Add · Templates · Remove · Arrange · Screen, with page / live / admin on the right.
/// </summary>
public sealed partial class MainForm
{
    // ---------- icons from the Windows icon font ----------

    private static readonly Dictionary<string, Image> GlyphCache = [];

    /// <summary>A small toolbar image of a Segoe Fluent / MDL2 icon.</summary>
    private static Image Glyph(string hex)
    {
        if (GlyphCache.TryGetValue(hex, out var cached)) return cached;
        var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            string family = FontFamily.Families.Any(f => f.Name == IconElement.DefaultFont) ? IconElement.DefaultFont : "Segoe MDL2 Assets";
            using var font = new Font(family, 12, GraphicsUnit.Pixel);
            using var fmt = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoClip,
            };
            using var brush = new SolidBrush(Color.FromArgb(205, 210, 222));
            g.DrawString(char.ConvertFromUtf32(Convert.ToInt32(hex, 16)), font, brush, new RectangleF(0, 0, 16, 16), fmt);
        }
        GlyphCache[hex] = bmp;
        return bmp;
    }

    private static ToolStripMenuItem Item(string text, string? glyph, Action click, string? keys = null, string? tip = null) =>
        new(text, glyph == null ? null : Glyph(glyph), (_, _) => click())
        {
            ShortcutKeyDisplayString = keys, ToolTipText = tip,
        };

    // ---------- toolbar ----------

    private ToolStrip BuildToolbar()
    {
        var tools = new ToolStrip
        {
            GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(8, 6, 8, 6), RenderMode = ToolStripRenderMode.ManagerRenderMode,
            ShowItemToolTips = true,
        };

        var file = new ToolStripDropDownButton("File", Glyph("E8B7"));
        FillFileMenu(file);

        _undoButton.Image = Glyph("E7A7");
        _undoButton.DisplayStyle = ToolStripItemDisplayStyle.Image;
        _redoButton.Image = Glyph("E7A6");
        _redoButton.DisplayStyle = ToolStripItemDisplayStyle.Image;

        var add = new ToolStripDropDownButton("Add", Glyph("E710")) { ToolTipText = "Add text, sensor values, icons, pictures, videos, graphs, gauges…" };
        add.DropDownItems.AddRange(CreateAddItems(a => a()));
        var templates = new ToolStripDropDownButton("Templates", Glyph("ECA5")) { ToolTipText = "Ready-made blocks: network speed, CPU, graphs, gauges, now playing…" };
        templates.DropDownItems.AddRange(CreateTemplateItems(() => null));
        var remove = new ToolStripButton("Remove", Glyph("E74D"), (_, _) => RemoveSelected()) { ToolTipText = "Remove the selected items (Del)" };

        var arrange = new ToolStripDropDownButton("Arrange", Glyph("E8A9")) { ToolTipText = "Order, group and align the selected items" };
        FillArrangeMenu(arrange);
        var screen = new ToolStripDropDownButton("Screen", Glyph("E7F4")) { ToolTipText = "Background, orientation, night mode and screen settings" };
        FillScreenMenu(screen);
        var lighting = new ToolStripButton("Lighting", Glyph("E82F"), (_, _) => ShowLighting())
        {
            ToolTipText = "RGB lighting (through OpenRGB): colours, effects, temperature and music",
        };

        var cooling = new ToolStripButton("Cooling", Glyph("E9CA"), (_, _) => ShowCooling())
        {
            ToolTipText = "Kraken pump and fan speeds by liquid temperature",
        };

        tools.Items.AddRange([
            file, new ToolStripSeparator(),
            _undoButton, _redoButton, new ToolStripSeparator(),
            add, templates, remove, new ToolStripSeparator(),
            arrange, screen, lighting, cooling,
        ]);

        // Right-hand side (added right-to-left).
        if (!IsAdministrator())
            tools.Items.Add(new ToolStripButton("Restart as admin", Glyph("EA18"), (_, _) => RestartAsAdmin())
            {
                Alignment = ToolStripItemAlignment.Right,
                ToolTipText = "CPU temperature and power need administrator rights (and the PawnIO driver)",
            });
        _sendButton.Text = "Live";
        _sendButton.Image = Glyph("E7F4");
        _sendButton.Alignment = ToolStripItemAlignment.Right;
        _sendButton.ToolTipText = "Send the picture to the screen. Untick to release the screen (e.g. for TRCC).";
        tools.Items.Add(_sendButton);
        _pageCombo.Alignment = ToolStripItemAlignment.Right;
        tools.Items.Add(_pageCombo);
        _screenCombo.Alignment = ToolStripItemAlignment.Right;
        tools.Items.Add(_screenCombo);
        InitScreenCombo();
        InitPages();

        _sendButton.CheckedChanged += (_, _) => { foreach (var slot in _slots) slot.Engine.SendToDevice = _sendButton.Checked; };
        return tools;
    }

    // ---------- groups (shared by the toolbar and the right-click menu) ----------

    private ToolStripItem[] CreateAddItems(Action<Action> place) =>
    [
        Item("Text", "E8D2", () => place(AddText)),
        Item("Sensor value…", "E9D9", () => place(AddSensor), tip: "Text showing a live sensor (temperature, load, fan…)"),
        Item("Icon…", "E8B3", () => place(AddIcon)),
        Item("Image…", "EB9F", () => place(AddImage)),
        Item("Video / GIF…", "E714", () => place(AddVideo)),
        new ToolStripSeparator(),
        .. CreateWidgetItems(place),
    ];

    private void FillFileMenu(ToolStripDropDownItem owner)
    {
        owner.DropDownItems.AddRange([
            Item("Import layout…", "E8E5", ImportLayout),
            Item("Export layout…", "E74E", ExportLayout),
            new ToolStripSeparator(),
            Item("Back up all settings…", "E78C", BackUpSettings, tip: "Every screen layout, RGB lighting and fan curves in one file"),
            Item("Restore settings…", "E777", RestoreSettings, tip: "Load a settings backup (your current settings are backed up first)"),
            Item("Open backups folder", "E838", OpenBackupsFolder, tip: "Automatic backups: one a day and before each restore, the last 10 kept"),
        ]);
        if (!IsAdministrator())
            owner.DropDownItems.AddRange([new ToolStripSeparator(), Item("Restart as admin", "EA18", RestartAsAdmin)]);
        owner.DropDownItems.AddRange([
            new ToolStripSeparator(),
            Item("Hide to tray", "E921", HideToTray),
            Item("Exit", "E7E8", ExitApp, tip: "Stop Rigglow (the screen stops updating)"),
        ]);
    }

    private void FillArrangeMenu(ToolStripDropDownItem owner)
    {
        var forward = Item("Bring forward", "E74A", () => MoveSelected(1), tip: "Draw on top of the next item");
        var backward = Item("Send backward", "E74B", () => MoveSelected(-1), tip: "Draw behind the previous item");
        var group = Item("Group", "F168", GroupSelected, "Ctrl+G");
        var ungroup = Item("Ungroup", null, UngroupSelected, "Ctrl+Shift+G");
        var align = new ToolStripMenuItem("Align && distribute", Glyph("E8E4"));
        align.DropDownItems.AddRange(CreateAlignItems());
        var selectAll = Item("Select all", "E8B3", SelectAll, "Ctrl+A");
        owner.DropDownItems.AddRange([forward, backward, new ToolStripSeparator(), group, ungroup, new ToolStripSeparator(), align, selectAll]);

        owner.DropDownOpening += (_, _) =>
        {
            var sel = SelectedElements;
            var indices = sel.Select(el => _cfg.Elements.IndexOf(el)).ToList();
            // Movable if some selected item has an unselected neighbour on that side.
            backward.Enabled = indices.Any(i => i > 0 && !sel.Contains(_cfg.Elements[i - 1]));
            forward.Enabled = indices.Any(i => i < _cfg.Elements.Count - 1 && !sel.Contains(_cfg.Elements[i + 1]));
            group.Enabled = sel.Count >= 2;
            ungroup.Enabled = sel.Any(el => el.Group.Length > 0);
            align.Enabled = sel.Count > 0;
            selectAll.Enabled = _cfg.Elements.Count > 0;
        };
    }

    private void FillScreenMenu(ToolStripDropDownItem owner)
    {
        var background = new ToolStripMenuItem("Background", Glyph("EB9F"));
        background.DropDownItems.AddRange(CreateBackgroundItems());
        var orientation = new ToolStripMenuItem("Orientation", Glyph("E7AD"));
        foreach (var o in Orientations)
            orientation.DropDownItems.Add(new ToolStripMenuItem(o.Label, null, (_, _) => SetRotation(o.Rotation)) { Tag = o.Rotation });
        var live = Item("Send to screen", "E7F4", () => _sendButton.Checked = !_sendButton.Checked);
        var night = Item("Night mode", "E708", () => ToggleScreenSetting(s => s.NightMode = !s.NightMode),
            tip: "Dim the screen at night (times and brightness in Screen settings)");
        var settings = Item("Screen settings…", "E713", () => SetSelection([_cfg.Screen]),
            tip: "Pages, night & idle, ping host, weather location, FPS, quality…");
        owner.DropDownItems.AddRange([background, orientation, new ToolStripSeparator(), live, night, new ToolStripSeparator(), settings]);

        owner.DropDownOpening += (_, _) =>
        {
            live.Checked = _sendButton.Checked;
            night.Checked = _cfg.Screen.NightMode;
            foreach (ToolStripMenuItem item in orientation.DropDownItems)
                item.Checked = (ScreenRotation)item.Tag! == _cfg.Screen.Rotation;
        };
    }

    private void ToggleScreenSetting(Action<ScreenSettings> change)
    {
        lock (_engine.ConfigLock) change(_cfg.Screen);
        _grid.Refresh();
        MarkDirty();
    }

    // ---------- right-click menu ----------

    /// <summary>Right-click menu with the same groups as the toolbar. From the preview, new items land where you clicked.</summary>
    private ContextMenuStrip CreateContextMenu(bool fromPreview)
    {
        var menu = new ContextMenuStrip { ShowItemToolTips = true };

        void AddHere(Action add)
        {
            _pendingPlacement = fromPreview ? _menuPoint : null;
            try { add(); }
            finally { _pendingPlacement = null; }
        }

        var undo = Item("Undo", "E7A7", Undo, "Ctrl+Z");
        var redo = Item("Redo", "E7A6", Redo, "Ctrl+Y");
        var add = new ToolStripMenuItem(fromPreview ? "Add here" : "Add", Glyph("E710"));
        add.DropDownItems.AddRange(CreateAddItems(AddHere));
        var templates = new ToolStripMenuItem(fromPreview ? "Add template here" : "Add template", Glyph("ECA5"));
        templates.DropDownItems.AddRange(CreateTemplateItems(() => fromPreview ? _menuPoint : null));
        var cut = Item("Cut", "E8C6", () => CopySelected(cut: true), "Ctrl+X");
        var copy = Item("Copy", "E8C8", () => CopySelected(), "Ctrl+C");
        var paste = Item(fromPreview ? "Paste here" : "Paste", "E77F", () => Paste(fromPreview ? _menuPoint : null), "Ctrl+V");
        var duplicate = Item("Duplicate", "F413", DuplicateSelected, "Ctrl+D");
        var remove = Item("Remove", "E74D", RemoveSelected, "Del");
        var matchFont = new ToolStripMenuItem("Match font size", Glyph("E8E9")) { ToolTipText = "Give all the selected text the same size" };
        var arrange = new ToolStripMenuItem("Arrange", Glyph("E8A9"));
        FillArrangeMenu(arrange);
        var screen = new ToolStripMenuItem("Screen", Glyph("E7F4"));
        FillScreenMenu(screen);
        var file = new ToolStripMenuItem("File", Glyph("E8B7"));
        FillFileMenu(file);

        menu.Items.AddRange([
            undo, redo, new ToolStripSeparator(),
            add, templates, new ToolStripSeparator(),
            cut, copy, paste, duplicate, new ToolStripSeparator(),
            remove, matchFont, arrange, new ToolStripSeparator(),
            screen, file,
        ]);

        menu.Opening += (_, _) =>
        {
            undo.Enabled = _undo.Count > 0;
            redo.Enabled = _redo.Count > 0;
            var sel = SelectedElements;
            remove.Enabled = cut.Enabled = copy.Enabled = duplicate.Enabled = sel.Count > 0;
            paste.Enabled = CanPaste();
            remove.Text = sel.Count switch { 0 => "Remove", 1 => $"Remove “{sel[0].Name}”", _ => $"Remove {sel.Count} items" };
            FillMatchFontMenu(matchFont, sel, fromPreview ? _menuHit : null);
        };
        return menu;
    }

    /// <summary>
    /// Sizes to choose from when only text is selected: the one you right-clicked, each size in use, or the average.
    /// Hidden for any other selection.
    /// </summary>
    private void FillMatchFontMenu(ToolStripMenuItem owner, List<LcdElement> sel, LcdElement? clicked)
    {
        owner.DropDownItems.Clear();
        var texts = sel.OfType<TextElement>().ToList();
        // Decide from the selection, not by reading owner.Visible back: while the menu is still opening,
        // WinForms reports every item as not visible.
        bool show = texts.Count >= 2 && texts.Count == sel.Count;
        owner.Visible = show;
        if (!show) return;

        static string Px(float size) => size.ToString("0.#") + " px";
        if (clicked is TextElement c && texts.Contains(c))
        {
            owner.DropDownItems.Add(new ToolStripMenuItem($"Like “{c.Name}” ({Px(c.FontSize)})", null, (_, _) => SetFontSize(texts, c.FontSize))
                { Font = new Font(owner.Font, FontStyle.Bold) });
            owner.DropDownItems.Add(new ToolStripSeparator());
        }
        foreach (var group in texts.GroupBy(t => t.FontSize).OrderByDescending(g => g.Key))
        {
            var names = string.Join(", ", group.Take(3).Select(t => t.Name)) + (group.Count() > 3 ? ", …" : "");
            owner.DropDownItems.Add(new ToolStripMenuItem($"{Px(group.Key)}   ({names})", null, (_, _) => SetFontSize(texts, group.Key)));
        }
        float average = (float)Math.Round(texts.Average(t => t.FontSize));
        owner.DropDownItems.Add(new ToolStripSeparator());
        owner.DropDownItems.Add(new ToolStripMenuItem($"Average ({Px(average)})", null, (_, _) => SetFontSize(texts, average)));
    }

    private void SetFontSize(List<TextElement> texts, float size)
    {
        lock (_engine.ConfigLock)
            foreach (var t in texts) t.FontSize = size;
        _grid.Refresh();
        MarkDirty();
        _infoLabel.Text = $"Set {texts.Count} text items to {size:0.#} px";
    }
}

public sealed partial class MainForm
{
    /// <summary>Diagnostic (--screenshot file.png): save a picture of the window a few seconds after start, then exit.</summary>
    public static string? ScreenshotPath { get; set; }

    private void TakeScreenshotIfAsked()
    {
        if (ScreenshotPath == null) return;
        bool lighting = ScreenshotPath.Contains("lighting", StringComparison.OrdinalIgnoreCase);
        if (lighting)
        {
            ShowLighting();
            if (ScreenshotPath.Contains("scenes", StringComparison.OrdinalIgnoreCase)) _lightingForm?.ShowTab(1);
            if (ScreenshotPath.Contains("auto", StringComparison.OrdinalIgnoreCase)) _lightingForm?.ShowTab(2);
        }
        bool cooling = ScreenshotPath.Contains("cooling", StringComparison.OrdinalIgnoreCase);
        if (cooling) ShowCooling();
        var timer = new System.Windows.Forms.Timer { Interval = lighting || cooling ? 12000 : 5000 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Form target = lighting && _lightingForm != null ? _lightingForm : cooling && _coolingForm != null ? _coolingForm : this;
            using var bmp = new Bitmap(target.Width, target.Height);
            target.DrawToBitmap(bmp, new Rectangle(Point.Empty, target.Size));
            bmp.Save(ScreenshotPath, System.Drawing.Imaging.ImageFormat.Png);
            ExitApp();
        };
        timer.Start();
    }
}
