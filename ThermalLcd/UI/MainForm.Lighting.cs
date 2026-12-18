using System.Runtime.InteropServices;
using ThermalLcd.Lighting;

namespace ThermalLcd.UI;

/// <summary>RGB lighting through OpenRGB: runs alongside the screens, edited in its own window.</summary>
public sealed partial class MainForm
{
    private readonly LightingEngine _lighting = new(LightingConfig.Load());
    private LightingForm? _lightingForm;

    private void StartLighting()
    {
        // Lights follow the main screen's night mode, lock and idle dimming, and its game detection.
        _lighting.Dimmer = () => _slots[0].Engine.Brightness;
        _lighting.Gaming = () => _slots[0].Engine.GameRunning;
        _lighting.SettingsChanged += () => UiPost(RegisterSceneHotkeys);
        _lighting.Start();
        RegisterSceneHotkeys();
    }

    private void ShowLighting()
    {
        if (!Visible) ShowFromTray();
        if (_lightingForm is { IsDisposed: false })
        {
            _lightingForm.Activate();
            return;
        }
        _lightingForm = new LightingForm(_lighting) { Owner = this, Icon = Icon };
        _lightingForm.Show(this);
    }

    private void StopLighting()
    {
        UnregisterSceneHotkeys();
        _lightingForm?.Close();
        _lighting.Dispose();
    }

    // ---------- tray: scenes ----------

    private ToolStripMenuItem CreateSceneMenu()
    {
        var item = new ToolStripMenuItem("Lighting scene");
        item.DropDownItems.Add(new ToolStripMenuItem("(none yet)") { Enabled = false });
        item.DropDownOpening += (_, _) =>
        {
            item.DropDownItems.Clear();
            List<string> names;
            lock (_lighting.ConfigLock) names = _lighting.Config.Scenes.Select(s => s.Name).ToList();
            if (names.Count == 0)
                item.DropDownItems.Add(new ToolStripMenuItem("No scenes yet: save one in RGB lighting…", null, (_, _) => ShowLighting()));
            for (int i = 0; i < names.Count; i++)
            {
                var name = names[i];
                item.DropDownItems.Add(new ToolStripMenuItem(name, null, (_, _) => _lighting.ApplyScene(name))
                {
                    ShortcutKeyDisplayString = _lighting.Config.SceneHotkeys && i < 9 ? $"Ctrl+Alt+{i + 1}" : null,
                });
            }
        };
        return item;
    }

    // ---------- hotkeys: Ctrl+Alt+1…9 ----------

    private const int WmHotkey = 0x0312, HotkeyBase = 0x4C00;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModNoRepeat = 0x4000;
    private int _hotkeysRegistered;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private void RegisterSceneHotkeys()
    {
        UnregisterSceneHotkeys();
        if (!IsHandleCreated || !_lighting.Config.SceneHotkeys) return;
        for (int i = 0; i < 9; i++)
            if (RegisterHotKey(Handle, HotkeyBase + i, ModControl | ModAlt | ModNoRepeat, (uint)('1' + i)))
                _hotkeysRegistered |= 1 << i; // another program may already own some of them
    }

    private void UnregisterSceneHotkeys()
    {
        if (!IsHandleCreated) return;
        for (int i = 0; i < 9; i++)
            if ((_hotkeysRegistered & 1 << i) != 0) UnregisterHotKey(Handle, HotkeyBase + i);
        _hotkeysRegistered = 0;
    }

    /// <summary>Hotkeys belong to a window handle; it's recreated when moving between tray and taskbar.</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _hotkeysRegistered = 0;
        RegisterSceneHotkeys();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && (int)m.WParam is >= HotkeyBase and < HotkeyBase + 9)
        {
            int index = (int)m.WParam - HotkeyBase;
            string? name;
            lock (_lighting.ConfigLock) name = index < _lighting.Config.Scenes.Count ? _lighting.Config.Scenes[index].Name : null;
            if (name != null) _lighting.ApplyScene(name);
            return;
        }
        base.WndProc(ref m);
    }
}
