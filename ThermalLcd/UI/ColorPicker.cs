using System.ComponentModel;
using System.Drawing.Design;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms.Design;

namespace ThermalLcd.UI;

/// <summary>
/// Colour picker: saturation/brightness square, hue and transparency sliders, hex and RGBA fields,
/// a palette, recent colours and a screen eyedropper. Raises <see cref="ColorChanged"/> while you drag (for live preview).
/// </summary>
public sealed class ColorPickerControl : Control
{
    private static readonly Color[] Palette =
    [
        Hex("FFFFFF"), Hex("D1D5DB"), Hex("9CA3AF"), Hex("4B5563"), Hex("1F2937"), Hex("000000"),
        Color.Transparent, Hex("50BEFF"), Hex("FF8C3C"), Hex("5AC878"), Hex("B48CFF"), Hex("FFD246"),
        Hex("EF4444"), Hex("F97316"), Hex("F59E0B"), Hex("EAB308"), Hex("84CC16"), Hex("22C55E"),
        Hex("14B8A6"), Hex("06B6D4"), Hex("3B82F6"), Hex("6366F1"), Hex("A855F7"), Hex("EC4899"),
    ];

    private const int Columns = 12;

    private readonly Color _original;
    private float _h, _s, _v; // hue 0-360, saturation and value 0-1
    private int _a = 255;
    private bool _updatingFields;
    private enum Drag { None, Square, Hue, Alpha }
    private Drag _drag;

    private readonly TextBox _hex = new() { BorderStyle = BorderStyle.FixedSingle, CharacterCasing = CharacterCasing.Upper, MaxLength = 9 };
    private readonly NumericUpDown _r = Num(), _g = Num(), _b = Num(), _alpha = Num();
    private readonly Button _pick = new() { Text = "Pick from screen", FlatStyle = FlatStyle.System };
    private readonly Button _done = new() { Text = "Done", FlatStyle = FlatStyle.System };

    // Layout (logical pixels, scaled by DPI in Scale()).
    private Rectangle _square, _hueBar, _alphaBar, _preview, _paletteArea, _recentArea;
    private int _cell;

    public Color Color { get; private set; }
    public bool Cancelled { get; private set; }
    public event Action<Color>? ColorChanged;
    public event Action? Finished;

