// Built in code only, never in the WinForms designer: no designer serialization settings needed.
#pragma warning disable WFO1000
using System.Drawing.Drawing2D;

namespace ThermalLcd.UI;

/// <summary>Base for the custom-drawn controls: double buffered, hover tracking, dark colours.</summary>
internal abstract class PaintedControl : Control
{
    protected bool Hover { get; private set; }

    protected PaintedControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        // Not focusable: focusing a control makes its scrolling parent jump to show it fully, which moves it out from
        // under the mouse between press and release and loses the click. And every click counts (no double-click eating one).
        SetStyle(ControlStyles.Selectable | ControlStyles.StandardDoubleClick, false);
        BackColor = Theme.Panel;
        ForeColor = Theme.Text;
        Font = Theme.Body;
        Cursor = Cursors.Hand;
    }

    protected float Px(float v) => v * DeviceDpi / 96f;

    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
    protected override void OnMouseEnter(EventArgs e) { Hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { Hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected static Graphics Smooth(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        return e.Graphics;
    }

    protected void DrawText(Graphics g, string s, Font f, Color c, RectangleF r, ContentAlignment align = ContentAlignment.MiddleLeft)
    {
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        flags |= align switch
        {
            ContentAlignment.TopLeft => TextFormatFlags.Top | TextFormatFlags.Left,
            ContentAlignment.TopRight => TextFormatFlags.Top | TextFormatFlags.Right,
            ContentAlignment.MiddleCenter => TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter,
            ContentAlignment.MiddleRight => TextFormatFlags.VerticalCenter | TextFormatFlags.Right,
            ContentAlignment.BottomLeft => TextFormatFlags.Bottom | TextFormatFlags.Left,
            _ => TextFormatFlags.VerticalCenter | TextFormatFlags.Left,
        };
        TextRenderer.DrawText(g, s, f, Rectangle.Round(r), c, flags);
    }
}

/// <summary>On/off switch with a label to its right.</summary>
internal sealed class ToggleSwitch : PaintedControl
{
    private bool _checked;
    public event Action? CheckedChanged;

    public bool Checked
    {
        get => _checked;
        set { if (_checked == value) return; _checked = value; Invalidate(); CheckedChanged?.Invoke(); }
    }

    public ToggleSwitch(string text) { Text = text; Height = 28; }

    protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        float h = Px(22), w = Px(40), y = (Height - h) / 2;
        var track = new RectangleF(0, y, w, h);
        Theme.FillRound(g, _checked ? Theme.Accent : (Hover ? Color.FromArgb(70, 76, 92) : Theme.Track), track, h / 2);
        float knob = h - Px(6);
        float kx = _checked ? w - knob - Px(3) : Px(3);
        using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, kx, y + Px(3), knob, knob);
        DrawText(g, base.Text, Font, ForeColor, new RectangleF(w + Px(10), 0, Width - w - Px(10), Height));
    }
}

/// <summary>Slider with a label on the left and the value on the right.</summary>
internal sealed class FlatSlider : PaintedControl
{
    private int _value;
    private bool _drag;
    public int Minimum { get; set; }
    public int Maximum { get; set; } = 100;
    public Func<int, string> Format { get; set; } = v => v.ToString();
    public event Action? ValueChanged;

    public int Value
    {
        get => _value;
        set
        {
            value = Math.Clamp(value, Minimum, Maximum);
            if (_value == value) return;
            _value = value;
            Invalidate();
            ValueChanged?.Invoke();
        }
    }

    /// <summary>Set without raising ValueChanged (when loading settings).</summary>
    public void Load(int v) { _value = Math.Clamp(v, Minimum, Maximum); Invalidate(); }

    public FlatSlider(string label) { Text = label; Height = 54; }

    private RectangleF Track => new(Px(8), Height - Px(18), Width - Px(16), Px(6));

