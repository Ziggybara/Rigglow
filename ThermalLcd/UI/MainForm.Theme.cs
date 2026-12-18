namespace ThermalLcd.UI;

/// <summary>The editor in the app's dark look (see <see cref="Theme"/>), matching the lighting window.</summary>
public sealed partial class MainForm
{
    private void ApplyTheme(SplitContainer main, SplitContainer right, StatusStrip status)
    {
        Theme.Apply(this);
        Font = new Font("Segoe UI", 9.5f);
        int S(int v) => (int)Math.Round(v * DeviceDpi / 96f);

        // Preview on the page background; list and settings as panels with a little space around them.
        main.SplitterWidth = S(8);
        right.SplitterWidth = S(8);
        main.TabStop = false; // otherwise a focused divider shows a dotted focus line
        right.TabStop = false;
        main.Panel1.BackColor = Theme.Bg;
        main.Panel2.BackColor = Theme.Bg;
        main.Panel2.Padding = new Padding(0, S(8), S(8), 0);
        right.Panel1.BackColor = Theme.Panel;
        right.Panel2.BackColor = Theme.Panel;
        right.Panel1.Padding = new Padding(S(6));
        right.Panel2.Padding = new Padding(S(2), S(6), S(2), S(2));
        status.Padding = new Padding(S(8), 0, S(8), 0);
        status.SizingGrip = false;

        _list.BorderStyle = BorderStyle.None;
        _list.DrawMode = DrawMode.OwnerDrawFixed;
        _list.ItemHeight = S(28);
        _list.DrawItem += DrawListItem;
        _grid.Font = new Font("Segoe UI", 9.5f);
        Theme.StyleGrid(_grid);

        // Context menus are made before this runs; they pick up the shared renderer anyway, but not the font.
        foreach (var menu in new[] { _preview.ContextMenuStrip, _list.ContextMenuStrip })
            if (menu != null) menu.Font = Font;
    }

    private void DrawListItem(object? sender, DrawItemEventArgs e)
    {
        var g = e.Graphics;
        using (var bg = new SolidBrush(Theme.Panel)) g.FillRectangle(bg, e.Bounds);
        if (e.Index < 0 || e.Index >= _list.Items.Count) return;

        bool selected = (e.State & DrawItemState.Selected) != 0;
        var r = new RectangleF(e.Bounds.X + 2, e.Bounds.Y + 1, e.Bounds.Width - 5, e.Bounds.Height - 3);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if (selected)
        {
            Theme.FillRound(g, Color.FromArgb(52, 86, 150), r, 6);
            Theme.FillRound(g, Theme.Accent, new RectangleF(r.X + 2, r.Y + 6, 3, r.Height - 12), 1.5f);
        }

        var item = _list.Items[e.Index];
        var text = _list.GetItemText(item);
        bool screen = item is Layout.ScreenSettings;
        var color = selected ? Color.White : screen ? Theme.Muted : Theme.Text;
        var font = screen ? Theme.Bold : _list.Font;
        var textRect = Rectangle.Round(new RectangleF(r.X + 12, r.Y, r.Width - 16, r.Height));
        TextRenderer.DrawText(g, text, font, textRect, color,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