    public ColorPickerControl(Color start)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Panel;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 9f);
        _original = start;
        SetFromColor(start, raise: false);

        Controls.AddRange([_hex, _r, _g, _b, _alpha, _pick, _done]);
        foreach (Control c in Controls)
        {
            c.BackColor = Theme.Card;
            c.ForeColor = Theme.Text;
            if (c is Button b)
            {
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = Theme.Border;
                b.FlatAppearance.MouseOverBackColor = Theme.CardHover;
            }
        }
        DoLayout();
        SyncFields();

        _hex.TextChanged += (_, _) =>
        {
            if (_updatingFields) return;
            if (TryParseHex(_hex.Text, out var c)) SetFromColor(c, raise: true, updateHexBox: false);
        };
        _hex.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Finish(); } };
        foreach (var n in new[] { _r, _g, _b, _alpha })
            n.ValueChanged += (_, _) =>
            {
                if (_updatingFields) return;
                SetFromColor(Color.FromArgb((int)_alpha.Value, (int)_r.Value, (int)_g.Value, (int)_b.Value), raise: true);
            };
        _pick.Click += (_, _) => PickFromScreen();
        _done.Click += (_, _) => Finish();
    }

    private static NumericUpDown Num() => new() { Minimum = 0, Maximum = 255, BorderStyle = BorderStyle.FixedSingle, TextAlign = HorizontalAlignment.Right };

    private int S(int v) => (int)Math.Round(v * DeviceDpi / 96f);

    private void DoLayout()
    {
        int pad = S(12), w = S(276);
        _square = new Rectangle(pad, pad, w - S(32), S(160));
        _hueBar = new Rectangle(_square.Right + S(10), pad, S(22), _square.Height);
        _alphaBar = new Rectangle(pad, _square.Bottom + S(10), w, S(14));

        int y = _alphaBar.Bottom + S(12);
        _preview = new Rectangle(pad, y, S(56), S(26));
        _hex.SetBounds(_preview.Right + S(8), y + S(2), S(84), S(24));
        _pick.SetBounds(_hex.Right + S(8), y, w + pad - (_hex.Right + S(8)), S(27));

        y += S(36);
        int numW = S(52), gap = (w - 4 * (numW + S(14))) / 3;
        int x = pad;
        foreach (var n in new[] { _r, _g, _b, _alpha })
        {
            n.SetBounds(x + S(14), y, numW, S(24));
            x += numW + S(14) + gap;
        }

        y += S(36);
        _cell = (w - (Columns - 1) * S(4)) / Columns;
        _paletteArea = new Rectangle(pad, y + S(16), w, 2 * _cell + S(4));
        _recentArea = new Rectangle(pad, _paletteArea.Bottom + S(22), w, _cell);
        _done.SetBounds(pad + w - S(84), _recentArea.Bottom + S(12), S(84), S(28));
        Size = new Size(w + 2 * pad, _done.Bottom + pad);
    }

    // ---------- colour state ----------

    private Color Current => FromHsv(_h, _s, _v, _a);

    private void SetFromColor(Color c, bool raise, bool updateHexBox = true)
    {
        _a = c.A;
        ToHsv(c, out var h, out _s, out _v);
        if (_s > 0 && _v > 0) _h = h; // keep the hue when the colour is grey/black, so the sliders don't jump
        Color = Color.FromArgb(c.A, c.R, c.G, c.B);
        SyncFields(updateHexBox);
        Invalidate();
        if (raise) ColorChanged?.Invoke(Color);
    }

    private void SetFromHsv(bool raise = true)
    {
        Color = Current;
        SyncFields();
        Invalidate();
        if (raise) ColorChanged?.Invoke(Color);
    }

    private void SyncFields(bool updateHexBox = true)
    {
        _updatingFields = true;
        if (updateHexBox) _hex.Text = ToHex(Color);
        _r.Value = Color.R;
        _g.Value = Color.G;
        _b.Value = Color.B;
        _alpha.Value = Color.A;
        _updatingFields = false;
    }

    private void Finish()
    {
        AddRecent(Color);
        Finished?.Invoke();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            Cancelled = true;
            Color = _original;
            ColorChanged?.Invoke(_original);
            Finished?.Invoke();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ---------- mouse ----------

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (_square.Contains(e.Location)) _drag = Drag.Square;
        else if (_hueBar.Contains(e.Location)) _drag = Drag.Hue;
        else if (_alphaBar.Contains(e.Location)) _drag = Drag.Alpha;
        else if (SwatchAt(e.Location) is { } c)
        {
            SetFromColor(c, raise: true);
            if (e.Clicks >= 2) Finish(); // double-click a swatch: pick it and close
            return;
        }
        else if (new Rectangle(_preview.X, _preview.Y, _preview.Width / 2, _preview.Height).Contains(e.Location))
        {
            SetFromColor(_original, raise: true); // click the "before" half to go back
            return;
        }
        Capture = _drag != Drag.None;
        Track(e.Location);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag != Drag.None) Track(e.Location);
        else Cursor = _square.Contains(e.Location) || _hueBar.Contains(e.Location) || _alphaBar.Contains(e.Location) || SwatchAt(e.Location) != null
            ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _drag = Drag.None;
        Capture = false;
    }

    private void Track(Point p)
    {
        static float Clamp01(float v) => Math.Clamp(v, 0f, 1f);
        switch (_drag)
        {
            case Drag.Square:
                _s = Clamp01((p.X - _square.X) / (float)(_square.Width - 1));
                _v = 1 - Clamp01((p.Y - _square.Y) / (float)(_square.Height - 1));
                if (_a == 0) _a = 255; // picking a colour from "transparent" should show it
                break;
            case Drag.Hue:
                _h = Clamp01((p.Y - _hueBar.Y) / (float)(_hueBar.Height - 1)) * 360f;
                if (_s == 0) { _s = 1; _v = Math.Max(_v, 0.8f); } // dragging hue on grey: make the hue visible
                break;
            case Drag.Alpha:
                _a = (int)Math.Round(Clamp01((p.X - _alphaBar.X) / (float)(_alphaBar.Width - 1)) * 255);
                break;
            default: return;
        }
        SetFromHsv();
    }

    private Color? SwatchAt(Point p)
    {
        for (int i = 0; i < Palette.Length; i++)
            if (SwatchRect(_paletteArea, i).Contains(p)) return Palette[i];
        var recent = Recent;
        for (int i = 0; i < recent.Count; i++)
            if (SwatchRect(_recentArea, i).Contains(p)) return recent[i];
        return null;
    }

    private Rectangle SwatchRect(Rectangle area, int i) =>
        new(area.X + i % Columns * (_cell + S(4)), area.Y + i / Columns * (_cell + S(4)), _cell, _cell);

    // ---------- drawing ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // Saturation (→) / brightness (↓) square for the current hue.
        using (var hue = new SolidBrush(FromHsv(_h, 1, 1, 255))) g.FillRectangle(hue, _square);
        using (var white = new LinearGradientBrush(_square, Color.White, Color.FromArgb(0, Color.White), LinearGradientMode.Horizontal))
            g.FillRectangle(white, _square);
        using (var black = new LinearGradientBrush(_square, Color.FromArgb(0, Color.Black), Color.Black, LinearGradientMode.Vertical))
            g.FillRectangle(black, _square);
        Outline(g, _square);
        var sp = new PointF(_square.X + _s * (_square.Width - 1), _square.Y + (1 - _v) * (_square.Height - 1));
        Knob(g, sp, S(7), Color.FromArgb(255, Color));

        // Hue bar.
        using (var hueBrush = new LinearGradientBrush(_hueBar, Color.Red, Color.Red, LinearGradientMode.Vertical))
        {
            hueBrush.InterpolationColors = new ColorBlend
            {
                Colors = [Color.Red, Color.Yellow, Color.Lime, Color.Cyan, Color.Blue, Color.Magenta, Color.Red],
                Positions = [0, 1 / 6f, 2 / 6f, 3 / 6f, 4 / 6f, 5 / 6f, 1],
            };
            using var path = Rounded(_hueBar, S(4));
            g.FillPath(hueBrush, path);
        }
        float hy = _hueBar.Y + _h / 360f * (_hueBar.Height - 1);
        SliderMark(g, new RectangleF(_hueBar.X - S(2), hy - S(3), _hueBar.Width + S(4), S(6)));

        // Transparency bar over a checkerboard.
        using (var path = Rounded(_alphaBar, S(4)))
        {
            var state = g.Save();
            g.SetClip(path);
            Checker(g, _alphaBar, S(5));
            var solid = Color.FromArgb(255, Color);
            using var alpha = new LinearGradientBrush(_alphaBar, Color.FromArgb(0, solid), solid, LinearGradientMode.Horizontal);
            g.FillRectangle(alpha, _alphaBar);
            g.Restore(state);
        }
        float ax = _alphaBar.X + _a / 255f * (_alphaBar.Width - 1);
        SliderMark(g, new RectangleF(ax - S(3), _alphaBar.Y - S(2), S(6), _alphaBar.Height + S(4)));

        // Before | after.
        Checker(g, _preview, S(5));
        var left = new Rectangle(_preview.X, _preview.Y, _preview.Width / 2, _preview.Height);
        var right = Rectangle.FromLTRB(left.Right, _preview.Y, _preview.Right, _preview.Bottom);
        using (var before = new SolidBrush(_original)) g.FillRectangle(before, left);
        using (var after = new SolidBrush(Color)) g.FillRectangle(after, right);
        Outline(g, _preview);

        // RGBA labels.
        using var muted = new SolidBrush(Theme.Muted);
        foreach (var (n, label) in new[] { (_r, "R"), (_g, "G"), (_b, "B"), (_alpha, "A") })
            g.DrawString(label, Font, muted, n.Left - S(13), n.Top + S(3));

        // Palette and recent colours.
        g.DrawString("Palette", Font, muted, _paletteArea.X - S(2), _paletteArea.Y - S(17));
        for (int i = 0; i < Palette.Length; i++) Swatch(g, SwatchRect(_paletteArea, i), Palette[i]);
        g.DrawString("Recent", Font, muted, _recentArea.X - S(2), _recentArea.Y - S(17));
        var recent = Recent;
        if (recent.Count == 0)
            g.DrawString("colours you pick show up here", Font, muted, _recentArea.X + S(48), _recentArea.Y - S(17));
        for (int i = 0; i < recent.Count; i++) Swatch(g, SwatchRect(_recentArea, i), recent[i]);
    }

    private void Swatch(Graphics g, Rectangle r, Color c)
    {
        using var path = Rounded(r, S(4));
        var state = g.Save();
        g.SetClip(path);
        Checker(g, r, S(4));
        using (var b = new SolidBrush(c)) g.FillRectangle(b, r);
        g.Restore(state);
        bool selected = c.ToArgb() == Color.ToArgb();
        using var pen = new Pen(selected ? Theme.Accent : Color.FromArgb(60, 255, 255, 255), selected ? S(2) : 1);
        g.DrawPath(pen, path);
    }

    private static void Checker(Graphics g, Rectangle r, int size)
    {
        using var light = new SolidBrush(Color.White);
        using var dark = new SolidBrush(Color.FromArgb(204, 204, 204));
        g.FillRectangle(light, r);
        for (int y = r.Top; y < r.Bottom; y += size)
            for (int x = r.Left + ((y - r.Top) / size % 2) * size; x < r.Right; x += size * 2)
                g.FillRectangle(dark, x, y, Math.Min(size, r.Right - x), Math.Min(size, r.Bottom - y));
    }

    private void Knob(Graphics g, PointF c, float r, Color fill)
    {
        using var b = new SolidBrush(fill);
        g.FillEllipse(b, c.X - r, c.Y - r, 2 * r, 2 * r);
        using var outer = new Pen(Color.White, S(2));
        g.DrawEllipse(outer, c.X - r, c.Y - r, 2 * r, 2 * r);
        using var shade = new Pen(Color.FromArgb(120, 0, 0, 0), 1);
        g.DrawEllipse(shade, c.X - r - 1, c.Y - r - 1, 2 * r + 2, 2 * r + 2);
    }

    private void SliderMark(Graphics g, RectangleF r)
    {
        using var path = Rounded(Rectangle.Round(r), S(3));
        using var fill = new SolidBrush(Color.White);
        using var pen = new Pen(Color.FromArgb(140, 0, 0, 0), 1);
        g.FillPath(fill, path);
        g.DrawPath(pen, path);
    }

    private static void Outline(Graphics g, Rectangle r)
    {
        using var pen = new Pen(Color.FromArgb(60, 0, 0, 0));
        g.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // ---------- eyedropper ----------

    private void PickFromScreen()
    {
        var picked = EyedropperForm.Pick();
        if (picked is { } c) SetFromColor(Color.FromArgb(_a == 0 ? 255 : _a, c), raise: true);
    }

    // ---------- recent colours (shared, saved next to the layout) ----------

    private static readonly string RecentFile =
        SettingsFiles.PathOf("recent-colors.txt");
    private static List<Color>? _recent;

    private static List<Color> Recent
    {
        get
        {
            if (_recent != null) return _recent;
            _recent = [];
            try
            {
                if (File.Exists(RecentFile))
                    foreach (var line in File.ReadAllLines(RecentFile))
                        if (TryParseHex(line, out var c)) _recent.Add(c);
            }
            catch { /* no history */ }
            return _recent;
        }
    }

    public static void AddRecent(Color c)
    {
        var list = Recent;
        list.RemoveAll(x => x.ToArgb() == c.ToArgb());
        list.Insert(0, c);
        if (list.Count > Columns) list.RemoveRange(Columns, list.Count - Columns);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecentFile)!);
            File.WriteAllLines(RecentFile, list.Select(ToHex));
        }
        catch { /* not critical */ }
    }

    // ---------- conversions ----------

    private static Color Hex(string s) => TryParseHex(s, out var c) ? c : Color.Black;

    public static string ToHex(Color c) => c.A == 255 ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary>#RGB, #RRGGBB or #AARRGGBB (the # is optional).</summary>
    public static bool TryParseHex(string? text, out Color color)
    {
        color = Color.Empty;
        var s = (text ?? "").Trim().TrimStart('#');
        if (s.Length == 3) s = string.Concat(s.Select(ch => new string(ch, 2)));
        if (s.Length == 6) s = "FF" + s;
        if (s.Length != 8 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return false;
        color = Color.FromArgb(unchecked((int)v));
        return true;
    }

    private static void ToHsv(Color c, out float h, out float s, out float v)
    {
        float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f;
        float max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        h = d == 0 ? 0 : max == r ? 60 * (((g - b) / d % 6 + 6) % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        s = max == 0 ? 0 : d / max;
        v = max;
    }

    private static Color FromHsv(float h, float s, float v, int a)
    {
        h = (h % 360 + 360) % 360;
        float c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        var (r, g, b) = (int)(h / 60) switch
        {
            0 => (c, x, 0f),
            1 => (x, c, 0f),
            2 => (0f, c, x),
            3 => (0f, x, c),
            4 => (x, 0f, c),
            _ => (c, 0f, x),
        };
        static int B(float f) => Math.Clamp((int)Math.Round(f * 255), 0, 255);
        return Color.FromArgb(Math.Clamp(a, 0, 255), B(r + m), B(g + m), B(b + m));
    }
}

/// <summary>Full-screen snapshot with a magnifier; click a pixel to pick its colour, Esc to cancel.</summary>
internal sealed class EyedropperForm : Form
{
    private readonly Bitmap _shot;
    private Point _mouse;
    public Color? Picked { get; private set; }

    private EyedropperForm(Bitmap shot, Rectangle bounds)
    {
        _shot = shot;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        TopMost = true;
        ShowInTaskbar = false;
        Cursor = Cursors.Cross;
        DoubleBuffered = true;
        KeyPreview = true;
    }

    public static Color? Pick()
    {
        var bounds = SystemInformation.VirtualScreen;
        using var shot = new Bitmap(bounds.Width, bounds.Height);
        using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        using var form = new EyedropperForm(shot, bounds);
        form.ShowDialog();
        return form.Picked;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
        base.OnKeyDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _mouse = e.Location;
        Invalidate();
        base.OnMouseMove(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) Picked = PixelAt(e.Location);
        Close();
    }

    private Color PixelAt(Point p) =>
        _shot.GetPixel(Math.Clamp(p.X, 0, _shot.Width - 1), Math.Clamp(p.Y, 0, _shot.Height - 1));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.DrawImageUnscaled(_shot, 0, 0);

        // Magnifier: 11×11 pixels at 10×, beside the cursor.
        const int n = 11, zoom = 10;
        int size = n * zoom;
        var box = new Rectangle(_mouse.X + 20, _mouse.Y + 20, size, size + 26);
        if (box.Right > ClientSize.Width) box.X = _mouse.X - 20 - box.Width;
        if (box.Bottom > ClientSize.Height) box.Y = _mouse.Y - 20 - box.Height;

        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.FillRectangle(Brushes.Black, box.X - 2, box.Y - 2, box.Width + 4, box.Height + 4);
        g.DrawImage(_shot, new Rectangle(box.X, box.Y, size, size),
            new Rectangle(_mouse.X - n / 2, _mouse.Y - n / 2, n, n), GraphicsUnit.Pixel);
        g.PixelOffsetMode = PixelOffsetMode.Default;
        using var pen = new Pen(Color.White, 2);
        g.DrawRectangle(pen, box.X + n / 2 * zoom, box.Y + n / 2 * zoom, zoom, zoom);

        var c = PixelAt(_mouse);
        using var swatch = new SolidBrush(c);
        g.FillRectangle(swatch, box.X, box.Y + size + 2, 22, 22);
        using var font = new Font("Segoe UI", 10f, FontStyle.Bold);
        g.DrawString(ColorPickerControl.ToHex(c), font, Brushes.White, box.X + 28, box.Y + size + 3);
    }
}

