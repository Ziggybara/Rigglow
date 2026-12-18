using ThermalLcd.Layout;

namespace ThermalLcd.UI;

/// <summary>Snap guides while dragging/resizing, plus align / distribute / nudge commands.</summary>
public sealed partial class MainForm
{
    private const float SnapDistance = 8f; // in preview (screen) pixels

    // Captured when a drag or resize starts.
    private float[] _snapXs = [], _snapYs = [];
    private RectangleF _dragStartBox;

    // Guide lines to draw (canvas coordinates) while snapping is active.
    private readonly List<float> _guideXs = [], _guideYs = [];

    private bool SnapActive => _cfg.Screen.Snap && (ModifierKeys & Keys.Alt) == 0;

    private float SnapThreshold
    {
        get
        {
            var r = ImageRect();
            return r.IsEmpty ? SnapDistance : SnapDistance * _engine.CanvasSize.Width / r.Width;
        }
    }

    /// <summary>Remember the lines items can snap to: other items' edges and centres, and the screen's edges and centre.</summary>
    private void CaptureSnapLines(IReadOnlyCollection<LcdElement> moving)
    {
        var c = Canvas;
        var xs = new List<float> { 0, c.Width / 2f, c.Width };
        var ys = new List<float> { 0, c.Height / 2f, c.Height };
        foreach (var (el, box) in _engine.Hitboxes)
        {
            if (moving.Contains(el) || box.Width <= 0) continue;
            xs.AddRange([box.Left, box.Left + box.Width / 2, box.Right]);
            ys.AddRange([box.Top, box.Top + box.Height / 2, box.Bottom]);
        }
        _snapXs = [.. xs.Distinct()];
        _snapYs = [.. ys.Distinct()];
    }

    /// <summary>Smallest correction that puts one of <paramref name="points"/> on a snap line, or 0 when none is close.</summary>
    private static float SnapOffset(float[] points, float[] lines, float threshold, List<float> guides)
    {
        float best = float.MaxValue;
        foreach (var p in points)
            foreach (var l in lines)
                if (Math.Abs(l - p) <= threshold && Math.Abs(l - p) < Math.Abs(best)) best = l - p;
        if (best == float.MaxValue) return 0;

        // Show every line that the snapped points now touch.
        foreach (var p in points)
            foreach (var l in lines)
                if (Math.Abs(l - (p + best)) < 0.5f && !guides.Contains(l)) guides.Add(l);
        return best;
    }

    /// <summary>Snap a drag of the selection by (dx, dy); returns the adjusted offset.</summary>
    private (int dx, int dy) SnapDrag(int dx, int dy)
    {
        _guideXs.Clear();
        _guideYs.Clear();
        if (!SnapActive || _dragStartBox.IsEmpty) return (dx, dy);
        float t = SnapThreshold;
        var b = _dragStartBox;
        float l = b.Left + dx, top = b.Top + dy;
        float sx = SnapOffset([l, l + b.Width / 2, l + b.Width], _snapXs, t, _guideXs);
        float sy = SnapOffset([top, top + b.Height / 2, top + b.Height], _snapYs, t, _guideYs);
        return (dx + (int)Math.Round(sx), dy + (int)Math.Round(sy));
    }

    /// <summary>Snap the point that a resize handle is being dragged to (only the axes that handle moves).</summary>
    private PointF SnapResizePoint(PointF p, ResizeHandle h)
    {
        _guideXs.Clear();
        _guideYs.Clear();
        if (!SnapActive) return p;
        float t = SnapThreshold;
        bool movesX = h is not (ResizeHandle.Top or ResizeHandle.Bottom);
        bool movesY = h is not (ResizeHandle.Left or ResizeHandle.Right);
        float x = movesX ? p.X + SnapOffset([p.X], _snapXs, t, _guideXs) : p.X;
        float y = movesY ? p.Y + SnapOffset([p.Y], _snapYs, t, _guideYs) : p.Y;
        return new PointF(x, y);
    }

    private void ClearGuides()
    {
        _guideXs.Clear();
        _guideYs.Clear();
        _dragStartBox = RectangleF.Empty;
    }

    private void DrawGuides(Graphics g, RectangleF image, float scale)
    {
        if (_guideXs.Count == 0 && _guideYs.Count == 0) return;
        using var pen = new Pen(Color.FromArgb(255, 60, 200), 1) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
        foreach (var x in _guideXs)
        {
            float sx = image.X + x * scale;
            g.DrawLine(pen, sx, image.Top, sx, image.Bottom);
        }
        foreach (var y in _guideYs)
        {
            float sy = image.Y + y * scale;
            g.DrawLine(pen, image.Left, sy, image.Right, sy);
        }
    }

    private static RectangleF Union(IEnumerable<RectangleF> boxes) =>
        boxes.Aggregate(RectangleF.Empty, (a, b) => a.IsEmpty ? b : RectangleF.Union(a, b));

