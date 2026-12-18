using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Text.RegularExpressions;
using ThermalLcd.Layout;
using ThermalLcd.Sensors;

namespace ThermalLcd.Rendering;

/// <summary>Draws one frame: background (colour, image or video frame), dimming, then every visible text element.</summary>
public sealed partial class FrameRenderer : IDisposable
{
    private readonly Dictionary<string, (DateTime Stamp, Bitmap? Image)> _images = [];
    private readonly Dictionary<(string, float, bool), Font> _fonts = [];

    /// <summary>Set by the engine when videos can't play (e.g. ffmpeg missing); shown in video placeholders.</summary>
    public string? VideoUnavailable { get; set; }

    [GeneratedRegex(@"\{(\w+)(?::([^}]*))?\}")]
    private static partial Regex TokenRegex();

    /// <param name="page">Page being shown: items on page 0 always draw, others only on their page.</param>
    public Bitmap Render(LayoutConfig cfg, Size size, Bitmap? videoFrame,
        IReadOnlyDictionary<VideoElement, Bitmap> elementFrames, int page, out (LcdElement Element, RectangleF Box)[] hitboxes)
    {
        var s = cfg.Screen;
        var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(s.BackgroundColor);

        if (s.Mode == BackgroundMode.Image && GetImage(s.ImagePath) is { } img)
            DrawCover(g, img, size);
        else if (s.Mode == BackgroundMode.Video && videoFrame != null)
            g.DrawImage(videoFrame, 0, 0, size.Width, size.Height);

        if (s.Dim > 0)
        {
            using var dim = new SolidBrush(Color.FromArgb(Math.Clamp(s.Dim, 0, 255), 0, 0, 0));
            g.FillRectangle(dim, 0, 0, size.Width, size.Height);
        }

        var boxes = new List<(LcdElement, RectangleF)>();
        foreach (var el in cfg.Elements)
        {
            if (!el.Visible || (el.Page != 0 && el.Page != page)) continue;
            RectangleF? box = el switch
            {
                TextElement t => DrawText(g, t),
                IconElement i => DrawIcon(g, i),
                ImageElement im => DrawImage(g, im),
                VideoElement v => DrawVideo(g, v, elementFrames.GetValueOrDefault(v)),
                GraphElement gr => DrawGraph(g, gr),
                GaugeElement ga => DrawGauge(g, ga),
                AlbumArtElement a => DrawAlbumArt(g, a),
                VisualizerElement vz => DrawVisualizer(g, vz),
                ForecastElement fc => DrawForecast(g, fc),
                _ => null,
            };
            if (box is { } b) boxes.Add((el, b));
        }
        hitboxes = [.. boxes];
        return bmp;
    }

    private static SensorReading? Reading(string? id) =>
        string.IsNullOrEmpty(id) ? null : SensorService.Instance.TryGet(id);

    private RectangleF? DrawText(Graphics g, TextElement el)
    {
        var text = Expand(el);
        if (text.Length == 0) return null;
        var font = GetFont(el.FontFamily, el.FontSize, el.Bold);
        var color = el.ValueColors.Apply(el.Color, Reading(el.SensorId)?.Value);

        using var fmt = new StringFormat(StringFormat.GenericDefault);
        var measured = g.MeasureString(text, font);
        if (el.MaxWidth > 0 && measured.Width > el.MaxWidth)
        {
            // Too long: cut off with an ellipsis.
            fmt.Trimming = StringTrimming.EllipsisCharacter;
            fmt.FormatFlags |= StringFormatFlags.NoWrap;
            measured = new SizeF(el.MaxWidth, measured.Height);
        }
        float x = el.Align switch
        {
            TextAlignment.Center => el.X - measured.Width / 2,
            TextAlignment.Right => el.X - measured.Width,
            _ => el.X,
        };
        var box = new RectangleF(x, el.Y, measured.Width + 1, measured.Height);
        if (el.Shadow)
        {
            using var shadow = new SolidBrush(Color.FromArgb(Math.Min(160, (int)color.A), 0, 0, 0));
            float off = Math.Max(1.5f, el.FontSize / 24f);
            g.DrawString(text, font, shadow, box with { X = box.X + off, Y = box.Y + off }, fmt);
        }
        using (var brush = new SolidBrush(color))
            g.DrawString(text, font, brush, box, fmt);
        return box;
    }

