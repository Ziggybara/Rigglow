using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace ThermalLcd.UI;

/// <summary>
/// The app-wide dark look: palette, fonts and shapes for the custom-drawn controls, Windows' dark mode and colours
/// for the standard controls, and a toolbar/menu renderer.
/// </summary>
internal static class Theme
{
    public static readonly Color Bg = Hex(0x111318), Panel = Hex(0x171A21), Card = Hex(0x1F232C), CardHover = Hex(0x272C37),
        Border = Hex(0x2E3340), Accent = Hex(0x4C8DFF), Text = Hex(0xE9EBF1), Muted = Hex(0x8B91A3),
        Track = Hex(0x343A48);

    public static readonly Font Title = new("Segoe UI Semibold", 16f);
    public static readonly Font Heading = new("Segoe UI Semibold", 10.5f);
    public static readonly Font Body = new("Segoe UI", 9.5f);
    public static readonly Font Bold = new("Segoe UI Semibold", 9.5f);
    public static readonly Font Small = new("Segoe UI", 8.5f);

    private static Color Hex(int v) => Color.FromArgb(v >> 16 & 255, v >> 8 & 255, v & 255);

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, Color c, RectangleF r, float radius)
    {
        using var path = Round(r, radius);
        using var b = new SolidBrush(c);
        g.FillPath(b, path);
    }

    public static void DrawRound(Graphics g, Color c, RectangleF r, float radius, float width = 1)
    {
        using var path = Round(r, radius);
        using var pen = new Pen(c, width);
        g.DrawPath(pen, path);
    }

    /// <summary>A row of glowing LED dots across a rectangle.</summary>
    public static void DrawLeds(Graphics g, IReadOnlyList<Color> colors, RectangleF r, int maxDots = 24)
    {
        if (colors.Count == 0) return;
        int n = Math.Min(colors.Count, maxDots);
        float step = r.Width / n, d = Math.Clamp(Math.Min(step * 0.62f, r.Height), 3, 14), y = r.Y + r.Height / 2;
        for (int i = 0; i < n; i++)
        {
            var c = colors[(int)((long)i * colors.Count / n)];
            float x = r.X + step * (i + 0.5f);
            int lum = Math.Max(c.R, Math.Max(c.G, c.B));
            if (lum > 30)
            {
                using var glow = new SolidBrush(Color.FromArgb(Math.Min(90, lum / 3), c));
                g.FillEllipse(glow, x - d, y - d, d * 2, d * 2);
            }
            using var b = new SolidBrush(lum < 18 ? Color.FromArgb(45, 48, 58) : c);
            g.FillEllipse(b, x - d / 2, y - d / 2, d, d);
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string appName, string? idList);

    /// <summary>Once, before any window is created.</summary>
    public static void Init()
    {
#pragma warning disable WFO5001 // WinForms dark mode is marked experimental; it only changes colours
        Application.SetColorMode(SystemColorMode.Dark);
#pragma warning restore WFO5001
        ToolStripManager.Renderer = new DarkRenderer();
    }

    public static void DarkTitleBar(Form f)
    {
        void Set()
        {
            int on = 1;
            DwmSetWindowAttribute(f.Handle, 20, ref on, sizeof(int));
        }
        if (f.IsHandleCreated) Set();
        else f.HandleCreated += (_, _) => Set();
    }

    /// <summary>Dark scrollbars on a control and everything inside it.</summary>
    public static void DarkScrollbars(Control c)
    {
        void Set(Control x)
        {
            if (x.IsHandleCreated) SetWindowTheme(x.Handle, "DarkMode_Explorer", null);
            else x.HandleCreated += (_, _) => SetWindowTheme(x.Handle, "DarkMode_Explorer", null);
            foreach (Control child in x.Controls) Set(child);
        }
        Set(c);
    }

    /// <summary>Colour a form (or any control) and its children the app's way.</summary>
    public static void Apply(Control root)
    {
        if (root is Form f)
        {
            f.BackColor = Theme.Bg;
            f.ForeColor = Theme.Text;
            DarkTitleBar(f);
        }
        Style(root);
        root.ControlAdded += (_, e) => { if (e.Control != null) Style(e.Control); };
    }

    private static void Style(Control c)
    {
        switch (c)
        {
            case PaintedControl:
                return; // draws itself
            case PropertyGrid g:
                StyleGrid(g);
                break;
            case ListBox or ListView or TreeView:
                c.BackColor = Theme.Panel;
                c.ForeColor = Theme.Text;
                DarkScrollbars(c);
                break;
            case TextBoxBase or NumericUpDown:
                c.BackColor = Theme.Card;
                c.ForeColor = Theme.Text;
                break;
            case ComboBox cb:
                cb.FlatStyle = FlatStyle.Flat;
                cb.BackColor = Theme.Card;
                cb.ForeColor = Theme.Text;
                break;
            case Button b:
                b.FlatStyle = FlatStyle.Flat;
                b.BackColor = Theme.Card;
                b.ForeColor = Theme.Text;
                b.FlatAppearance.BorderColor = Theme.Border;
                b.FlatAppearance.MouseOverBackColor = Theme.CardHover;
                b.FlatAppearance.MouseDownBackColor = Theme.Border;
                break;
            case ToolStrip ts:
                ts.RenderMode = ToolStripRenderMode.ManagerRenderMode;
                ts.BackColor = ts is StatusStrip ? Theme.Bg : Theme.Panel;
                ts.ForeColor = Theme.Text;
                foreach (var cb in ts.Items.OfType<ToolStripComboBox>()) StyleToolCombo(cb);
                break;
            case SplitContainer sc:
                sc.BackColor = Theme.Bg;
                break;
            case Label or CheckBox or RadioButton:
                c.ForeColor = Theme.Text;
                break;
        }
        foreach (Control child in c.Controls) Style(child);
    }

    public static void StyleToolCombo(ToolStripComboBox cb)
    {
        cb.FlatStyle = FlatStyle.Flat;
        cb.BackColor = Theme.Card;
        cb.ForeColor = Theme.Text;
    }

    public static void StyleGrid(PropertyGrid g)
    {
        g.BackColor = Theme.Panel;
        g.ViewBackColor = Theme.Panel;
        g.ViewForeColor = Theme.Text;
        g.ViewBorderColor = Theme.Panel;
        g.LineColor = Theme.Card;
        g.CategoryForeColor = Theme.Text;
        g.CategorySplitterColor = Theme.Card;
        g.HelpBackColor = Theme.Bg;
        g.HelpForeColor = Theme.Muted;
        g.HelpBorderColor = Theme.Bg;
        g.CommandsBackColor = Theme.Panel;
        g.CommandsForeColor = Theme.Text;
        g.SelectedItemWithFocusBackColor = Color.FromArgb(52, 86, 150);
        g.SelectedItemWithFocusForeColor = Color.White;
        g.DisabledItemForeColor = Theme.Muted;
        DarkScrollbars(g);
    }
}

