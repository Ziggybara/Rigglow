using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;
using ThermalLcd.Layout;
using ThermalLcd.Sensors;

namespace ThermalLcd.UI;

/// <summary>Undo/redo, pages, widgets (graph, gauge, album art), lock/idle hooks and start-up as admin.</summary>
public sealed partial class MainForm
{
    // ---------- undo / redo ----------

    private const int UndoLimit = 100;
    private List<string> _undo = [], _redo = []; // the active screen's (see ScreenSlot)
    private string _snapshot = "";
    private readonly ToolStripButton _undoButton = new("Undo") { ToolTipText = "Undo (Ctrl+Z)", Enabled = false };
    private readonly ToolStripButton _redoButton = new("Redo") { ToolTipText = "Redo (Ctrl+Y)", Enabled = false };

    private string TakeSnapshot()
    {
        lock (_engine.ConfigLock) return _cfg.ToJson();
    }

    private void InitUndo()
    {
        _snapshot = TakeSnapshot();
        _undoButton.Click += (_, _) => Undo();
        _redoButton.Click += (_, _) => Redo();
    }

    /// <summary>Something the user changed: save soon and remember the previous state for undo.</summary>
    private void MarkDirty()
    {
        _dirty = true;
        var now = TakeSnapshot();
        if (now == _snapshot) return;
        _undo.Add(_snapshot);
        if (_undo.Count > UndoLimit) _undo.RemoveAt(0);
        _redo.Clear();
        _snapshot = now;
        UpdateUndoButtons();
    }

    /// <summary>A change made by the app itself (e.g. a sensor re-pointed): save it, but don't make it an undo step.</summary>
    private void MarkDirtySilently()
    {
        _dirty = true;
        _snapshot = TakeSnapshot();
    }

    private void Undo() => Step(_undo, _redo, "Undone");
    private void Redo() => Step(_redo, _undo, "Redone");

    private void Step(List<string> from, List<string> to, string verb)
    {
        if (from.Count == 0) return;
        to.Add(_snapshot);
        _snapshot = from[^1];
        from.RemoveAt(from.Count - 1);
        RestoreSnapshot(_snapshot);
        UpdateUndoButtons();
        _infoLabel.Text = $"{verb}. ({_undo.Count} undo / {_redo.Count} redo steps)";
    }

    private void RestoreSnapshot(string json)
    {
        LayoutConfig restored;
        try { restored = LayoutConfig.FromJson(json); }
        catch (Exception ex) { _infoLabel.Text = "Undo failed: " + ex.Message; return; }

        // Keep the selection on the same rows.
        List<int> selected;
        lock (_engine.ConfigLock)
        {
            selected = SelectedElements.Select(e => _cfg.Elements.IndexOf(e)).Where(i => i >= 0).ToList();
            _cfg.Screen = restored.Screen;
            _cfg.Elements = restored.Elements;
        }
        var reselect = selected.Where(i => i < _cfg.Elements.Count).Select(i => (object)_cfg.Elements[i]).ToList();
        RefreshList(reselect.Count > 0 ? reselect : null);
        ConfigureServices();
        _dirty = true;
    }

    private void UpdateUndoButtons()
    {
        _undoButton.Enabled = _undo.Count > 0;
        _redoButton.Enabled = _redo.Count > 0;
    }

    // ---------- pages ----------

