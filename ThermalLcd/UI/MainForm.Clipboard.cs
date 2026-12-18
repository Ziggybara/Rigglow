using System.Runtime.InteropServices;
using ThermalLcd.Layout;

namespace ThermalLcd.UI;

/// <summary>
/// Cut / copy / paste / duplicate of items via the Windows clipboard (Ctrl+X / C / V / D).
/// Items travel as layout JSON, so they can also be pasted into another copy of the app.
/// </summary>
public sealed partial class MainForm
{
    private const string ClipboardFormat = "Rigglow.Items";
    private int _pasteCount;

    private void CopySelected(bool cut = false)
    {
        var sel = SelectedElements;
        if (sel.Count == 0) return;
        string json;
        lock (_engine.ConfigLock) json = new LayoutConfig { Elements = [.. sel] }.ToJson();
        try
        {
            var data = new DataObject();
            data.SetData(ClipboardFormat, json);
            data.SetText(json);
            Clipboard.SetDataObject(data, copy: true);
        }
        catch (ExternalException ex)
        {
            _infoLabel.Text = "Couldn't use the clipboard: " + ex.Message;
            return;
        }
        _pasteCount = 0;
        if (cut)
        {
            RemoveSelected();
            _infoLabel.Text = $"Cut {Items(sel.Count)}. Ctrl+V pastes.";
        }
        else _infoLabel.Text = $"Copied {Items(sel.Count)}. Ctrl+V pastes.";
    }

    /// <summary>Paste from the clipboard: offset a little each time, or with its top-left corner at <paramref name="at"/>.</summary>
    private void Paste(PointF? at = null)
    {
        if (ReadClipboard() is not { } json) { _infoLabel.Text = "Nothing to paste: copy some items first (Ctrl+C)."; return; }
        if (Insert(json, at) is { } n) _infoLabel.Text = $"Pasted {Items(n)}.";
    }

    /// <summary>Copy and paste in one go, leaving the clipboard alone.</summary>
    private void DuplicateSelected()
    {
        var sel = SelectedElements;
        if (sel.Count == 0) return;
        string json;
        lock (_engine.ConfigLock) json = new LayoutConfig { Elements = [.. sel] }.ToJson();
        _pasteCount = 0;
        if (Insert(json, null) is { } n) _infoLabel.Text = $"Duplicated {Items(n)}.";
    }

    private static bool CanPaste()
    {
        try { return Clipboard.ContainsData(ClipboardFormat) || (Clipboard.ContainsText() && LooksLikeItems(Clipboard.GetText())); }
        catch (ExternalException) { return false; }
    }

    private static string? ReadClipboard()
    {
        try
        {
            if (Clipboard.TryGetData<string>(ClipboardFormat, out var own) && own != null) return own;
            var text = Clipboard.ContainsText() ? Clipboard.GetText() : null;
            return text != null && LooksLikeItems(text) ? text : null;
        }
        catch (ExternalException) { return null; }
    }

    private static bool LooksLikeItems(string text) =>
        text.TrimStart().StartsWith('{') && text.Contains("\"Elements\"") && text.Contains("\"$type\"");

    /// <summary>Add copies of the items in <paramref name="json"/> and select them. Returns how many, or null on bad data.</summary>
    private int? Insert(string json, PointF? at)
    {
        List<LcdElement> items;
        try { items = LayoutConfig.FromJson(json).Elements; }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
        {
            _infoLabel.Text = "The clipboard doesn't hold Rigglow items.";
            return null;
        }
        if (items.Count == 0) return null;

        int dx, dy;
        if (at is { } p)
        {
            dx = (int)p.X - items.Min(e => e.X);
            dy = (int)p.Y - items.Min(e => e.Y);
        }
        else
        {
            _pasteCount++;
            dx = dy = 20 * _pasteCount;
        }

        lock (_engine.ConfigLock)
        {
            // Copied groups become new groups, so the copy moves separately from the original.
            var used = _cfg.Elements.Select(e => e.Group).ToHashSet();
            var renamed = new Dictionary<string, string>();
            foreach (var el in items)
            {
                el.X += dx;
                el.Y += dy;
                if (el.Group.Length > 0)
                {
                    if (!renamed.TryGetValue(el.Group, out var name))
                    {
                        var stem = System.Text.RegularExpressions.Regex.Replace(el.Group, @"( copy)?( \d+)?$", "");
                        int n = 1;
                        do name = n == 1 ? $"{stem} copy" : $"{stem} copy {n}"; while (used.Contains(name) && ++n > 0);
                        used.Add(name);
                        renamed[el.Group] = name;
                    }
                    el.Group = name;
                }
                if (_engine.ForcedPage > 0) el.Page = _engine.ForcedPage; // onto the page being edited
                _cfg.Elements.Add(el);
            }
        }
        RefreshList(items);
        MarkDirty();
        return items.Count;
    }

    private static string Items(int n) => n == 1 ? "1 item" : $"{n} items";
}