/// <summary>The picker as a small window (used for Screen › Background › Solid colour).</summary>
public static class ColorPickerDialog
{
    public static Color? Show(IWin32Window owner, Color start, Action<Color>? live = null)
    {
        using var form = new Form
        {
            Text = "Choose a colour", FormBorderStyle = FormBorderStyle.FixedToolWindow, StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        var picker = new ColorPickerControl(start);
        form.Controls.Add(picker);
        Theme.Apply(form);
        if (live != null) picker.ColorChanged += live;
        picker.Finished += () => form.DialogResult = picker.Cancelled ? DialogResult.Cancel : DialogResult.OK;
        var result = form.ShowDialog(owner);
        if (result != DialogResult.OK)
        {
            live?.Invoke(start);
            return null;
        }
        ColorPickerControl.AddRecent(picker.Color);
        return picker.Color;
    }
}

/// <summary>Property-panel editor for every Color: opens the picker as a drop-down, previewing live.</summary>
public sealed class ModernColorEditor : UITypeEditor
{
    public override UITypeEditorEditStyle GetEditStyle(ITypeDescriptorContext? context) => UITypeEditorEditStyle.DropDown;

    public override object? EditValue(ITypeDescriptorContext? context, IServiceProvider provider, object? value)
    {
        if (provider.GetService(typeof(IWindowsFormsEditorService)) is not IWindowsFormsEditorService svc) return value;
        var start = value is Color c ? c : Color.White;
        using var picker = new ColorPickerControl(start);
        picker.ColorChanged += live => SetLive(context, live);
        picker.Finished += svc.CloseDropDown;
        svc.DropDownControl(picker);
        if (picker.Cancelled) { SetLive(context, start); return start; }
        ColorPickerControl.AddRecent(picker.Color);
        return picker.Color;
    }

