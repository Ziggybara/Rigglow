using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.CompilerServices;
using ThermalLcd.Layout;
using ThermalLcd.Sensors;

namespace ThermalLcd.Rendering;

public sealed partial class FrameRenderer
{
    // ---------- audio visualizer ----------

    /// <summary>Per-item motion state: bars rise at once and fall back smoothly; peak caps drift down.</summary>
    private sealed class VisualizerState
    {
        public float[] Levels = [];
        public float[] Peaks = [];
        public float[] PeakHold = [];
        public long LastTicks = Environment.TickCount64 - 1000; // first frame jumps straight to the current level
    }

    private readonly ConditionalWeakTable<VisualizerElement, VisualizerState> _visualizers = [];

    private RectangleF? DrawVisualizer(Graphics g, VisualizerElement el)
    {
        var box = new RectangleF(el.X, el.Y, Math.Max(16, el.Width), Math.Max(16, el.Height));
        if (el.Background.A > 0)
        {
            using var bg = new SolidBrush(el.Background);
            using var path = RoundedRect(box, 8);
            g.FillPath(bg, path);
        }
        var inner = el.Background.A > 0 ? RectangleF.Inflate(box, -6, -6) : box;

        Action<Palette> draw;
        if (el.Style == VisualizerStyle.Wave)
        {
            var samples = AudioService.Waveform(Math.Clamp((int)(inner.Width / 2), 16, 1024));
            draw = p => DrawWave(g, el, inner, samples, p);
        }
        else
        {
            var st = UpdateLevels(el);
            draw = el.Style == VisualizerStyle.Curve
                ? p => DrawCurve(g, inner, st.Levels, p)
                : p => DrawBars(g, el, inner, st, st.Levels.Length, p);
        }

        var lit = new Palette(el.Color, el.Color2, el.PeakColor);
        if (el.ShowProgress && MediaService.Progress is float progress)
        {
            // Song position as a seek bar: full colour up to the playhead, Unplayed colour after it.
            float split = inner.Left + inner.Width * progress / 100f;
            var state = g.Save();
            g.SetClip(RectangleF.FromLTRB(box.Left, box.Top, split, box.Bottom));
            draw(lit);
            g.Restore(state);
            state = g.Save();
            g.SetClip(RectangleF.FromLTRB(split, box.Top, box.Right, box.Bottom));
            draw(new Palette(el.UnplayedColor, el.UnplayedColor, el.UnplayedColor));
            g.Restore(state);
            if (el.Playhead) DrawPlayhead(g, el, inner, split);
        }
        else draw(lit);

        DrawAudioError(g, box);
        return box;
    }

    /// <summary>Colours for one pass of the visualizer (played and unplayed parts are drawn separately).</summary>
    private readonly record struct Palette(Color Bottom, Color Top, Color Peak);

    private static void DrawPlayhead(Graphics g, VisualizerElement el, RectangleF r, float x)
    {
        float w = Math.Clamp(r.Height / 30, 2, 4);
        using var glow = new SolidBrush(Color.FromArgb(60, el.PeakColor));
        using var glowPath = RoundedRect(new RectangleF(x - w * 1.5f, r.Top - 2, w * 3, r.Height + 4), w * 1.5f);
        g.FillPath(glow, glowPath);
        using var line = new SolidBrush(el.PeakColor);
        using var linePath = RoundedRect(new RectangleF(x - w / 2, r.Top - 2, w, r.Height + 4), w / 2);
        g.FillPath(line, linePath);
    }

    /// <summary>Move the bars toward the current spectrum: up at once, back down smoothly; peaks hold then drift down.</summary>
    private VisualizerState UpdateLevels(VisualizerElement el)
    {
        int n = Math.Clamp(el.Bars, 4, 128);
        var target = AudioService.Spectrum(n, Math.Max(20, el.MinHz), Math.Max(el.MinHz + 100, el.MaxHz), el.Sensitivity);
        var st = _visualizers.GetValue(el, _ => new VisualizerState());
        if (st.Levels.Length != n) { st.Levels = new float[n]; st.Peaks = new float[n]; st.PeakHold = new float[n]; }

        long now = Environment.TickCount64;
        float dt = Math.Clamp((now - st.LastTicks) / 1000f, 0.001f, 0.25f);
        st.LastTicks = now;
        // Smoothing 0 → falls back within ~0.1 s; 100 → takes ~1 s.
        float fall = MathF.Exp(-dt * (30 - 27 * Math.Clamp(el.Smoothing, 0, 100) / 100f));
        for (int i = 0; i < n; i++)
        {
            float t = target[i];
            st.Levels[i] = t >= st.Levels[i] ? st.Levels[i] + (t - st.Levels[i]) * Math.Min(1, dt * 35) : t + (st.Levels[i] - t) * fall;
            if (st.Levels[i] >= st.Peaks[i]) { st.Peaks[i] = st.Levels[i]; st.PeakHold[i] = 0.35f; }
            else if ((st.PeakHold[i] -= dt) < 0) st.Peaks[i] = Math.Max(st.Levels[i], st.Peaks[i] - dt * 0.7f);
        }
        return st;
    }

