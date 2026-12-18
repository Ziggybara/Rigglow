using System.ComponentModel;
using System.Drawing.Design;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using ThermalLcd.Layout;

namespace ThermalLcd.UI;

/// <summary>Browse the glyphs of an icon font (Segoe Fluent Icons by default) and pick one.</summary>
public sealed class IconPickerForm : Form
{
    /// <summary>Well-known Segoe Fluent Icons / Segoe MDL2 Assets code points (shared by both fonts).</summary>
    private static readonly (int Code, string Name)[] Common =
    [
        (0xE74A, "Up"), (0xE74B, "Down"), (0xE72B, "Back"), (0xE72A, "Forward"),
        (0xE70E, "Chevron up"), (0xE70D, "Chevron down"), (0xE76B, "Chevron left"), (0xE76C, "Chevron right"),
        (0xE710, "Add"), (0xE738, "Remove"), (0xE73E, "Check"), (0xE711, "Cancel"),
        (0xE7E8, "Power"), (0xE945, "Lightning"), (0xE9CA, "Frigid"), (0xE706, "Brightness"), (0xE708, "Moon"),
        (0xE713, "Settings"), (0xE9D9, "Diagnostic"), (0xE7BA, "Warning"), (0xE946, "Info"), (0xE783, "Error"),
        (0xE701, "Wi-Fi"), (0xE968, "Network"), (0xE774, "Globe"), (0xE753, "Cloud"),
        (0xE896, "Download"), (0xE898, "Upload"), (0xE895, "Sync"), (0xE72C, "Refresh"),
        (0xE7F4, "Monitor"), (0xE977, "PC"), (0xE7F8, "Laptop"),
        (0xE767, "Volume"), (0xE720, "Microphone"), (0xE7F6, "Headphones"),
        (0xE768, "Play"), (0xE769, "Pause"), (0xE71A, "Stop"),
        (0xE823, "Clock"), (0xE787, "Calendar"), (0xE80F, "Home"), (0xE8B7, "Folder"),
        (0xE734, "Star"), (0xE735, "Star (filled)"), (0xEB51, "Heart"), (0xEB52, "Heart (filled)"),
    ];


    private static readonly string[] CandidateFonts =
        ["Segoe Fluent Icons", "Segoe MDL2 Assets", "Segoe UI Symbol", "Webdings", "Wingdings", "Wingdings 2", "Wingdings 3"];

