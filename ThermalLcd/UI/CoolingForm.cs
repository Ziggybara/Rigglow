// Built in code only, never in the WinForms designer: no designer serialization settings needed.
#pragma warning disable WFO1000
using ThermalLcd.Device;

namespace ThermalLcd.UI;

/// <summary>Pump and fan curves for the Kraken, with its live readings.</summary>
internal sealed class CoolingForm : Form
{
    private readonly KrakenService _kraken = KrakenService.Instance;
    private readonly Label _title = new() { Text = "Cooling", Font = Theme.Title, ForeColor = Theme.Text, AutoSize = true };
    private readonly Label _status = new() { Font = Theme.Small, ForeColor = Theme.Muted, AutoSize = true };
    private readonly CurveEditor _pump, _fan;
    private readonly ToggleSwitch _enabled = new("Control pump and fans");
    private readonly List<FlatButton> _presets = [];
    private readonly System.Windows.Forms.Timer _save = new() { Interval = 400 };

    public CoolingForm()
    {
        Text = "Cooling";
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Body;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(S(760), S(560));
        MinimumSize = SizeFromClientSize(new Size(S(600), S(480)));

        var cfg = _kraken.Config;
        _pump = new CurveEditor("Pump", 20, Theme.Accent) { Source = cfg.PumpSource };
        _fan = new CurveEditor("Fans", 0, Color.FromArgb(90, 200, 120)) { Source = cfg.FanSource };
        ShowCurves();
        _enabled.Checked = _kraken.Config.Enabled;
        _enabled.BackColor = Theme.Bg;
        foreach (var name in CoolingConfig.Presets.Keys)
        {
            var b = new FlatButton(name);
            b.Click += (_, _) =>
            {
                cfg.Pump = CoolingConfig.Presets[name].Pump();
                cfg.Fan = CoolingConfig.Presets[name].Fan();
                cfg.PumpChip = CoolingConfig.ChipPresets[name].Pump();
                cfg.FanChip = CoolingConfig.ChipPresets[name].Fan();
                ShowCurves();
                Changed();
            };
            _presets.Add(b);
        }
        _pump.Changed += Changed;
        _fan.Changed += Changed;
        _pump.SourceChanged += () => { cfg.PumpSource = _pump.Source; ShowCurves(); Changed(); OnUpdated(); };
        _fan.SourceChanged += () => { cfg.FanSource = _fan.Source; ShowCurves(); Changed(); OnUpdated(); };
        _enabled.CheckedChanged += () => { _kraken.Config.Enabled = _enabled.Checked; Changed(); };
        _save.Tick += (_, _) => { _save.Stop(); _kraken.ApplyCurves(); };

        Controls.AddRange([_title, _status, _pump, _fan, _enabled, .. _presets]);
        Theme.DarkTitleBar(this);
        Resize += (_, _) => LayoutAll();
        Shown += (_, _) => LayoutAll();
        _kraken.Updated += OnUpdated;
        OnUpdated();
    }

    private int S(int v) => (int)Math.Round(v * DeviceDpi / 96.0);

    /// <summary>Each editor shows the curve for what it follows (liquid and CPU/GPU curves are kept separately).</summary>
    private void ShowCurves()
    {
        var cfg = _kraken.Config;
        _pump.Points = cfg.PumpSource == CurveSource.Liquid ? cfg.Pump : cfg.PumpChip;
        _fan.Points = cfg.FanSource == CurveSource.Liquid ? cfg.Fan : cfg.FanChip;
    }

    private void Changed()
    {
        _save.Stop();
        _save.Start();
    }