    private static void DrawBars(Graphics g, VisualizerElement el, RectangleF r, VisualizerState st, int n, Palette c)
    {
        bool mirror = el.Style == VisualizerStyle.Mirror;
        float gap = Math.Clamp(el.Gap, 0, 40);
        float bw = (r.Width - gap * (n - 1)) / n;
        if (bw < 1) { gap = 0; bw = r.Width / n; }
        float mid = r.Top + r.Height / 2;
        float full = mirror ? r.Height / 2 : r.Height;
        float minH = Math.Min(3, full);

        using var brush = mirror
            ? new LinearGradientBrush(RectangleF.Inflate(r, 0, 1), c.Top, c.Top, LinearGradientMode.Vertical)
            {
                InterpolationColors = new ColorBlend { Colors = [c.Top, c.Bottom, c.Top], Positions = [0f, 0.5f, 1f] },
            }
            : new LinearGradientBrush(RectangleF.Inflate(r, 0, 1), c.Top, c.Bottom, LinearGradientMode.Vertical);
        using var peakBrush = new SolidBrush(c.Peak);

        for (int i = 0; i < n; i++)
        {
            float x = r.Left + i * (bw + gap);
            float h = Math.Max(minH, st.Levels[i] * full);
            var bar = mirror ? new RectangleF(x, mid - h, bw, h * 2) : new RectangleF(x, r.Bottom - h, bw, h);
            if (el.Rounded && bw >= 3)
            {
                using var path = RoundedRect(bar, Math.Min(bw / 2, bar.Height / 2));
                g.FillPath(brush, path);
            }
            else g.FillRectangle(brush, bar);

            if (el.Peaks && st.Peaks[i] > 0.02f)
            {
                float capH = Math.Clamp(bw / 3, 2, 5);
                float ph = st.Peaks[i] * full;
                if (mirror)
                {
                    g.FillRectangle(peakBrush, x, mid - ph - capH - 1, bw, capH);
                    g.FillRectangle(peakBrush, x, mid + ph + 1, bw, capH);
                }
                else g.FillRectangle(peakBrush, x, Math.Max(r.Top, r.Bottom - ph - capH - 2), bw, capH);
            }
        }
    }

    private static void DrawCurve(Graphics g, RectangleF r, float[] levels, Palette c)
    {
        var pts = new PointF[levels.Length];
        for (int i = 0; i < levels.Length; i++)
            pts[i] = new PointF(r.Left + r.Width * i / (levels.Length - 1), r.Bottom - Math.Max(0.01f, levels[i]) * r.Height);
        using var path = new GraphicsPath();
        path.AddCurve(pts, 0.5f);
        path.AddLine(pts[^1], new PointF(r.Right, r.Bottom));
        path.AddLine(new PointF(r.Right, r.Bottom), new PointF(r.Left, r.Bottom));
        path.CloseFigure();
        using var fill = new LinearGradientBrush(RectangleF.Inflate(r, 0, 1), Color.FromArgb(200 * c.Top.A / 255, c.Top), Color.FromArgb(40 * c.Bottom.A / 255, c.Bottom), LinearGradientMode.Vertical);
        g.FillPath(fill, path);
        using var pen = new Pen(c.Top, 2.5f) { LineJoin = LineJoin.Round };
        g.DrawCurve(pen, pts, 0.5f);
    }