    // ---------- align / distribute / nudge ----------

    private enum AlignMode { Left, Center, Right, Top, Middle, Bottom, DistributeH, DistributeV }

    /// <summary>
    /// The selection as blocks that move together: whole groups stay together (so you can line up two templates),
    /// unless everything selected is in the same group, in which case its items are aligned individually.
    /// </summary>
    private List<(List<LcdElement> Items, RectangleF Box)> SelectionUnits()
    {
        var sel = SelectedElements.Where(e => BoxOf(e) != null).ToList();
        bool oneGroup = sel.Select(e => e.Group).Distinct().Count() == 1;
        return sel
            .GroupBy(e => oneGroup || string.IsNullOrEmpty(e.Group) ? (object)e : e.Group)
            .Select(g => (g.ToList(), Union(g.Select(e => BoxOf(e)!.Value))))
            .ToList();
    }

    private void AlignSelected(AlignMode mode)
    {
        var units = SelectionUnits();
        if (units.Count == 0) return;
        var c = Canvas;
        // A single block lines up with the screen; several line up with each other.
        var area = units.Count == 1 ? new RectangleF(0, 0, c.Width, c.Height) : Union(units.Select(u => u.Box));

        var moves = new List<(List<LcdElement> Items, float dx, float dy)>();
        switch (mode)
        {
            case AlignMode.DistributeH or AlignMode.DistributeV when units.Count < 3:
                _infoLabel.Text = "Select at least three items (or groups) to distribute.";
                return;
            case AlignMode.DistributeH:
            {
                var sorted = units.OrderBy(u => u.Box.Left).ToList();
                float gap = (area.Width - sorted.Sum(u => u.Box.Width)) / (sorted.Count - 1), x = area.Left;
                foreach (var u in sorted) { moves.Add((u.Items, x - u.Box.Left, 0)); x += u.Box.Width + gap; }
                break;
            }
            case AlignMode.DistributeV:
            {
                var sorted = units.OrderBy(u => u.Box.Top).ToList();
                float gap = (area.Height - sorted.Sum(u => u.Box.Height)) / (sorted.Count - 1), y = area.Top;
                foreach (var u in sorted) { moves.Add((u.Items, 0, y - u.Box.Top)); y += u.Box.Height + gap; }
                break;
            }
            default:
                foreach (var (items, b) in units)
                    moves.Add(mode switch
                    {
                        AlignMode.Left => (items, area.Left - b.Left, 0),
                        AlignMode.Center => (items, area.Left + area.Width / 2 - (b.Left + b.Width / 2), 0),
                        AlignMode.Right => (items, area.Right - b.Right, 0),
                        AlignMode.Top => (items, 0, area.Top - b.Top),
                        AlignMode.Middle => (items, 0, area.Top + area.Height / 2 - (b.Top + b.Height / 2)),
                        _ => (items, 0, area.Bottom - b.Bottom),
                    });
                break;
        }

        lock (_engine.ConfigLock)
            foreach (var (items, dx, dy) in moves)
                foreach (var el in items)
                {
                    el.X += (int)Math.Round(dx);
                    el.Y += (int)Math.Round(dy);
                }
        _grid.Refresh();
        _preview.Invalidate();
        MarkDirty();
    }

    private void NudgeSelected(int dx, int dy)
    {
        var sel = SelectedElements;
        if (sel.Count == 0) return;
        lock (_engine.ConfigLock)
            foreach (var el in sel) { el.X += dx; el.Y += dy; }
        _grid.Refresh();
        _preview.Invalidate();
        MarkDirty();
    }

    private ToolStripItem[] CreateAlignItems()
    {
        ToolStripMenuItem Item(string text, AlignMode mode) => new(text, null, (_, _) => AlignSelected(mode));
        var snap = new ToolStripMenuItem("Snap to items && screen") { CheckOnClick = true, ToolTipText = "Hold Alt while dragging to place freely." };
        snap.Checked = _cfg.Screen.Snap;
        snap.CheckedChanged += (_, _) => SetSnap(snap.Checked);
        snap.Paint += (_, _) => { if (snap.Checked != _cfg.Screen.Snap) snap.Checked = _cfg.Screen.Snap; };
        return
        [
            Item("Align left", AlignMode.Left),
            Item("Align centres", AlignMode.Center),
            Item("Align right", AlignMode.Right),
            new ToolStripSeparator(),
            Item("Align top", AlignMode.Top),
            Item("Align middles", AlignMode.Middle),
            Item("Align bottom", AlignMode.Bottom),
            new ToolStripSeparator(),
            Item("Distribute horizontally", AlignMode.DistributeH),
            Item("Distribute vertically", AlignMode.DistributeV),
            new ToolStripSeparator(),
            snap,
        ];
    }

    private void SetSnap(bool on)
    {
        if (_cfg.Screen.Snap == on) return;
        _cfg.Screen.Snap = on;
        _grid.Refresh();
        MarkDirty();
    }
}