    // ---------- graphs ----------

    private RectangleF? DrawGraph(Graphics g, GraphElement el)
    {
        var box = new RectangleF(el.X, el.Y, Math.Max(16, el.Width), Math.Max(16, el.Height));
        if (el.Background.A > 0)
        {
            using var bg = new SolidBrush(el.Background);
            using var path = RoundedRect(box, 8);
            g.FillPath(bg, path);
        }

        int seconds = Math.Clamp(el.Seconds, 5, SensorService.HistoryLength);
        var s1 = string.IsNullOrEmpty(el.SensorId) ? null : SensorService.Instance.History(el.SensorId, seconds);
        var s2 = string.IsNullOrEmpty(el.Sensor2Id) ? null : SensorService.Instance.History(el.Sensor2Id, seconds);

        var inner = RectangleF.Inflate(box, -6, -6);
        float min = el.Min, max = el.Max;
        if (el.AutoRange)
        {
            var values = (s1 ?? []).Concat(s2 ?? []).Where(v => !float.IsNaN(v)).ToList();
            min = values.Count > 0 ? Math.Min(0, values.Min()) : 0;
            max = values.Count > 0 ? values.Max() : 1;
            max = max <= min ? min + 1 : NiceCeiling(min + (max - min) * 1.1f); // headroom, rounded to a tidy number
        }
        if (max <= min) max = min + 1;

        // ----- labels: heading and current values on a row at the top, the scale down the left -----
        var r1 = Reading(el.SensorId);
        var r2 = Reading(el.Sensor2Id);
        float fontSize = el.FontSize > 0 ? el.FontSize : Math.Clamp(box.Height / 7f, 10, 22);
        var titleFont = GetFont("Segoe UI", fontSize, true);
        var labelFont = GetFont("Segoe UI", fontSize, false);
        var scaleFont = GetFont("Segoe UI", fontSize * 0.8f, false);
        string Fmt(SensorReading? r, float v) => r == null ? v.ToString("0.#", CultureInfo.CurrentCulture) : FormatValue(r, v, el.Decimals);

        bool header = el.Title.Length > 0 || (el.ShowValues && (r1 != null || r2 != null));
        if (header)
        {
            float rowH = titleFont.GetHeight(g);
            using var titleBrush = new SolidBrush(el.LabelColor);
            if (el.Title.Length > 0) g.DrawString(el.Title, titleFont, titleBrush, inner.Left, inner.Top);
            if (el.ShowValues)
            {
                // Right-aligned, in line order: first line's value, then the second's.
                var parts = new[] { (r1, el.ValueColors.Apply(el.Color, r1?.Value)), (r2, el.Color2) }
                    .Where(p => p.Item1 != null)
                    .Select(p => (Text: p.Item1!.Value is float v ? Fmt(p.Item1, v) : "--", Color: p.Item2))
                    .ToList();
                float gap = fontSize * 0.6f;
                float x = inner.Right - parts.Sum(p => g.MeasureString(p.Text, titleFont).Width) - gap * (parts.Count - 1);
                foreach (var (text, color) in parts)
                {
                    using var brush = new SolidBrush(color);
                    g.DrawString(text, titleFont, brush, x, inner.Top);
                    x += g.MeasureString(text, titleFont).Width + gap;
                }
            }
            inner = RectangleF.FromLTRB(inner.Left, inner.Top + rowH + 2, inner.Right, inner.Bottom);
        }

        if (el.ShowScale && inner.Height > fontSize * 2)
        {
            var scaleSource = r1 ?? r2;
            string top = Fmt(scaleSource, max), bottom = Fmt(scaleSource, min);
            float w = Math.Max(g.MeasureString(top, scaleFont).Width, g.MeasureString(bottom, scaleFont).Width);
            using var muted = new SolidBrush(Color.FromArgb(150, el.LabelColor));
            using var right = new StringFormat { Alignment = StringAlignment.Far };
            float h = scaleFont.GetHeight(g);
            // Inset the plot by half a label so each label sits centred on the top / bottom of the plot.
            inner = RectangleF.FromLTRB(inner.Left, inner.Top + h / 2, inner.Right, inner.Bottom - h / 2);
            g.DrawString(top, scaleFont, muted, new RectangleF(inner.Left, inner.Top - h / 2, w, h), right);
            g.DrawString(bottom, scaleFont, muted, new RectangleF(inner.Left, inner.Bottom - h / 2, w, h), right);
            inner = RectangleF.FromLTRB(inner.Left + w + 6, inner.Top, inner.Right, inner.Bottom);
            using var axis = new Pen(Color.FromArgb(60, 255, 255, 255), 1);
            g.DrawLine(axis, inner.Left, inner.Top, inner.Right, inner.Top);
            g.DrawLine(axis, inner.Left, inner.Bottom, inner.Right, inner.Bottom);
        }

        if (el.Grid)
        {
            using var grid = new Pen(Color.FromArgb(40, 255, 255, 255), 1);
            for (int i = 1; i <= 3; i++)
            {
                float y = inner.Top + inner.Height * i / 4f;
                g.DrawLine(grid, inner.Left, y, inner.Right, y);
            }
        }

        if (s2 != null) DrawSeries(g, el, s2, inner, min, max, el.Color2);
        if (s1 != null)
        {
            float latest = s1.LastOrDefault(v => !float.IsNaN(v), float.NaN);
            DrawSeries(g, el, s1, inner, min, max, el.ValueColors.Apply(el.Color, float.IsNaN(latest) ? null : latest));
        }
        if (s1 == null && s2 == null)
        {
            var font = GetFont("Segoe UI", Math.Clamp(box.Height / 6, 10, 22), false);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("choose a sensor", font, Brushes.Gray, box, fmt);
        }
        return box;
    }