    private static void DrawWave(Graphics g, VisualizerElement el, RectangleF r, float[] samples, Palette c)
    {
        int points = samples.Length;
        float gain = MathF.Pow(10, el.Sensitivity / 20f);
        float mid = r.Top + r.Height / 2;
        var pts = new PointF[points];
        for (int i = 0; i < points; i++)
            pts[i] = new PointF(r.Left + r.Width * i / (points - 1), mid - Math.Clamp(samples[i] * gain, -1, 1) * r.Height / 2);
        using var brush = new LinearGradientBrush(RectangleF.Inflate(r, 1, 0), c.Bottom, c.Top, LinearGradientMode.Horizontal);
        using var pen = new Pen(brush, 2.5f) { LineJoin = LineJoin.Round };
        g.DrawLines(pen, pts);
    }

    private void DrawAudioError(Graphics g, RectangleF box)
    {
        if (AudioService.Error is not { } err) return;
        var font = GetFont("Segoe UI", Math.Clamp(box.Height / 8, 10, 18), false);
        using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("🔇 " + err, font, Brushes.Gray, box, fmt);
    }

    // ---------- weather forecast ----------

    private RectangleF? DrawForecast(Graphics g, ForecastElement el)
    {
        var box = new RectangleF(el.X, el.Y, Math.Max(40, el.Width), Math.Max(30, el.Height));
        if (el.Background.A > 0)
        {
            using var bg = new SolidBrush(el.Background);
            using var path = RoundedRect(box, 10);
            g.FillPath(bg, path);
        }

        var w = WeatherService.Current;
        if (el.IconOnly)
        {
            if (w != null) WeatherIcons.Draw(g, w.Code, w.IsDay, RectangleF.Inflate(box, -4, -4));
            else
            {
                using var pen = new Pen(Color.FromArgb(90, el.MutedColor)) { DashStyle = DashStyle.Dash };
                g.DrawRectangle(pen, box.X, box.Y, box.Width - 1, box.Height - 1);
            }
            return box;
        }
        var days = w?.Days.Skip(el.IncludeToday ? 0 : 1).Take(Math.Clamp(el.Days, 1, 7)).ToList() ?? [];
        if (days.Count == 0)
        {
            var font = GetFont("Segoe UI", Math.Clamp(box.Height / 8, 10, 20), false);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var muted = new SolidBrush(el.MutedColor);
            g.DrawString(WeatherService.Error ?? (w == null ? "Set Screen › Weather location" : "No forecast"), font, muted, box, fmt);
            return box;
        }

        var inner = RectangleF.Inflate(box, -8, -8);
        int n = days.Count;
        var c = CultureInfo.CurrentCulture;
        var today = DateTime.Today;
        using var text = new SolidBrush(el.TextColor);
        using var mutedBrush = new SolidBrush(el.MutedColor);
        using var rain = new SolidBrush(el.RainColor);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        string DayName(WeatherService.Day d) => d.Date.Date == today ? "Today" : d.Date.ToString("ddd", c);
        string Temp(float t) => float.IsNaN(t) ? "--" : t.ToString("F0", c) + "°";

        if (el.Horizontal)
        {
            float cw = inner.Width / n;
            float fs = el.FontSize > 0 ? el.FontSize : Math.Clamp(Math.Min(inner.Height / 8.5f, cw / 4.2f), 9, 30);
            var labelFont = GetFont("Segoe UI", fs, false);
            var bold = GetFont("Segoe UI", fs * 1.1f, true);
            var small = GetFont("Segoe UI", fs * 0.85f, false);
            float labelH = fs * 1.45f, tempH = fs * 1.5f, rainH = el.ShowRain ? fs * 1.25f : 0;
            float iconSize = Math.Max(8, Math.Min(cw * 0.7f, inner.Height - labelH - tempH - rainH - 6));

            for (int i = 0; i < n; i++)
            {
                var d = days[i];
                var col = new RectangleF(inner.Left + i * cw, inner.Top, cw, inner.Height);
                if (d.Date.Date == today && el.TodayHighlight.A > 0)
                {
                    using var hl = new SolidBrush(el.TodayHighlight);
                    using var path = RoundedRect(RectangleF.Inflate(col, -2, 0), 8);
                    g.FillPath(hl, path);
                }
                float y = col.Top;
                g.DrawString(DayName(d), labelFont, d.Date.Date == today ? text : mutedBrush, new RectangleF(col.X, y, cw, labelH), center);
                y += labelH;
                float iconTop = y + (inner.Height - labelH - tempH - rainH - iconSize) / 2;
                WeatherIcons.Draw(g, d.Code, true, new RectangleF(col.X + (cw - iconSize) / 2, iconTop, iconSize, iconSize));
                y = col.Bottom - tempH - rainH;

                // High in bold, low muted, centred as a pair.
                string hi = Temp(d.High), lo = " " + Temp(d.Low);
                float hiW = g.MeasureString(hi, bold, PointF.Empty, StringFormat.GenericTypographic).Width;
                float loW = g.MeasureString(lo, labelFont, PointF.Empty, StringFormat.GenericTypographic).Width;
                float x = col.X + (cw - hiW - loW) / 2;
                g.DrawString(hi, bold, text, x, y + (tempH - bold.GetHeight(g)) / 2, StringFormat.GenericTypographic);
                g.DrawString(lo, labelFont, mutedBrush, x + hiW, y + (tempH - labelFont.GetHeight(g)) / 2 + fs * 0.08f, StringFormat.GenericTypographic);

                if (el.ShowRain && d.RainChance >= 0)
                    DrawRainChance(g, d.RainChance, small, d.RainChance >= 30 ? rain : mutedBrush, new RectangleF(col.X, col.Bottom - rainH, cw, rainH));
            }
        }
        else
        {
            float rh = inner.Height / n;
            float fs = el.FontSize > 0 ? el.FontSize : Math.Clamp(rh / 2.4f, 9, 30);
            var labelFont = GetFont("Segoe UI", fs, false);
            var bold = GetFont("Segoe UI", fs, true);
            var small = GetFont("Segoe UI", fs * 0.85f, false);
            using var left = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            using var right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            float iconSize = Math.Max(8, rh * 0.85f);
            float dayW = fs * 4, tempW = fs * 4.2f;

            for (int i = 0; i < n; i++)
            {
                var d = days[i];
                var row = new RectangleF(inner.Left, inner.Top + i * rh, inner.Width, rh);
                if (d.Date.Date == today && el.TodayHighlight.A > 0)
                {
                    using var hl = new SolidBrush(el.TodayHighlight);
                    using var path = RoundedRect(RectangleF.Inflate(row, 0, -1), 6);
                    g.FillPath(hl, path);
                }
                g.DrawString(DayName(d), labelFont, d.Date.Date == today ? text : mutedBrush, new RectangleF(row.X + 6, row.Y, dayW, rh), left);
                WeatherIcons.Draw(g, d.Code, true, new RectangleF(row.X + 6 + dayW, row.Y + (rh - iconSize) / 2, iconSize, iconSize));
                float descX = row.X + 6 + dayW + iconSize + fs * 0.6f;
                float descW = row.Right - tempW - descX - (el.ShowRain ? fs * 3.6f : 0);
                if (descW > fs * 3)
                {
                    using var trim = new StringFormat(left) { Trimming = StringTrimming.EllipsisCharacter };
                    g.DrawString(WeatherService.Describe(d.Code), small, mutedBrush, new RectangleF(descX, row.Y, descW, rh), trim);
                }
                if (el.ShowRain && d.RainChance >= 0)
                    DrawRainChance(g, d.RainChance, small, d.RainChance >= 30 ? rain : mutedBrush,
                        new RectangleF(row.Right - tempW - fs * 3.6f, row.Y, fs * 3.4f, rh));
                g.DrawString(Temp(d.High), bold, text, new RectangleF(row.Right - tempW, row.Y, tempW / 2, rh), right);
                g.DrawString(Temp(d.Low), labelFont, mutedBrush, new RectangleF(row.Right - tempW / 2, row.Y, tempW / 2 - 6, rh), right);
            }
        }
        return box;
    }