    private readonly ComboBox _font = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly CheckBox _commonOnly = new() { Text = "Common icons only", AutoSize = true, Checked = true, Padding = new Padding(8, 4, 0, 0) };
    private readonly TextBox _filter = new() { Width = 220, PlaceholderText = "Filter by name or hex code" };
    // Virtual + owner-drawn: only the cells on screen are ever drawn, so even fonts with
    // thousands of glyphs switch instantly. The image list only sets the cell size.
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.LargeIcon, MultiSelect = false, HideSelection = false,
        VirtualMode = true, OwnerDraw = true,
    };
    private readonly ImageList _cellSize = new() { ImageSize = new Size(48, 48) };
    private static readonly Dictionary<int, string> Names = Common.ToDictionary(c => c.Code, c => c.Name);
    private HashSet<int> _glyphs = [];
    private List<int> _shown = [];
    private Font? _glyphFont;
    private bool _loading;

    public string SelectedGlyph { get; private set; } = "";
    public string SelectedFont => (string)(_font.SelectedItem ?? IconElement.DefaultFont);

    public IconPickerForm(string currentFont, string? currentGlyph)
    {
        Text = "Choose an icon";
        Size = new Size(820, 620);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        _list.LargeImageList = _cellSize;

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(4) };
        top.Controls.AddRange([new Label { Text = "Font:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _font, _filter, _commonOnly]);

        var ok = new Button { Text = "Use icon", DialogResult = DialogResult.OK, Width = 100 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(4) };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        AcceptButton = ok;
        CancelButton = cancel;

        Controls.Add(_list);
        Controls.Add(top);
        Controls.Add(buttons);
        Theme.Apply(this);

        foreach (var f in CandidateFonts.Where(FontInstalled)) _font.Items.Add(f);
        if (!string.IsNullOrEmpty(currentFont) && FontInstalled(currentFont) && !_font.Items.Contains(currentFont)) _font.Items.Add(currentFont);
        _font.SelectedItem = _font.Items.Contains(currentFont) ? currentFont : _font.Items.Count > 0 ? _font.Items[0] : null;

        _font.SelectedIndexChanged += (_, _) => LoadFont();
        _filter.TextChanged += (_, _) => Fill();
        _commonOnly.CheckedChanged += (_, _) => Fill();
        _list.RetrieveVirtualItem += (_, e) =>
        {
            int code = _shown[e.ItemIndex];
            e.Item = new ListViewItem(Label(code)) { ToolTipText = code.ToString("X4") };
        };
        _list.DrawItem += DrawCell;
        _list.DoubleClick += (_, _) => { if (_list.SelectedIndices.Count > 0) { DialogResult = DialogResult.OK; Close(); } };
        FormClosing += (_, _) =>
        {
            if (DialogResult != DialogResult.OK) return;
            if (_list.SelectedIndices.Count == 0) { DialogResult = DialogResult.Cancel; return; }
            SelectedGlyph = _shown[_list.SelectedIndices[0]].ToString("X4");
        };

        LoadFont();
        if (int.TryParse(currentGlyph, System.Globalization.NumberStyles.HexNumber, null, out int cur) && _glyphs.Contains(cur))
        {
            if (!_shown.Contains(cur)) _commonOnly.Checked = false; // current icon isn't in the common list: show all
            int i = _shown.IndexOf(cur);
            if (i >= 0) { _list.SelectedIndices.Add(i); _list.EnsureVisible(i); }
        }
    }

    private static string Label(int code) => Names.TryGetValue(code, out var n) ? n : code.ToString("X4");

    private static bool IsIconFont(string family) =>
        family.Contains("Fluent Icons", StringComparison.OrdinalIgnoreCase) || family.Contains("MDL2", StringComparison.OrdinalIgnoreCase);

    private void LoadFont()
    {
        var family = SelectedFont;
        _loading = true; // changing the checkbox below must not trigger a second fill
        _commonOnly.Enabled = IsIconFont(family);
        if (!_commonOnly.Enabled) _commonOnly.Checked = false;
        _loading = false;

        var all = FontGlyphs.Supported(family);
        _glyphs = IsIconFont(family)
            ? all.Where(c => c >= 0xE000 && c <= 0xF8FF).ToHashSet()
            : all.Where(c => c > 0x20 && (c < 0x7F || c > 0xA0)).ToHashSet();

        _glyphFont?.Dispose();
        try { _glyphFont = new Font(family, 30, GraphicsUnit.Pixel); }
        catch (ArgumentException) { _glyphFont = new Font("Segoe UI", 30, GraphicsUnit.Pixel); }
        Fill();
    }

    private void Fill()
    {
        if (_loading) return;
        IEnumerable<int> codes = _commonOnly.Checked ? Common.Select(c => c.Code).Where(_glyphs.Contains) : _glyphs.Order();
        var f = _filter.Text.Trim();
        if (f.Length > 0)
            codes = codes.Where(c => c.ToString("X4").Contains(f, StringComparison.OrdinalIgnoreCase)
                                     || (Names.TryGetValue(c, out var n) && n.Contains(f, StringComparison.OrdinalIgnoreCase)));
        _shown = codes.ToList();
        _list.SelectedIndices.Clear();
        _list.VirtualListSize = _shown.Count;
        _list.Invalidate();
    }

    private void DrawCell(object? sender, DrawListViewItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _shown.Count || _glyphFont == null) return;
        var g = e.Graphics;
        var b = e.Bounds;
        bool selected = (e.State & ListViewItemStates.Selected) != 0 || _list.SelectedIndices.Contains(e.ItemIndex);
        g.FillRectangle(selected ? SystemBrushes.Highlight : SystemBrushes.Window, b);
        var fore = selected ? SystemBrushes.HighlightText : SystemBrushes.WindowText;

        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var glyphFmt = new StringFormat(StringFormat.GenericTypographic)
        { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoClip };
        g.DrawString(char.ConvertFromUtf32(_shown[e.ItemIndex]), _glyphFont, fore, new RectangleF(b.X, b.Y + 2, b.Width, 48), glyphFmt);

        using var labelFmt = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        g.DrawString(Label(_shown[e.ItemIndex]), _list.Font, fore, new RectangleF(b.X, b.Y + 52, b.Width, b.Height - 52), labelFmt);
    }

    private static bool FontInstalled(string name)
    {
        try { using var ff = new FontFamily(name); return true; }
        catch (ArgumentException) { return false; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cellSize.Dispose();
            _glyphFont?.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Code points a font actually contains (GDI GetFontUnicodeRanges, Basic Multilingual Plane).</summary>
internal static class FontGlyphs
{
    [DllImport("gdi32.dll")] private static extern uint GetFontUnicodeRanges(IntPtr hdc, IntPtr glyphSet);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

    public static List<int> Supported(string family)
    {
        var result = new List<int>();
        using var font = new Font(family, 12);
        using var g = Graphics.FromHwnd(IntPtr.Zero);
        var hdc = g.GetHdc();
        var hfont = font.ToHfont();
        var old = SelectObject(hdc, hfont);
        try
        {
            uint size = GetFontUnicodeRanges(hdc, IntPtr.Zero);
            if (size == 0) return result;
            var buf = Marshal.AllocHGlobal((int)size);
            try
            {
                GetFontUnicodeRanges(hdc, buf);
                // GLYPHSET: cbThis, flAccel, cGlyphsSupported, cRanges, then WCRANGE { WCHAR wcLow; USHORT cGlyphs; }[]
                int ranges = Marshal.ReadInt32(buf, 12);
                for (int i = 0; i < ranges; i++)
                {
                    int low = (ushort)Marshal.ReadInt16(buf, 16 + i * 4);
                    int count = (ushort)Marshal.ReadInt16(buf, 18 + i * 4);
                    for (int c = low; c < low + count; c++) result.Add(c);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally
        {
            SelectObject(hdc, old);
            DeleteObject(hfont);
            g.ReleaseHdc(hdc);
        }
        return result;
    }
}

/// <summary>Property-grid editor for <see cref="IconElement.Glyph"/>: shows the icon and opens the picker.</summary>
public sealed class IconGlyphEditor : UITypeEditor
{
    public override UITypeEditorEditStyle GetEditStyle(ITypeDescriptorContext? context) => UITypeEditorEditStyle.Modal;

    public override object? EditValue(ITypeDescriptorContext? context, IServiceProvider provider, object? value)
    {
        if (context?.Instance is not IconElement el) return value;
        using var dlg = new IconPickerForm(el.FontFamily, value as string);
        if (dlg.ShowDialog() != DialogResult.OK || dlg.SelectedGlyph.Length == 0) return value;
        el.FontFamily = dlg.SelectedFont;
        return dlg.SelectedGlyph;
    }

    public override bool GetPaintValueSupported(ITypeDescriptorContext? context) => true;

    public override void PaintValue(PaintValueEventArgs e)
    {
        if (e.Context?.Instance is not IconElement el || el.GlyphText.Length == 0) return;
        try
        {
            using var font = new Font(el.FontFamily, e.Bounds.Height, GraphicsUnit.Pixel);
            using var fmt = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoClip };
            e.Graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            e.Graphics.DrawString(el.GlyphText, font, Brushes.Black, e.Bounds, fmt);
        }
        catch (ArgumentException) { /* font missing */ }
    }
}