    private static void DrawSeries(Graphics g, GraphElement el, float[] data, RectangleF r, float min, float max, Color color)
    {
        float step = r.Width / Math.Max(1, data.Length - 1);
        float Y(float v) => r.Bottom - Math.Clamp((v - min) / (max - min), 0, 1) * r.Height;

        if (el.Style == GraphStyle.Bars)
        {
            using var brush = new SolidBrush(color);
            float bw = Math.Max(1, r.Width / data.Length - 1);
            for (int i = 0; i < data.Length; i++)
            {
                if (float.IsNaN(data[i])) continue;
                float y = Y(data[i]);
                g.FillRectangle(brush, r.Left + i * r.Width / data.Length, y, bw, r.Bottom - y);
            }
            return;
        }

        // Split into runs of real readings so gaps stay gaps.
        var run = new List<PointF>();
        void Flush()
        {
            if (run.Count >= 2)
            {
                if (el.Style == GraphStyle.Area)
                {
                    using var path = new GraphicsPath();
                    path.AddLines([.. run]);
                    path.AddLine(run[^1], new PointF(run[^1].X, r.Bottom));
                    path.AddLine(new PointF(run[^1].X, r.Bottom), new PointF(run[0].X, r.Bottom));
                    path.CloseFigure();
                    using var fill = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2),
                        Color.FromArgb(110, color), Color.FromArgb(10, color), LinearGradientMode.Vertical);
                    g.FillPath(fill, path);
                }
                using var pen = new Pen(color, Math.Max(1, el.LineWidth)) { LineJoin = LineJoin.Round };
                g.DrawLines(pen, [.. run]);
            }
            run.Clear();
        }
        for (int i = 0; i < data.Length; i++)
        {
            if (float.IsNaN(data[i])) { Flush(); continue; }
            run.Add(new PointF(r.Left + i * step, Y(data[i])));
        }
        Flush();
    }

    // ---------- gauges ----------

    private RectangleF? DrawGauge(Graphics g, GaugeElement el)
    {
        var box = new RectangleF(el.X, el.Y, Math.Max(16, el.Width), Math.Max(8, el.Height));
        var r = Reading(el.SensorId);
        float span = el.Max - el.Min;
        float frac = r?.Value is float v && span != 0 ? Math.Clamp((v - el.Min) / span, 0, 1) : 0;
        var color = el.ValueColors.Apply(el.Color, r?.Value);
        using var track = new SolidBrush(el.TrackColor);
        using var fill = new SolidBrush(color);

        if (el.Style == GaugeStyle.Bar)
        {
            bool vertical = box.Height > box.Width;
            float radius = Math.Min(box.Width, box.Height) / 2;
            using (var path = RoundedRect(box, radius)) g.FillPath(track, path);
            if (frac > 0)
            {
                var part = vertical
                    ? new RectangleF(box.X, box.Bottom - box.Height * frac, box.Width, box.Height * frac)
                    : new RectangleF(box.X, box.Y, box.Width * frac, box.Height);
                // Keep the rounded ends even when nearly empty.
                if (vertical) part = part with { Height = Math.Max(part.Height, box.Width), Y = Math.Min(part.Y, box.Bottom - box.Width) };
                else part = part with { Width = Math.Max(part.Width, box.Height) };
                using var path = RoundedRect(part, radius);
                g.FillPath(fill, path);
            }
            DrawGaugeLabel(g, el, box, Math.Min(box.Height, box.Width) * 0.6f);
            return box;
        }

        float d = Math.Min(box.Width, box.Height);
        float t = Math.Clamp(el.Thickness, 2, d / 2);
        var circle = new RectangleF(box.X + (box.Width - d) / 2 + t / 2, box.Y + (box.Height - d) / 2 + t / 2, d - t, d - t);
        float start = el.Style == GaugeStyle.Arc ? 135 : -90, sweep = el.Style == GaugeStyle.Arc ? 270 : 360;
        using (var pen = new Pen(el.TrackColor, t) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            if (sweep >= 360) g.DrawEllipse(pen, circle);
            else g.DrawArc(pen, circle, start, sweep);
        }
        if (frac > 0)
        {
            using var pen = new Pen(color, t) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(pen, circle, start, Math.Max(0.5f, sweep * frac));
        }
        DrawGaugeLabel(g, el, box, d * 0.24f);
        return box;
    }

    private void DrawGaugeLabel(Graphics g, GaugeElement el, RectangleF box, float autoSize)
    {
        if (string.IsNullOrEmpty(el.Label)) return;
        var text = Expand(el.Label, el.SensorId, el.Decimals);
        var font = GetFont("Segoe UI", el.FontSize > 0 ? el.FontSize : Math.Clamp(autoSize, 8, 200), true);
        using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        using var shadow = new SolidBrush(Color.FromArgb(140, 0, 0, 0));
        using var brush = new SolidBrush(el.LabelColor);
        g.DrawString(text, font, shadow, box with { X = box.X + 1.5f, Y = box.Y + 1.5f }, fmt);
        g.DrawString(text, font, brush, box, fmt);
    }

    // ---------- album art ----------

    private RectangleF? DrawAlbumArt(Graphics g, AlbumArtElement el)
    {
        var box = new RectangleF(el.X, el.Y, Math.Max(16, el.Width), Math.Max(16, el.Height));
        float opacity = Math.Clamp(el.Opacity, 0, 100) / 100f;
        using var clip = RoundedRect(box, Math.Clamp(el.CornerRadius, 0, (int)(Math.Min(box.Width, box.Height) / 2)));
        bool drawn = false;
        MediaService.WithArt(art =>
        {
            if (art == null) return;
            var state = g.Save();
            g.SetClip(clip);
            // Cover: fill the box, cropping the art if the shapes differ.
            float s = Math.Max(box.Width / art.Width, box.Height / art.Height);
            float w = art.Width * s, h = art.Height * s;
            var dest = new RectangleF(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
            if (opacity >= 1f) g.DrawImage(art, dest);
            else
            {
                using var attrs = new ImageAttributes();
                attrs.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
                g.DrawImage(art, Rectangle.Round(dest), 0, 0, art.Width, art.Height, GraphicsUnit.Pixel, attrs);
            }
            g.Restore(state);
            drawn = true;
        });
        if (!drawn && el.Placeholder)
        {
            using var bg = new SolidBrush(Color.FromArgb((int)(140 * opacity), 50, 50, 64));
            g.FillPath(bg, clip);
            var font = GetFont(IconElement.DefaultFont, Math.Min(box.Width, box.Height) * 0.4f, false);
            using var fmt = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoClip };
            using var note = new SolidBrush(Color.FromArgb((int)(160 * opacity), 200, 200, 215));
            g.DrawString("", font, note, box, fmt);
        }
        return box;
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private RectangleF? DrawIcon(Graphics g, IconElement el)
    {
        var glyph = el.GlyphText;
        if (glyph.Length == 0) return null;
        var font = GetFont(el.FontFamily, el.Size, false);
        float size = Math.Clamp(el.Size, 4f, 400f);
        var box = new RectangleF(el.X, el.Y, size, size);
        using var fmt = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoClip };

        var state = g.Save();
        if (el.Angle != 0)
        {
            g.TranslateTransform(box.X + size / 2, box.Y + size / 2);
            g.RotateTransform(el.Angle);
            g.TranslateTransform(-(box.X + size / 2), -(box.Y + size / 2));
        }
        var color = el.ValueColors.Apply(el.Color, Reading(el.SensorId)?.Value);
        if (el.Shadow)
        {
            using var shadow = new SolidBrush(Color.FromArgb(Math.Min(160, (int)color.A), 0, 0, 0));
            float off = Math.Max(1.5f, size / 24f);
            g.DrawString(glyph, font, shadow, new RectangleF(box.X + off, box.Y + off, size, size), fmt);
        }
        using (var brush = new SolidBrush(color))
            g.DrawString(glyph, font, brush, box, fmt);
        g.Restore(state);
        return box;
    }

    private RectangleF? DrawImage(Graphics g, ImageElement el)
    {
        if (GetImage(el.Path) is not { } img) return null;
        float w = el.Width, h = el.Height;
        if (w <= 0 && h <= 0) { w = img.Width; h = img.Height; }
        else if (w <= 0) w = h * img.Width / img.Height;
        else if (h <= 0) h = w * img.Height / img.Width;
        var dest = new RectangleF(el.X, el.Y, w, h);

        float opacity = Math.Clamp(el.Opacity, 0, 100) / 100f;
        if (opacity >= 1f && el.Tint.A == 0)
        {
            g.DrawImage(img, dest);
            return dest;
        }

        var m = el.Tint.A == 0
            ? new System.Drawing.Imaging.ColorMatrix { Matrix33 = opacity }
            : new System.Drawing.Imaging.ColorMatrix(
            [
                [0, 0, 0, 0, 0],
                [0, 0, 0, 0, 0],
                [0, 0, 0, 0, 0],
                [0, 0, 0, opacity * el.Tint.A / 255f, 0],
                [el.Tint.R / 255f, el.Tint.G / 255f, el.Tint.B / 255f, 0, 1],
            ]);
        using var attrs = new System.Drawing.Imaging.ImageAttributes();
        attrs.SetColorMatrix(m);
        g.DrawImage(img, Rectangle.Round(dest), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel, attrs);
        return dest;
    }

    private RectangleF? DrawVideo(Graphics g, VideoElement el, Bitmap? frame)
    {
        var dest = new RectangleF(el.X, el.Y, Math.Max(16, el.Width), Math.Max(16, el.Height));
        if (frame == null)
        {
            // Placeholder so the item stays visible and selectable until frames arrive (or if the file is missing).
            using var bg = new SolidBrush(Color.FromArgb(160, 40, 40, 48));
            using var pen = new Pen(Color.FromArgb(120, 200, 200, 210)) { DashStyle = DashStyle.Dash };
            g.FillRectangle(bg, dest);
            g.DrawRectangle(pen, dest.X, dest.Y, dest.Width - 1, dest.Height - 1);
            var label = !File.Exists(el.Path) ? "▶ choose a video file"
                : VideoUnavailable ?? "▶ loading video…";
            var font = GetFont("Segoe UI", Math.Clamp(dest.Height / 8, 10, 28), false);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(label, font, Brushes.Gainsboro, dest, fmt);
            return dest;
        }

        float opacity = Math.Clamp(el.Opacity, 0, 100) / 100f;
        if (opacity >= 1f)
        {
            g.DrawImage(frame, dest);
            return dest;
        }
        using var attrs = new System.Drawing.Imaging.ImageAttributes();
        attrs.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = opacity });
        g.DrawImage(frame, Rectangle.Round(dest), 0, 0, frame.Width, frame.Height, GraphicsUnit.Pixel, attrs);
        return dest;
    }

    public static string Expand(TextElement el) => Expand(el.Template, el.SensorId, el.Decimals, el.TimeZone);

    public static string Expand(string? text, string? sensorId, int decimals, string? timeZone = null)
    {
        var r = Reading(sensorId);
        string Num(float? v) => v is float f
            ? f.ToString("F" + Math.Clamp(decimals, 0, 4), CultureInfo.CurrentCulture)
            : "--";

        var template = (text ?? "").Replace("\\n", "\n");
        return TokenRegex().Replace(template, m =>
        {
            var fmt = m.Groups[2].Success ? m.Groups[2].Value : null;
            try
            {
                return m.Groups[1].Value.ToLowerInvariant() switch
                {
                    "media" => Media(fmt),
                    "weather" => WeatherText(fmt),
                    "value" => Num(r?.Value),
                    "auto" => AutoScaled(r, Num),
                    "bits" => r is { Type: LibreHardwareMonitor.Hardware.SensorType.Throughput, Value: float mbs } ? Bits(mbs) : AutoScaled(r, Num),
                    "min" => Num(r?.Min),
                    "max" => Num(r?.Max),
                    "unit" => r?.Unit ?? "",
                    "name" => r?.Name ?? "",
                    "hardware" => r?.Hardware ?? "",
                    "time" => Clock(fmt, "HH:mm", timeZone),
                    "date" => Clock(fmt, "ddd d MMM", timeZone),
                    _ => m.Value,
                };
            }
            catch (FormatException) { return m.Value; }
        });
    }

    /// <summary>Time or date in the item's zone; "HH:mm@Tokyo" picks another zone for this placeholder only.</summary>
    private static string Clock(string? fmt, string fallback, string? timeZone)
    {
        if (fmt != null && fmt.LastIndexOf('@') is int at and >= 0)
        {
            timeZone = fmt[(at + 1)..];
            fmt = at > 0 ? fmt[..at] : null;
        }
        return TimeZones.Now(timeZone).ToString(string.IsNullOrEmpty(fmt) ? fallback : fmt, CultureInfo.CurrentCulture);
    }

    private static string Media(string? part)
    {
        var t = MediaService.Current;
        static string Clock(TimeSpan s) => s.TotalHours >= 1 ? s.ToString(@"h\:mm\:ss") : s.ToString(@"m\:ss");
        return (part ?? "").ToLowerInvariant() switch
        {
            "title" => t is { Title.Length: > 0 } ? t.Title : "Nothing playing",
            "artist" => t?.Artist ?? "",
            "album" => t?.Album ?? "",
            "status" => t == null ? "" : t.Playing ? "Playing" : "Paused",
            "position" => t is { Length.TotalSeconds: > 0 } ? Clock(t.Position) : "",
            "length" => t is { Length.TotalSeconds: > 0 } ? Clock(t.Length) : "",
            "time" => t is { Length.TotalSeconds: > 0 } ? $"{Clock(t.Position)} / {Clock(t.Length)}" : "",
            _ => t is not { Title.Length: > 0 } ? "Nothing playing" : t.Artist.Length > 0 ? $"{t.Artist} – {t.Title}" : t.Title,
        };
    }

    private static string WeatherText(string? part)
    {
        var w = WeatherService.Current;
        if (w == null) return (part ?? "") is "" or "desc" ? (WeatherService.Error ?? "set Weather location") : "--";
        var c = CultureInfo.CurrentCulture;
        return (part ?? "").ToLowerInvariant() switch
        {
            "temp" => w.Temp.ToString("F0", c) + w.Unit,
            "desc" => w.Description,
            "emoji" => w.Emoji,
            "high" => w.High.ToString("F0", c) + "°",
            "low" => w.Low.ToString("F0", c) + "°",
            "humidity" => w.Humidity + "%",
            "wind" => w.Wind.ToString("F0", c) + " km/h",
            "place" => w.Place,
            _ => $"{w.Temp.ToString("F0", c)}{w.Unit} {w.Description}",
        };
    }

    /// <summary>Value with a unit that suits its size: KB/s vs MB/s, MB vs GB; other sensors as value+unit.</summary>
    /// <summary>A value of this sensor's kind, in a size-appropriate unit (used for graph labels and scales).</summary>
    private static string FormatValue(SensorReading r, float v, int decimals) =>
        AutoScaled(r with { Value = v }, f => f is float x ? x.ToString("F" + Math.Clamp(decimals, 0, 4), CultureInfo.CurrentCulture) : "--");

    /// <summary>Round up to 1, 2, 2.5 or 5 × a power of ten, so graph scales read cleanly.</summary>
    private static float NiceCeiling(float v)
    {
        if (v <= 0) return 1;
        double mag = Math.Pow(10, Math.Floor(Math.Log10(v)));
        foreach (var step in new[] { 1, 2, 2.5, 5, 10 })
            if (step * mag >= v - 1e-6) return (float)(step * mag);
        return (float)(10 * mag);
    }

    private static string AutoScaled(SensorReading? r, Func<float?, string> num)
    {
        if (r?.Value is not float v) return "--";
        var c = CultureInfo.CurrentCulture;
        return r.Type switch
        {
            // SensorService reports throughput in MB/s, Data in GB and SmallData in MB.
            LibreHardwareMonitor.Hardware.SensorType.Throughput => v < 1
                ? (v * 1024).ToString("F0", c) + " KB/s"
                : v.ToString(v < 100 ? "F1" : "F0", c) + " MB/s",
            LibreHardwareMonitor.Hardware.SensorType.Data => v < 1
                ? (v * 1024).ToString("F0", c) + " MB"
                : v.ToString("F1", c) + " GB",
            LibreHardwareMonitor.Hardware.SensorType.SmallData => v >= 1024
                ? (v / 1024).ToString("F1", c) + " GB"
                : v.ToString("F0", c) + " MB",
            _ => num(v) + r.Unit,
        };
    }

    /// <summary>Network-style bit rate from MB/s, always in Mbit/s (Gbit/s from 1000 Mbit/s up).</summary>
    private static string Bits(float mbPerSecond)
    {
        double mbit = mbPerSecond * 1024.0 * 1024.0 * 8.0 / 1e6;
        var c = CultureInfo.CurrentCulture;
        return mbit switch
        {
            < 10 => mbit.ToString("F2", c) + " Mbit/s",
            < 1000 => mbit.ToString("F1", c) + " Mbit/s",
            _ => (mbit / 1000).ToString("F2", c) + " Gbit/s",
        };
    }

    private Font GetFont(string? family, float size, bool bold)
    {
        var key = (family ?? "Segoe UI", Math.Clamp(size, 4f, 400f), bold);
        if (!_fonts.TryGetValue(key, out var font))
        {
            var style = bold ? FontStyle.Bold : FontStyle.Regular;
            try { font = new Font(key.Item1, key.Item2, style, GraphicsUnit.Pixel); }
            catch (ArgumentException) { font = new Font("Segoe UI", key.Item2, style, GraphicsUnit.Pixel); }
            _fonts[key] = font;
        }
        return font;
    }

    /// <summary>Load (and cache) an image file; reloads it when the file changes on disk.</summary>
    private Bitmap? GetImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        DateTime stamp;
        try { stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
        catch { stamp = DateTime.MinValue; }

        if (_images.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Image;
        cached.Image?.Dispose();

        Bitmap? img = null;
        if (stamp != DateTime.MinValue)
        {
            try
            {
                using var fs = File.OpenRead(path);
                using var src = Image.FromStream(fs);
                img = new Bitmap(src); // detach from the stream so the file isn't locked
            }
            catch { /* unreadable image: draw nothing */ }
        }
        _images[path] = (stamp, img);
        return img;
    }

    private static void DrawCover(Graphics g, Image img, Size size)
    {
        float scale = Math.Max((float)size.Width / img.Width, (float)size.Height / img.Height);
        float w = img.Width * scale, h = img.Height * scale;
        g.DrawImage(img, (size.Width - w) / 2, (size.Height - h) / 2, w, h);
    }

    public void Dispose()
    {
        foreach (var (_, img) in _images.Values) img?.Dispose();
        _images.Clear();
        foreach (var f in _fonts.Values) f.Dispose();
        _fonts.Clear();
    }
}