    /// <summary>Apply the colour while the picker is open, so the preview and the screen follow along.</summary>
    private static void SetLive(ITypeDescriptorContext? context, Color c)
    {
        if (context?.PropertyDescriptor is not { } pd || context.Instance is not { } instance) return;
        try { pd.SetValue(instance, c); }
        catch { /* the final value is applied when the picker closes anyway */ }
    }

    public override bool GetPaintValueSupported(ITypeDescriptorContext? context) => true;

    public override void PaintValue(PaintValueEventArgs e)
    {
        if (e.Value is not Color c) return;
        var r = e.Bounds;
        using var light = new SolidBrush(Color.White);
        using var dark = new SolidBrush(Color.FromArgb(204, 204, 204));
        e.Graphics.FillRectangle(light, r);
        for (int y = r.Top; y < r.Bottom; y += 4)
            for (int x = r.Left + ((y - r.Top) / 4 % 2) * 4; x < r.Right; x += 8)
                e.Graphics.FillRectangle(dark, x, y, Math.Min(4, r.Right - x), Math.Min(4, r.Bottom - y));
        using var b = new SolidBrush(c);
        e.Graphics.FillRectangle(b, r);
    }
}

/// <summary>Shows colours as #RRGGBB (or #AARRGGBB when see-through) in the property panel and accepts typed hex.</summary>
public sealed class HexColorConverter : ColorConverter
{
    public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType) =>
        destinationType == typeof(string) && value is Color c
            ? c.A == 0 ? "Transparent" : ColorPickerControl.ToHex(c)
            : base.ConvertTo(context, culture, value, destinationType);

    public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value) =>
        value is string s && ColorPickerControl.TryParseHex(s, out var c) ? c : base.ConvertFrom(context, culture, value);

    public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => false;
}