    private void OnUpdated()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(OnUpdated); } catch (InvalidOperationException) { } return; }
        var k = _kraken.Latest;
        _status.Text = k == null ? _kraken.State
            : $"{_kraken.ModelName} · liquid {k.Liquid:0.0} °C · pump {k.PumpRpm} RPM ({k.PumpDuty}%) · fans {k.FanRpm} RPM ({k.FanDuty}%)";
        _pump.Current = k == null || _kraken.SourceTemp(_pump.Source) is not { } pt ? null : (pt, k.PumpDuty);
        _fan.Current = k == null || _kraken.SourceTemp(_fan.Source) is not { } ft ? null : (ft, k.FanDuty);
    }

    private void LayoutAll()
    {
        int pad = S(18), w = ClientSize.Width - pad * 2;
        _title.Location = new Point(pad, S(12));
        _status.Location = new Point(pad + 2, _title.Bottom + S(2));
        int y = _status.Bottom + S(14);
        _enabled.Bounds = new Rectangle(pad, y, S(240), S(28));
        int x = ClientSize.Width - pad;
        for (int i = _presets.Count - 1; i >= 0; i--)
        {
            x -= _presets[i].Width;
            _presets[i].Location = new Point(x, y - S(2));
            x -= S(8);
        }
        y += S(40);
        int h = (ClientSize.Height - y - pad - S(12)) / 2;
        _pump.Bounds = new Rectangle(pad, y, w, h);
        _fan.Bounds = new Rectangle(pad, _pump.Bottom + S(12), w, h);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _kraken.Updated -= OnUpdated;
        if (_save.Enabled) { _save.Stop(); _kraken.ApplyCurves(); }
        _save.Dispose();
        base.OnFormClosed(e);
    }
}

/// <summary>
/// A speed curve: duty (%) by temperature, with a handle per point to drag up and down, and a switch for what the
/// curve follows (liquid, CPU, GPU or the hotter of the two).
/// </summary>
internal sealed class CurveEditor : PaintedControl
{
    private readonly TabBar _source = new("Liquid", "CPU", "GPU", "Hottest");
    private bool _loadingSource;
    private bool Liquid => Source == CurveSource.Liquid;
    private int TMin => Liquid ? 20 : 30;
    private int TMax => Liquid ? 60 : 100;
    private readonly string _caption;
    private readonly int _minDuty;
    private readonly Color _color;
    private List<CurvePoint> _points = [];
    private int _drag = -1;

    public event Action? Changed;
    public event Action? SourceChanged;

    /// <summary>What the curve follows. Setting it doesn't raise <see cref="SourceChanged"/>.</summary>
    public CurveSource Source
    {
        get => (CurveSource)_source.Selected;
        set { _loadingSource = true; _source.Selected = (int)value; _loadingSource = false; Invalidate(); }
    }

    /// <summary>The live reading to mark on the chart: the followed temperature and the duty the Kraken runs now.</summary>
    public (float Temp, int Duty)? Current { get => _current; set { _current = value; Invalidate(); } }
    private (float Temp, int Duty)? _current;

    public List<CurvePoint> Points { get => _points; set { _points = value; Invalidate(); } }

    public CurveEditor(string caption, int minDuty, Color color)
    {
        _caption = caption;
        _minDuty = minDuty;
        _color = color;
        BackColor = Theme.Panel;
        Cursor = Cursors.Default;
        Controls.Add(_source);
        _source.SelectedChanged += () => { Invalidate(); if (!_loadingSource) SourceChanged?.Invoke(); };
    }

    protected override void OnResize(EventArgs e)
    {
        int w = (int)Px(300);
        _source.SetBounds(Width - w - (int)Px(14), (int)Px(8), w, (int)Px(30));
        base.OnResize(e);
    }