    /// <summary>A small raindrop and "40%", centred in <paramref name="r"/>.</summary>
    private static void DrawRainChance(Graphics g, int percent, Font font, Brush brush, RectangleF r)
    {
        string s = percent + "%";
        float tw = g.MeasureString(s, font, PointF.Empty, StringFormat.GenericTypographic).Width;
        float dh = font.Size * 0.8f, dw = dh * 0.7f;
        float x = r.X + (r.Width - dw - 3 - tw) / 2, cy = r.Y + r.Height / 2;
        using (var drop = WeatherIcons.Drop(new RectangleF(x, cy - dh / 2, dw, dh))) g.FillPath(brush, drop);
        g.DrawString(s, font, brush, x + dw + 3, cy - font.GetHeight(g) / 2 + font.Size * 0.08f, StringFormat.GenericTypographic);
    }
}

/// <summary>Colour weather icons drawn as shapes (crisp at any size, unlike emoji), by Open-Meteo / WMO weather code.</summary>
public static class WeatherIcons
{
    private static readonly Color Sun = Color.FromArgb(255, 200, 60);
    private static readonly Color Moon = Color.FromArgb(235, 230, 190);
    private static readonly Color CloudLight = Color.FromArgb(235, 240, 248);
    private static readonly Color CloudGrey = Color.FromArgb(170, 180, 195);
    private static readonly Color CloudDark = Color.FromArgb(110, 118, 135);
    private static readonly Color Rain = Color.FromArgb(80, 160, 255);
    private static readonly Color Snow = Color.White;
    private static readonly Color Bolt = Color.FromArgb(255, 210, 50);