    private readonly ToolStripComboBox _pageCombo = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 150,
        ToolTipText = "Which page to edit. Auto = what the screen shows (cycling / game page). New items go on the page picked here.",
    };
    private readonly ToolStripStatusLabel _pageLabel = new();
    private bool _fillingPages;

    private void InitPages()
    {
        FillPageCombo();
        _pageCombo.DropDown += (_, _) => FillPageCombo();
        _pageCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_fillingPages || _pageCombo.SelectedItem is not PageChoice c) return;
            _engine.ForcedPage = c.Page;
            _infoLabel.Text = c.Page == 0
                ? "Auto: the screen cycles pages (Screen › Pages). New items show on every page."
                : $"Editing page {c.Page}: the screen stays on it while picked here, and new items go on it.";
        };
    }

    private sealed record PageChoice(int Page, string Label)
    {
        public override string ToString() => Label;
    }

    private void FillPageCombo()
    {
        _fillingPages = true;
        int current = _engine.ForcedPage;
        int[] used;
        lock (_engine.ConfigLock) used = _cfg.Elements.Select(e => e.Page).Where(p => p > 0).Distinct().Order().ToArray();
        int next = used.Length == 0 ? 1 : used.Max() + 1;
        _pageCombo.Items.Clear();
        _pageCombo.Items.Add(new PageChoice(0, "Page: Auto"));
        foreach (var p in used) _pageCombo.Items.Add(new PageChoice(p, $"Page {p}"));
        if (!used.Contains(current) && current > 0) _pageCombo.Items.Add(new PageChoice(current, $"Page {current} (empty)"));
        if (current != next) _pageCombo.Items.Add(new PageChoice(next, $"Page {next} (new)"));
        _pageCombo.SelectedItem = _pageCombo.Items.Cast<PageChoice>().First(c => c.Page == current);
        _fillingPages = false;
    }

    private void ResetPageToAuto()
    {
        _engine.ForcedPage = 0;
        // While the app is being shut down the dropdown's window can already be gone, and adding to it throws
        // (WinForms reports that as "too many items"). The screen has already gone back to cycling, which is what matters.
        var combo = _pageCombo.ComboBox;
        if (IsDisposed || Disposing || combo == null || combo.IsDisposed || combo.Disposing) return;
        try { FillPageCombo(); }
        catch (Exception ex) when (ex is OutOfMemoryException or ObjectDisposedException or InvalidOperationException)
        {
            _fillingPages = false;
        }
    }

    /// <summary>Status bar: which page is up, and whether night mode or blanking is active.</summary>
    private void UpdatePageStatus()
    {
        var parts = new List<string>();
        if (_engine.Pages.Length > 0)
            parts.Add($"Page {_engine.CurrentPage}" + (_engine.ForcedPage > 0 ? " (picked)" : _engine.GameRunning && _cfg.Screen.GamePage > 0 ? " (game)" : ""));
        if (_engine.Dimming.Length > 0) parts.Add(_engine.Dimming);
        _pageLabel.Text = string.Join("  ·  ", parts);
    }

    // ---------- widgets ----------

    private ToolStripItem[] CreateWidgetItems(Action<Action> place) =>
    [
        new ToolStripMenuItem("Graph…", null, (_, _) => place(AddGraph)) { ToolTipText = "History of a sensor (load, temperature, network…)" },
        new ToolStripMenuItem("Gauge…", null, (_, _) => place(AddGauge)) { ToolTipText = "Bar, arc or ring showing a sensor value" },
        new ToolStripMenuItem("Album art", null, (_, _) => place(AddAlbumArt)) { ToolTipText = "Cover of whatever is playing (Spotify, browser…)" },
        new ToolStripMenuItem("Audio visualizer", null, (_, _) => place(() => AddElement(new VisualizerElement { Name = "Audio visualizer", X = 20, Y = 20 })))
            { ToolTipText = "Bars that move to whatever the PC is playing" },
        new ToolStripMenuItem("Weather forecast", null, (_, _) => place(() => AddElement(new ForecastElement { Name = "Weather forecast", X = 20, Y = 20 })))
            { ToolTipText = "Coming days with icons (set Screen › Weather location)" },
    ];

    private void AddGraph()
    {
        using var dlg = new SensorPickerForm();
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Selected is not { } r) return;
        bool percent = r.Unit == "%";
        AddElement(new GraphElement
        {
            Name = r.Name + " graph",
            Title = r.Name,
            SensorId = r.Id,
            AutoRange = !percent,
            Min = 0,
            Max = percent ? 100 : 1,
            Width = 360,
            Height = 110,
            X = 20,
            Y = 20,
        });
    }

    private void AddGauge()
    {
        using var dlg = new SensorPickerForm();
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Selected is not { } r) return;
        float max = r.Unit == "%" ? 100
            : r.Type == SensorType.Temperature ? 100
            : Math.Max(1, (float)Math.Ceiling((r.Max ?? r.Value ?? 100) * 1.2f));
        AddElement(new GaugeElement
        {
            Name = r.Name + " gauge",
            SensorId = r.Id,
            Max = max,
            Decimals = r.Type is SensorType.Voltage or SensorType.Throughput ? 1 : 0,
            X = 20,
            Y = 20,
        });
    }

    private void AddAlbumArt() => AddElement(new AlbumArtElement { Name = "Album art", X = 20, Y = 20 });

    // ---------- data sources (ping, weather, media) ----------

    private void ConfigureServices()
    {
        // Shared by all screens: the screen being edited wins, otherwise the first screen that sets it.
        var all = new[] { _cfg.Screen }.Concat(_slots.Select(x => x.Cfg.Screen)).ToList();
        var ping = all.Select(x => x.PingHost).FirstOrDefault(h => !string.IsNullOrWhiteSpace(h)) ?? "";
        var weather = all.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.WeatherLocation)) ?? _cfg.Screen;
        PingService.Configure(ping);
        WeatherService.Configure(weather.WeatherLocation, weather.WeatherFahrenheit);
        MediaService.Start();
    }

    // ---------- lock screen ----------

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        foreach (var slot in _slots)
        {
            if (e.Reason == SessionSwitchReason.SessionLock) slot.Engine.SessionLocked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock) slot.Engine.SessionLocked = false;
        }
    }

    // ---------- start with Windows (as admin when possible) ----------

    private const string StartupTaskName = "ThermalLcd";

    private static bool HasRunKey()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("ThermalLcd") is string;
    }

    private static int Schtasks(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return p.ExitCode;
        }
        catch { return -1; }
    }

    private static bool HasStartupTask() => Schtasks($"/Query /TN \"{StartupTaskName}\"") == 0;

    private static bool StartsWithWindows() => HasRunKey() || HasStartupTask();

    /// <summary>
    /// A logon task that runs with highest privileges, so CPU sensors work without a UAC prompt at every boot.
    /// Needs admin to create. No time limit, and it runs on battery too (schtasks' defaults would stop it after 3 days).
    /// </summary>
    private static bool CreateStartupTask(out string error)
    {
        var user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
        var exe = SecurityElement.Escape(Environment.ProcessPath!);
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>ThermalLcd: drives the Thermalright screen.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId><Delay>PT10S</Delay></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author"><Exec><Command>{exe}</Command><Arguments>--tray</Arguments></Exec></Actions>
            </Task>
            """;
        var file = Path.Combine(Path.GetTempPath(), "ThermalLcd-task.xml");
        try
        {
            File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
            int code = Schtasks($"/Create /TN \"{StartupTaskName}\" /XML \"{file}\" /F");
            error = code == 0 ? "" : $"schtasks failed ({code})";
            return code == 0;
        }
        catch (Exception ex) { error = ex.Message; return false; }
        finally { try { File.Delete(file); } catch { /* temp file */ } }
    }

    /// <summary>
    /// --install-startup (run elevated): create the admin logon task for this exe and drop the plain Run-key entry.
    /// Returns a process exit code.
    /// </summary>
    internal static int InstallStartupFromCommandLine()
    {
        if (!IsAdministrator())
        {
            MessageBox.Show("Run this as administrator to create the start-up task.", "Rigglow");
            return 2;
        }
        if (!CreateStartupTask(out var error))
        {
            MessageBox.Show("Couldn't create the start-up task: " + error, "Rigglow", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey)) key.DeleteValue("ThermalLcd", throwOnMissingValue: false);
        return 0;
    }

    private void SetStartWithWindows(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (!enable)
            {
                key.DeleteValue("ThermalLcd", throwOnMissingValue: false);
                if (HasStartupTask() && Schtasks($"/Delete /TN \"{StartupTaskName}\" /F") != 0)
                    MessageBox.Show(this, "The start-up task runs as admin, so removing it needs admin too: use Restart as admin, then untick this again.", "Start with Windows");
                return;
            }

            if (IsAdministrator())
            {
                if (CreateStartupTask(out var error))
                {
                    key.DeleteValue("ThermalLcd", throwOnMissingValue: false);
                    _infoLabel.Text = "Rigglow will start with Windows as admin (no prompt), so CPU sensors work after a reboot.";
                    return;
                }
                _infoLabel.Text = "Couldn't create the admin start-up task (" + error + "); starting without admin instead.";
            }
            else
                _infoLabel.Text = "Rigglow will start with Windows without admin. To start as admin (CPU temperature), Restart as admin and tick this again.";
            key.SetValue("ThermalLcd", $"\"{Environment.ProcessPath}\" --tray");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Start with Windows"); }
    }

    /// <summary>
    /// Keep the start-up entry pointing at this exe (the build folder moves between versions), and upgrade a plain
    /// entry to the admin task when we're running as admin.
    /// </summary>
    private void RefreshStartupEntry()
    {
        try
        {
            if (HasRunKey())
            {
                if (IsAdministrator() && CreateStartupTask(out _))
                {
                    using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                    key.DeleteValue("ThermalLcd", throwOnMissingValue: false);
                }
                else
                {
                    using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                    key.SetValue("ThermalLcd", $"\"{Environment.ProcessPath}\" --tray");
                }
            }
            else if (IsAdministrator() && HasStartupTask())
                CreateStartupTask(out _); // re-point at this exe
        }
        catch { /* best effort */ }
    }
}