    private RectangleF Plot => new(Px(52), Px(48), Width - Px(72), Height - Px(78));
    private PointF ToScreen(float t, float d)
    {
        var p = Plot;
        return new PointF(p.X + (t - TMin) / (TMax - TMin) * p.Width, p.Bottom - d / 100f * p.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = Smooth(e);
        g.Clear(Parent?.BackColor ?? Theme.Bg);
        Theme.FillRound(g, Theme.Panel, new RectangleF(0, 0, Width - 1, Height - 1), Px(12));
        DrawText(g, _caption, Theme.Heading, Theme.Text, new RectangleF(Px(16), Px(8), Width, Px(22)), ContentAlignment.TopLeft);
        string note = Source switch
        {
            CurveSource.Liquid => (_minDuty > 0 ? $"never below {_minDuty}% · " : "") + "100% from 59 °C",
            CurveSource.Cpu => "by CPU temp",
            CurveSource.Gpu => "by GPU temp",
            _ => "by the hotter of CPU / GPU",
        };
        if (!Liquid) note += _current == null ? " · no reading: liquid curve runs" : " · liquid curve is the minimum";
        DrawText(g, note, Theme.Small, Theme.Muted, new RectangleF(Px(80), Px(15), _source.Left - Px(92), Px(18)), ContentAlignment.TopLeft);

        var plot = Plot;
        using var grid = new Pen(Theme.Border);
        for (int d = 0; d <= 100; d += 25)
        {
            var a = ToScreen(TMin, d);
            g.DrawLine(grid, plot.X, a.Y, plot.Right, a.Y);
            DrawText(g, $"{d}%", Theme.Small, Theme.Muted, new RectangleF(0, a.Y - Px(9), Px(46), Px(18)), ContentAlignment.MiddleRight);
        }
        for (int t = TMin; t <= TMax; t += Liquid ? 5 : 10)
        {
            var a = ToScreen(t, 0);
            g.DrawLine(grid, a.X, plot.Y, a.X, plot.Bottom);
            DrawText(g, $"{t}°", Theme.Small, Theme.Muted, new RectangleF(a.X - Px(20), plot.Bottom + Px(4), Px(40), Px(18)), ContentAlignment.TopCenter);
        }

        // What will actually run (for the liquid: the 1 °C table stored in the Kraken), then the handles.
        var line = Liquid
            ? CoolingConfig.Table(_points, _minDuty).Select((d, i) => ToScreen(20 + i, d)).Append(ToScreen(TMax, 100)).ToArray()
            : Enumerable.Range(TMin, TMax - TMin + 1).Select(t => ToScreen(t, (float)Math.Clamp(CoolingConfig.Duty(_points, t), _minDuty, 100))).ToArray();
        using (var fill = new System.Drawing.Drawing2D.GraphicsPath())
        {
            fill.AddLines([new PointF(line[0].X, plot.Bottom), .. line, new PointF(line[^1].X, plot.Bottom)]);
            using var b = new SolidBrush(Color.FromArgb(40, _color));
            g.FillPath(b, fill);
        }
        using (var pen = new Pen(_color, Px(2.5f))) g.DrawLines(pen, line);
        for (int i = 0; i < _points.Count; i++)
        {
            var p = ToScreen(_points[i].Temp, _points[i].Duty);
            float r = Px(i == _drag ? 7 : 6);
            using var b = new SolidBrush(i == _drag ? Color.White : _color);
            g.FillEllipse(b, p.X - r, p.Y - r, r * 2, r * 2);
            if (i == _drag)
                DrawText(g, $"{_points[i].Temp}°C → {_points[i].Duty}%", Theme.Bold, Theme.Text,
                    new RectangleF(p.X - Px(60), p.Y - Px(30), Px(120), Px(20)), ContentAlignment.MiddleCenter);
        }

        if (_current is { } now)
        {
            var p = ToScreen(Math.Clamp(now.Temp, TMin, TMax), now.Duty);
            using var pen = new Pen(Color.FromArgb(160, Theme.Text)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            g.DrawLine(pen, p.X, plot.Y, p.X, plot.Bottom);
            using var b = new SolidBrush(Theme.Text);
            g.FillEllipse(b, p.X - Px(4), p.Y - Px(4), Px(8), Px(8));
            DrawText(g, $"now {now.Temp:0.0}° · {now.Duty}%", Theme.Small, Theme.Text,
                new RectangleF(p.X + Px(6), plot.Y, Px(140), Px(18)), ContentAlignment.TopLeft);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        _drag = -1;
        float best = Px(14);
        for (int i = 0; i < _points.Count; i++)
        {
            var p = ToScreen(_points[i].Temp, _points[i].Duty);
            float d = MathF.Abs(p.X - e.X) + MathF.Abs(p.Y - e.Y);
            if (d < best) { best = d; _drag = i; }
        }
        if (_drag >= 0) { Capture = true; DragTo(e.Y); }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag >= 0 && e.Button == MouseButtons.Left) DragTo(e.Y);
        else
        {
            bool near = _points.Any(pt => { var p = ToScreen(pt.Temp, pt.Duty); return MathF.Abs(p.X - e.X) + MathF.Abs(p.Y - e.Y) < Px(14); });
            Cursor = near ? Cursors.SizeNS : Cursors.Default;
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _drag = -1;
        Capture = false;
        Invalidate();
        base.OnMouseUp(e);
    }

    private void DragTo(int y)
    {
        var plot = Plot;
        int duty = (int)Math.Round(Math.Clamp((plot.Bottom - y) / plot.Height * 100, _minDuty, 100) / 5) * 5;
        duty = Math.Max(duty, _minDuty);
        if (_points[_drag].Duty == duty) return;
        _points[_drag].Duty = duty;
        Invalidate();
        Changed?.Invoke();
    }
}