    protected override void OnMouseDown(MouseEventArgs e) { _drag = true; Capture = true; SetFrom(e.X); base.OnMouseDown(e); }
    protected override void OnMouseMove(MouseEventArgs e) { if (_drag) SetFrom(e.X); base.OnMouseMove(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _drag = false; Capture = false; base.OnMouseUp(e); }
    protected override void OnMouseWheel(MouseEventArgs e) => Value += Math.Sign(e.Delta) * Math.Max(1, (Maximum - Minimum) / 50);

    private void SetFrom(int x)
    {
        var t = Track;
        Value = Minimum + (int)Math.Round((Maximum - Minimum) * Math.Clamp((x - t.X) / t.Width, 0, 1));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        DrawText(g, base.Text, Font, Theme.Muted, new RectangleF(0, 0, Width / 2f, Px(24)), ContentAlignment.TopLeft);
        DrawText(g, Format(_value), Theme.Bold, ForeColor, new RectangleF(Width / 2f, 0, Width / 2f, Px(24)), ContentAlignment.TopRight);
        var t = Track;
        float f = Maximum == Minimum ? 0 : (_value - Minimum) / (float)(Maximum - Minimum);
        Theme.FillRound(g, Theme.Track, t, t.Height / 2);
        Theme.FillRound(g, Theme.Accent, new RectangleF(t.X, t.Y, Math.Max(t.Height, t.Width * f), t.Height), t.Height / 2);
        float k = Px(_drag || Hover ? 18 : 16);
        float kx = t.X + t.Width * f, ky = t.Y + t.Height / 2;
        using var b = new SolidBrush(Color.White);
        g.FillEllipse(b, kx - k / 2, ky - k / 2, k, k);
    }
}

/// <summary>A pickable tile that animates its effect.</summary>
internal sealed class EffectTile : PaintedControl
{
    public Lighting.LightEffect Effect { get; }
    public string Caption { get; }
    public bool Selected { get => _selected; set { _selected = value; Invalidate(); } }
    private bool _selected;
    public Func<Color[]>? Preview { get; set; }

    public EffectTile(Lighting.LightEffect effect, string caption)
    {
        Effect = effect;
        Caption = caption;
        Size = new Size(124, 78);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        Theme.FillRound(g, Hover || _selected ? Theme.CardHover : Theme.Card, r, Px(10));
        if (_selected) Theme.DrawRound(g, Theme.Accent, r, Px(10), Px(2));
        DrawText(g, Caption, _selected ? Theme.Bold : Font, _selected ? Color.White : ForeColor,
            new RectangleF(Px(12), Px(8), Width - Px(24), Px(22)), ContentAlignment.TopLeft);
        var colors = Preview?.Invoke();
        if (colors != null)
            Theme.DrawLeds(g, colors, new RectangleF(Px(12), Height - Px(34), Width - Px(24), Px(22)), 10);
    }
}

/// <summary>One zone in the list: name, what it's on, live LEDs and the effect it runs.</summary>
internal sealed class ZoneCard : PaintedControl
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Badge { get; set; } = "";
    public bool Selected { get => _selected; set { _selected = value; Invalidate(); } }
    private bool _selected;
    public Func<IReadOnlyList<Color>>? Leds { get; set; }
    public object? Target { get; set; }

    public ZoneCard() { Height = 92; }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        Theme.FillRound(g, _selected || Hover ? Theme.CardHover : Theme.Card, r, Px(10));
        if (_selected) Theme.DrawRound(g, Theme.Accent, r, Px(10), Px(2));

        float pad = Px(14);
        var badgeSize = TextRenderer.MeasureText(Badge, Theme.Small);
        float bw = badgeSize.Width + Px(14);
        DrawText(g, Title, Theme.Bold, Color.White, new RectangleF(pad, Px(10), Width - pad * 2 - bw - Px(6), Px(22)), ContentAlignment.TopLeft);
        if (Badge.Length > 0)
        {
            var br = new RectangleF(Width - pad - bw, Px(10), bw, Px(20));
            Theme.FillRound(g, Color.FromArgb(40, Theme.Accent), br, Px(10));
            DrawText(g, Badge, Theme.Small, Color.FromArgb(170, 200, 255), br, ContentAlignment.MiddleCenter);
        }
        DrawText(g, Subtitle, Theme.Small, Theme.Muted, new RectangleF(pad, Px(32), Width - pad * 2, Px(18)), ContentAlignment.TopLeft);
        var leds = Leds?.Invoke();
        if (leds != null) Theme.DrawLeds(g, leds, new RectangleF(pad - Px(4), Height - Px(34), Width - pad * 2 + Px(8), Px(22)));
    }
}