/// <summary>Toolbar, menus and status bar in the dark palette, with rounded hover highlights.</summary>
internal sealed class DarkRenderer : ToolStripProfessionalRenderer
{
    public DarkRenderer() : base(new DarkColors()) => RoundedEdges = false;

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        var bg = e.ToolStrip switch
        {
            ToolStripDropDown => Theme.Card,
            StatusStrip => Theme.Bg,
            _ => Theme.Panel,
        };
        using var b = new SolidBrush(bg);
        e.Graphics.FillRectangle(b, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        if (e.ToolStrip is not ToolStripDropDown) return;
        using var pen = new Pen(Theme.Border);
        var r = e.AffectedBounds;
        e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var b = new SolidBrush(Theme.Card);
        e.Graphics.FillRectangle(b, e.AffectedBounds);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled ? Color.FromArgb(110, 116, 132)
            : e.Item is ToolStripStatusLabel ? Theme.Muted
            : e.Item.Selected || e.Item.Pressed ? Color.White : Theme.Text;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = e.Item?.Enabled == false ? Color.FromArgb(110, 116, 132) : Theme.Muted;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new Pen(Theme.Border);
        var r = e.Item.ContentRectangle;
        if (e.Vertical)
        {
            int x = r.X + r.Width / 2;
            e.Graphics.DrawLine(pen, x, r.Y + 4, x, r.Bottom - 4);
        }
        else
        {
            int y = r.Y + r.Height / 2;
            e.Graphics.DrawLine(pen, r.X + 26, y, r.Right - 4, y);
        }
    }

    private static void Highlight(Graphics g, ToolStripItem item, bool menu)
    {
        bool check = item is ToolStripButton { Checked: true };
        if (!item.Enabled || !(item.Selected || item.Pressed || check)) return;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new RectangleF(menu ? 4 : 1, 1, item.Width - (menu ? 8 : 2) - 1, item.Height - 2 - 1);
        var color = item.Pressed ? Theme.Border
            : check && !item.Selected ? Color.FromArgb(50, Theme.Accent)
            : check ? Color.FromArgb(80, Theme.Accent)
            : Theme.CardHover;
        Theme.FillRound(g, color, r, 6);
    }

    protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e) => Highlight(e.Graphics, e.Item, false);
    protected override void OnRenderDropDownButtonBackground(ToolStripItemRenderEventArgs e) => Highlight(e.Graphics, e.Item, false);
    protected override void OnRenderSplitButtonBackground(ToolStripItemRenderEventArgs e) => Highlight(e.Graphics, e.Item, false);

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) =>
        Highlight(e.Graphics, e.Item, e.ToolStrip is ToolStripDropDown);

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = e.ImageRectangle;
        r.Inflate(2, 2);
        Theme.FillRound(g, Color.FromArgb(70, Theme.Accent), r, 4);
        using var pen = new Pen(Color.White, 1.8f);
        g.DrawLines(pen, [
            new PointF(r.X + r.Width * 0.25f, r.Y + r.Height * 0.52f),
            new PointF(r.X + r.Width * 0.43f, r.Y + r.Height * 0.70f),
            new PointF(r.X + r.Width * 0.76f, r.Y + r.Height * 0.32f),
        ]);
    }
}

/// <summary>Colours the base renderer still uses itself (the grip and the overflow button); DarkRenderer paints the rest.</summary>
internal sealed class DarkColors : ProfessionalColorTable
{
    public DarkColors() => UseSystemColors = false;

    public override Color ToolStripGradientBegin => Theme.Panel;
    public override Color ToolStripGradientMiddle => Theme.Panel;
    public override Color ToolStripGradientEnd => Theme.Panel;
    public override Color OverflowButtonGradientBegin => Theme.Panel;
    public override Color OverflowButtonGradientMiddle => Theme.Panel;
    public override Color OverflowButtonGradientEnd => Theme.Panel;
    public override Color ButtonSelectedHighlight => Theme.CardHover;
    public override Color ButtonSelectedGradientBegin => Theme.CardHover;
    public override Color ButtonSelectedGradientMiddle => Theme.CardHover;
    public override Color ButtonSelectedGradientEnd => Theme.CardHover;
    public override Color ButtonSelectedBorder => Color.Transparent;
    public override Color ButtonPressedGradientBegin => Theme.Border;
    public override Color ButtonPressedGradientMiddle => Theme.Border;
    public override Color ButtonPressedGradientEnd => Theme.Border;
    public override Color GripDark => Theme.Border;
    public override Color GripLight => Theme.Panel;
}