    public static void Draw(Graphics g, int code, bool day, RectangleF r)
    {
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = Math.Min(r.Width, r.Height);
        r = new RectangleF(r.X + (r.Width - s) / 2, r.Y + (r.Height - s) / 2, s, s);
        RectangleF U(float x, float y, float w, float h) => new(r.X + x * s, r.Y + y * s, w * s, h * s);

        switch (code)
        {
            case 0:
                if (day) DrawSun(g, U(0.1f, 0.1f, 0.8f, 0.8f)); else DrawMoon(g, U(0.15f, 0.15f, 0.7f, 0.7f));
                break;
            case 1 or 2:
                if (day) DrawSun(g, U(0.02f, 0.02f, 0.62f, 0.62f)); else DrawMoon(g, U(0.08f, 0.06f, 0.5f, 0.5f));
                DrawCloud(g, U(0.22f, 0.36f, 0.76f, 0.5f), code == 1 ? CloudLight : CloudLight);
                break;
            case 3:
                DrawCloud(g, U(0.02f, 0.14f, 0.62f, 0.42f), CloudGrey);
                DrawCloud(g, U(0.2f, 0.3f, 0.78f, 0.52f), CloudLight);
                break;
            case 45 or 48:
                DrawCloud(g, U(0.12f, 0.08f, 0.76f, 0.5f), CloudGrey);
                using (var fog = new Pen(CloudLight, s * 0.07f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(fog, U(0.12f, 0.68f, 0, 0).Location, U(0.88f, 0.68f, 0, 0).Location);
                    g.DrawLine(fog, U(0.22f, 0.84f, 0, 0).Location, U(0.78f, 0.84f, 0, 0).Location);
                }
                break;
            case >= 51 and <= 57:
                DrawCloud(g, U(0.1f, 0.08f, 0.8f, 0.54f), CloudLight);
                DrawDrops(g, s, U(0.3f, 0.66f, 0.45f, 0.3f), 2, Rain);
                break;
            case >= 61 and <= 67 or >= 80 and <= 82:
                DrawCloud(g, U(0.1f, 0.06f, 0.8f, 0.54f), code is 65 or 67 or 82 ? CloudGrey : CloudLight);
                DrawDrops(g, s, U(0.22f, 0.64f, 0.6f, 0.32f), 3, Rain);
                break;
            case >= 71 and <= 77 or 85 or 86:
                DrawCloud(g, U(0.1f, 0.06f, 0.8f, 0.54f), CloudLight);
                DrawFlakes(g, s, U(0.22f, 0.66f, 0.6f, 0.28f), Snow);
                break;
            case >= 95:
                DrawCloud(g, U(0.08f, 0.04f, 0.84f, 0.54f), CloudDark);
                DrawBolt(g, U(0.4f, 0.48f, 0.26f, 0.48f));
                DrawDrops(g, s, U(0.16f, 0.66f, 0.18f, 0.26f), 1, Rain);
                DrawDrops(g, s, U(0.7f, 0.66f, 0.18f, 0.26f), 1, Rain);
                break;
            default:
                DrawCloud(g, U(0.1f, 0.2f, 0.8f, 0.54f), CloudGrey);
                break;
        }
        g.Restore(state);
    }

    private static void DrawSun(Graphics g, RectangleF r)
    {
        float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2, rad = r.Width / 2;
        using var pen = new Pen(Sun, Math.Max(1, rad * 0.14f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4;
            g.DrawLine(pen, cx + (float)Math.Cos(a) * rad * 0.68f, cy + (float)Math.Sin(a) * rad * 0.68f,
                            cx + (float)Math.Cos(a) * rad * 0.95f, cy + (float)Math.Sin(a) * rad * 0.95f);
        }
        using var glow = new SolidBrush(Sun);
        g.FillEllipse(glow, cx - rad * 0.48f, cy - rad * 0.48f, rad * 0.96f, rad * 0.96f);
    }

    private static void DrawMoon(Graphics g, RectangleF r)
    {
        using var disc = new GraphicsPath();
        disc.AddEllipse(r);
        using var region = new Region(disc);
        using var bite = new GraphicsPath();
        bite.AddEllipse(r.X + r.Width * 0.32f, r.Y - r.Height * 0.12f, r.Width, r.Height);
        region.Exclude(bite);
        using var brush = new SolidBrush(Moon);
        g.FillRegion(brush, region);
    }

    /// <summary>A cloud filling <paramref name="r"/>: three puffs on a rounded base, with a soft shadow.</summary>
    private static void DrawCloud(Graphics g, RectangleF r, Color color)
    {
        using var path = new GraphicsPath { FillMode = FillMode.Winding };
        float w = r.Width, h = r.Height;
        path.AddEllipse(r.X, r.Y + h * 0.38f, w * 0.42f, h * 0.62f);
        path.AddEllipse(r.X + w * 0.2f, r.Y, w * 0.52f, h * 0.84f);
        path.AddEllipse(r.X + w * 0.52f, r.Y + h * 0.26f, w * 0.48f, h * 0.74f);
        path.AddRectangle(new RectangleF(r.X + w * 0.2f, r.Y + h * 0.6f, w * 0.6f, h * 0.4f));
        using (var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
        {
            var st = g.Save();
            g.TranslateTransform(w * 0.02f, h * 0.05f);
            g.FillPath(shadow, path);
            g.Restore(st);
        }
        using var brush = new LinearGradientBrush(RectangleF.Inflate(r, 0, 1), color, ControlPaint.Dark(color, 0.08f), LinearGradientMode.Vertical);
        g.FillPath(brush, path);
    }

    private static void DrawDrops(Graphics g, float s, RectangleF r, int count, Color color)
    {
        using var brush = new SolidBrush(color);
        float dw = s * 0.1f, dh = s * 0.16f;
        for (int i = 0; i < count; i++)
        {
            float x = count == 1 ? r.X + (r.Width - dw) / 2 : r.X + i * (r.Width - dw) / (count - 1);
            float y = r.Y + (i % 2 == 1 ? r.Height - dh : 0);
            using var drop = Drop(new RectangleF(x, y, dw, dh));
            g.FillPath(brush, drop);
        }
    }

    private static void DrawFlakes(Graphics g, float s, RectangleF r, Color color)
    {
        using var brush = new SolidBrush(color);
        float d = s * 0.1f;
        for (int i = 0; i < 3; i++)
        {
            float x = r.X + i * (r.Width - d) / 2;
            float y = r.Y + (i % 2 == 1 ? r.Height - d : 0);
            g.FillEllipse(brush, x, y, d, d);
        }
    }

    private static void DrawBolt(Graphics g, RectangleF r)
    {
        PointF P(float x, float y) => new(r.X + x * r.Width, r.Y + y * r.Height);
        using var brush = new SolidBrush(Bolt);
        g.FillPolygon(brush, [P(0.55f, 0), P(0.05f, 0.58f), P(0.45f, 0.58f), P(0.3f, 1), P(0.95f, 0.38f), P(0.55f, 0.38f), P(0.75f, 0)]);
    }

    /// <summary>A raindrop shape: pointed top, round bottom.</summary>
    public static GraphicsPath Drop(RectangleF r)
    {
        var p = new GraphicsPath();
        float cx = r.X + r.Width / 2;
        p.AddLine(cx, r.Y, r.Right, r.Bottom - r.Width / 2);
        p.AddArc(r.X, r.Bottom - r.Width, r.Width, r.Width, 0, 180);
        p.AddLine(r.X, r.Bottom - r.Width / 2, cx, r.Y);
        p.CloseFigure();
        return p;
    }
}