/// <summary>Large colour swatch with a caption; click to pick.</summary>
internal sealed class SwatchButton : PaintedControl
{
    public Color Color { get => _color; set { _color = value; Invalidate(); } }
    private Color _color;
    public bool Active { get => _active; set { _active = value; Invalidate(); } }
    private bool _active;

    public SwatchButton(string caption) { Text = caption; Size = new Size(150, 56); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        Theme.FillRound(g, Hover ? Theme.CardHover : Theme.Card, r, Px(10));
        if (_active) Theme.DrawRound(g, Theme.Accent, r, Px(10), Px(2));
        float s = Height - Px(18);
        var sw = new RectangleF(Px(9), Px(9), s, s);
        Theme.FillRound(g, _color, sw, Px(7));
        Theme.DrawRound(g, Color.FromArgb(60, 255, 255, 255), sw, Px(7));
        float tx = sw.Right + Px(10);
        DrawText(g, base.Text, Theme.Small, Theme.Muted, new RectangleF(tx, Px(9), Width - tx, Px(18)), ContentAlignment.TopLeft);
        DrawText(g, ColorPickerControl.ToHex(_color), Theme.Bold, ForeColor, new RectangleF(tx, Height / 2f - Px(1), Width - tx, Px(20)), ContentAlignment.TopLeft);
    }
}

/// <summary>Small round preset colour.</summary>
internal sealed class PresetSwatch : PaintedControl
{
    public Color Color { get; }

    public PresetSwatch(Color c) { Color = c; Size = new Size(28, 28); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        float inset = Hover ? 1 : 3;
        var r = new RectangleF(inset, inset, Width - inset * 2 - 1, Height - inset * 2 - 1);
        using (var b = new SolidBrush(Color)) g.FillEllipse(b, r);
        using var pen = new Pen(Color.FromArgb(Hover ? 200 : 50, 255, 255, 255), Hover ? 2 : 1);
        g.DrawEllipse(pen, r);
    }
}

/// <summary>− value + stepper; hold a button to repeat, Shift for steps of 10.</summary>
internal sealed class Stepper : PaintedControl
{
    private int _value;
    private int _dir;
    private int _repeats;
    private readonly System.Windows.Forms.Timer _repeat = new() { Interval = 400 };
    public int Minimum { get; set; }
    public int Maximum { get; set; } = 300;
    public Func<int, string> Format { get; set; } = v => v.ToString();
    public event Action? ValueChanged;

    public int Value
    {
        get => _value;
        set
        {
            value = Math.Clamp(value, Minimum, Maximum);
            if (_value == value) return;
            _value = value;
            Invalidate();
            ValueChanged?.Invoke();
        }
    }

    public void Load(int v) { _value = Math.Clamp(v, Minimum, Maximum); Invalidate(); }

    public Stepper()
    {
        Size = new Size(170, 40);
        _repeat.Tick += (_, _) =>
        {
            _repeat.Interval = ++_repeats > 8 ? 40 : 90;
            Step();
        };
    }

    private float ButtonWidth => Height;

    private void Step() => Value += _dir * (ModifierKeys.HasFlag(Keys.Shift) || _repeats > 15 ? 10 : 1);

