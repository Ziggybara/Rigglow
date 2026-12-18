using ThermalLcd.Layout;

namespace ThermalLcd.UI;

/// <summary>
/// Editing text right on the preview: double-click a text item (or select it and press F2), type, then
/// Enter to keep it, Shift+Enter for a new line, Esc to cancel. The screen updates while you type.
/// </summary>
public sealed partial class MainForm
{
    private TextBox? _textEditor;
    private TextElement? _editing;
    private string _editOriginal = "";
    private string? _editSnapshot;

    private void Preview_MouseDoubleClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (HitTest(ToCanvas(e.Location)) is TextElement text) BeginTextEdit(text);
    }

    /// <summary>F2: edit the selected text item.</summary>
    private void EditSelectedText()
    {
        if (SelectedElements is [TextElement text]) BeginTextEdit(text);
    }

    private void BeginTextEdit(TextElement el)
    {
        EndTextEdit(commit: true);
        _dragStart = null;
        _resize = null;
        SetSelection([el]);

        _editing = el;
        _editOriginal = el.Template;
        _editSnapshot = _snapshot;

        float scale = ImageRect() is { IsEmpty: false } r ? r.Width / _engine.CanvasSize.Width : 1;
        Font font;
        try { font = new Font(el.FontFamily, Math.Clamp(el.FontSize * scale, 9, 120), el.Bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }
        catch (ArgumentException) { font = new Font("Segoe UI", Math.Clamp(el.FontSize * scale, 9, 120), GraphicsUnit.Pixel); }

        _textEditor = new TextBox
        {
            Multiline = true,
            AcceptsReturn = true,
            WordWrap = false,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(24, 26, 34),
            ForeColor = Color.White,
            Font = font,
            TextAlign = el.Align switch
            {
                TextAlignment.Center => HorizontalAlignment.Center,
                TextAlignment.Right => HorizontalAlignment.Right,
                _ => HorizontalAlignment.Left,
            },
            Text = el.Template.Replace("\\n", Environment.NewLine),
        };
        _textEditor.TextChanged += (_, _) =>
        {
            if (_editing == null || _textEditor == null) return;
            lock (_engine.ConfigLock) _editing.Template = Encode(_textEditor.Text);
            PlaceTextEditor();
        };
        _textEditor.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && !e.Shift) { e.SuppressKeyPress = true; EndTextEdit(commit: true); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; EndTextEdit(commit: false); }
        };
        // Clicking elsewhere keeps the text (only for this box: a newer edit may have started meanwhile).
        var thisBox = _textEditor;
        _textEditor.LostFocus += (_, _) => BeginInvoke(() =>
        {
            if (_textEditor == thisBox && !thisBox.Focused) EndTextEdit(commit: true);
        });

        _preview.Controls.Add(_textEditor);
        PlaceTextEditor();
        _textEditor.Focus();
        _textEditor.SelectAll();
        _infoLabel.Text = "Editing text: Enter to finish, Shift+Enter for a new line, Esc to cancel. Placeholders like {value} work too.";
    }

    private static string Encode(string text) => text.Replace("\r\n", "\\n").Replace("\n", "\\n");

    /// <summary>Size the box to its text and keep it on the item, anchored the way the item is aligned.</summary>
    private void PlaceTextEditor()
    {
        if (_textEditor == null || _editing == null) return;
        var lines = _textEditor.Text.Split(Environment.NewLine);
        var size = lines.Select(l => TextRenderer.MeasureText(l.Length == 0 ? " " : l, _textEditor.Font))
            .Aggregate(Size.Empty, (a, b) => new Size(Math.Max(a.Width, b.Width), a.Height + b.Height));
        int w = Math.Max(80, size.Width + _textEditor.Font.Height), h = size.Height + 8;

        var anchor = CanvasToScreen(new RectangleF(_editing.X, _editing.Y, 0, 0)).Location;
        float x = _editing.Align switch
        {
            TextAlignment.Center => anchor.X - w / 2f,
            TextAlignment.Right => anchor.X - w,
            _ => anchor.X - 4,
        };
        x = Math.Clamp(x, 0, Math.Max(0, _preview.ClientSize.Width - w));
        float y = Math.Clamp(anchor.Y - 4, 0, Math.Max(0, _preview.ClientSize.Height - h));
        _textEditor.SetBounds((int)x, (int)y, w, h);
    }

    private void EndTextEdit(bool commit)
    {
        if (_textEditor is not { } box || _editing is not { } el) return;
        _textEditor = null;
        _editing = null;

        if (!commit)
            lock (_engine.ConfigLock) el.Template = _editOriginal;
        else if (el.Template != _editOriginal)
        {
            // One undo step for the whole edit, from the text as it was before.
            if (_editSnapshot != null) _snapshot = _editSnapshot;
            MarkDirty();
        }
        _preview.Controls.Remove(box);
        box.Font.Dispose();
        box.Dispose();
        _grid.Refresh();
        _list.Invalidate();
        _infoLabel.Text = "";
        _preview.Invalidate();
    }
}