    protected override void OnMouseDown(MouseEventArgs e)
    {
        _dir = e.X < ButtonWidth ? -1 : e.X > Width - ButtonWidth ? 1 : 0;
        if (_dir == 0) return;
        _repeats = 0;
        Step();
        _repeat.Interval = 400;
        _repeat.Start();
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e) { _repeat.Stop(); _dir = 0; base.OnMouseUp(e); }
    protected override void OnMouseWheel(MouseEventArgs e) => Value += Math.Sign(e.Delta);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _repeat.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        Theme.FillRound(g, Theme.Card, r, Px(8));
        float bw = ButtonWidth;
        Theme.FillRound(g, Theme.CardHover, new RectangleF(1, 1, bw - 2, Height - 3), Px(8));
        Theme.FillRound(g, Theme.CardHover, new RectangleF(Width - bw, 1, bw - 2, Height - 3), Px(8));
        DrawText(g, "−", Theme.Heading, ForeColor, new RectangleF(0, 0, bw, Height), ContentAlignment.MiddleCenter);
        DrawText(g, "+", Theme.Heading, ForeColor, new RectangleF(Width - bw, 0, bw, Height), ContentAlignment.MiddleCenter);
        DrawText(g, Format(_value), Theme.Bold, ForeColor, new RectangleF(bw, 0, Width - bw * 2, Height), ContentAlignment.MiddleCenter);
    }
}

/// <summary>A flat text button ("Settings", "Reconnect").</summary>
internal sealed class FlatButton : PaintedControl
{
    public FlatButton(string text) { Text = text; Size = new Size(TextRenderer.MeasureText(text, Theme.Body).Width + 28, 32); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        Theme.FillRound(g, Hover ? Theme.CardHover : Theme.Card, new RectangleF(1, 1, Width - 3, Height - 3), Px(8));
        DrawText(g, base.Text, Font, ForeColor, new RectangleF(0, 0, Width, Height), ContentAlignment.MiddleCenter);
    }
}

/// <summary>Segmented tabs ("Effects | Scenes | Automation").</summary>
internal sealed class TabBar : PaintedControl
{
    private int _selected;
    public string[] Tabs { get; }
    public event Action? SelectedChanged;

    public int Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; Invalidate(); SelectedChanged?.Invoke(); }
    }

    public TabBar(params string[] tabs) { Tabs = tabs; Size = new Size(330, 36); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Selected = Math.Clamp(e.X * Tabs.Length / Math.Max(1, Width), 0, Tabs.Length - 1);
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        g.Clear(Parent?.BackColor ?? Theme.Bg);
        Theme.FillRound(g, Theme.Card, new RectangleF(0, 0, Width - 1, Height - 1), Px(10));
        float w = (Width - Px(8)) / (float)Tabs.Length;
        for (int i = 0; i < Tabs.Length; i++)
        {
            var r = new RectangleF(Px(4) + i * w, Px(4), w, Height - Px(8) - 1);
            if (i == _selected) Theme.FillRound(g, Theme.Accent, r, Px(7));
            DrawText(g, Tabs[i], i == _selected ? Theme.Bold : Font, i == _selected ? Color.White : Theme.Muted, r, ContentAlignment.MiddleCenter);
        }
    }
}

/// <summary>A saved scene: name, its hotkey and a strip of what it looks like (buttons sit on top of it).</summary>
internal sealed class SceneCard : PaintedControl
{
    public string Title { get; set; } = "";
    public string Hint { get; set; } = "";
    public Func<IReadOnlyList<Color>>? Leds { get; set; }

    public SceneCard() { Height = 96; Cursor = Cursors.Default; }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        Theme.FillRound(g, Theme.Card, r, Px(10));
        DrawText(g, Title, Theme.Heading, Color.White, new RectangleF(Px(16), Px(10), Width / 2f, Px(24)), ContentAlignment.TopLeft);
        DrawText(g, Hint, Theme.Small, Theme.Muted, new RectangleF(Px(16), Px(34), Width / 2f, Px(18)), ContentAlignment.TopLeft);
        var leds = Leds?.Invoke();
        if (leds != null) Theme.DrawLeds(g, leds, new RectangleF(Px(10), Height - Px(34), Width * 0.55f, Px(22)), 30);
    }
}
