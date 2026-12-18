using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using ThermalLcd.Sensors;

namespace ThermalLcd.Lighting;

/// <summary>
/// Runs the RGB lighting: starts OpenRGB as a hidden SDK server if none is running, connects to it, and sends each
/// controlled zone its colours (only when they change). Zones set to "Leave alone" and ignored devices are never touched.
/// </summary>
public sealed class LightingEngine : IDisposable
{
    public LightingConfig Config { get; }
    public object ConfigLock { get; } = new();

    /// <summary>Screen brightness to follow (night mode, lock, idle): 1 = normal, 0 = off.</summary>
    public Func<float>? Dimmer { get; set; }

    public event Action? DevicesChanged;
    public event Action<string>? StatusChanged;

    public string Status { get; private set; } = "Not started";
    public IReadOnlyList<RgbDevice> Devices { get; private set; } = [];

    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private Process? _openRgb;   // only when ThermalLcd started it
    private OpenRgbClient? _client;
    private volatile bool _refresh;
    private volatile bool _wake;

    // What each zone shows now, for the preview, and what was last sent.
    private readonly Dictionary<(int Dev, int Zone), Color[]> _shown = [];
    private readonly Dictionary<(int Dev, int Zone, int Fan), EffectState> _state = [];
    private readonly HashSet<int> _custom = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public static string ConfigDir { get; } =
        SettingsFiles.PathOf("openrgb");

    public LightingEngine(LightingConfig config)
    {
        Config = config;
        MigrateKrakenZones();
        Device.KrakenService.Instance.RgbChanged += OnKrakenRgbChanged;
    }

    // ---------- the NZXT Kraken ----------
    // ThermalLcd drives the Kraken's RGB itself, over the connection it already has for cooling and the screen:
    // OpenRGB talking to the same device at the same time froze the ring and never found the fans.

    /// <summary>Device index of the Kraken (OpenRGB's indexes are small).</summary>
    public const int KrakenIndex = 1000;
    public const string KrakenName = "NZXT Kraken";
    private const string OpenRgbKrakenName = "NZXT Kraken 2024 ELITE Series RGB";

    private void OnKrakenRgbChanged()
    {
        _refresh = true;
        _wake = true;
        lock (_krakenHw) _krakenHw.Clear(); // reconnected: built-in effects have to be sent again
    }

    /// <summary>The built-in effect each Kraken channel was last told to run (its settings), so it's only sent on change.</summary>
    private readonly Dictionary<int, string> _krakenHw = [];

    private static string KrakenZoneName(int channel) => channel switch { 0 => "Pump ring", 1 => "Fans", _ => $"RGB channel {channel + 1}" };

    private RgbDevice? KrakenDevice()
    {
        var leds = Device.KrakenService.Instance.RgbChannelLeds;
        if (leds.Count == 0 || Config.Ignores(KrakenName)) return null;
        var zones = leds.Select((n, i) => new RgbZone(i, KrakenZoneName(i), n, n, n)).Where(z => z.LedsCount > 0).ToList();
        return zones.Count == 0 ? null : new RgbDevice(KrakenIndex, KrakenName, ["Direct"], 0, zones);
    }

    /// <summary>Settings made when OpenRGB drove the Kraken carry over to its own zones.</summary>
    private void MigrateKrakenZones()
    {
        static string Zone(string z) => z switch { "Hue 2 Channel 1" => "Pump ring", "Hue 2 Channel 2" => "Fans", _ => z };
        bool changed = false;
        lock (ConfigLock)
        {
            foreach (var z in Config.Zones.Concat(Config.Scenes.SelectMany(s => s.Zones)).Where(z => z.Device == OpenRgbKrakenName))
            {
                z.Device = KrakenName; z.Zone = Zone(z.Zone); changed = true;
            }
            foreach (var r in Config.Groups.SelectMany(g => g.Zones).Where(r => r.Device == OpenRgbKrakenName))
            {
                r.Device = KrakenName; r.Zone = Zone(r.Zone); changed = true;
            }
        }
        if (changed) Save();
    }

    /// <summary>What ThermalLcd's OpenRGB was started with; a different value means it has to start again.</summary>
    private string OpenRgbSetup => Config.IgnoreDevices + "|native-kraken";

    public void Start()
    {
        _loop ??= Task.Run(() => RunAsync(_cts.Token));
        _krakenLoop ??= new Thread(KrakenLoop) { IsBackground = true, Name = "Kraken lighting", Priority = ThreadPriority.AboveNormal };
        if (!_krakenLoop.IsAlive) _krakenLoop.Start();
    }

    private Thread? _krakenLoop;
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);

    /// <summary>
    /// The Kraken's frames, on a steady clock at the "updates per second" setting. Tied to the OpenRGB loop, whose pace varies with how fast
    /// the motherboard answers, the Kraken got frames at uneven moments and effects moved in jerks.
    /// </summary>
    private void KrakenLoop()
    {
        timeBeginPeriod(1); // sleeps accurate to 1 ms instead of Windows' default 15.6
        long next = _clock.ElapsedMilliseconds;
        while (!_cts.IsCancellationRequested)
        {
            int FrameMs = 1000 / Math.Clamp(Config.Fps, 5, 60); // the "updates per second" setting
            next += FrameMs;
            long wait = next - _clock.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep((int)wait);
            else if (wait < -FrameMs) next = _clock.ElapsedMilliseconds; // fell behind (sleep, debugger): start again
            try
            {
                if (Config.Enabled && Devices.Any(d => d.Index == KrakenIndex)) DrawFrame(null, kraken: true);
            }
            catch { /* the next frame tries again */ }
        }
    }

    /// <summary>The lighting window is open: connect even if no zone is set up yet, so devices can be listed.</summary>
    public bool EditorOpen
    {
        get => _editorOpen;
        set { _editorOpen = value; _wake = true; }
    }
    private volatile bool _editorOpen;

    /// <summary>OpenRGB only runs while something is set up (or being set up).</summary>
    private bool Needed
    {
        get
        {
            if (_editorOpen) return true;
            lock (ConfigLock) return Config.Zones.Any(z => z.Effect != LightEffect.None);
        }
    }

    /// <summary>Settings changed (e.g. enabled, ignore list): reconnect and reapply.</summary>
    public void Restart()
    {
        _refresh = true;
        _wake = true;
        lock (_shown) _shown.Clear();
        _custom.Clear();
        _client?.Dispose();
    }

    /// <summary>Colours a zone is showing right now (for the editor's preview), or null.</summary>
    public Color[]? Shown(int device, int zone)
    {
        lock (_shown) return _shown.TryGetValue((device, zone), out var c) ? (Color[])c.Clone() : null;
    }

    public void Save()
    {
        lock (ConfigLock)
            try { Config.Save(); } catch { /* next change saves again */ }
    }

    private void SetStatus(string s)
    {
        if (s == Status) return;
        Status = s;
        StatusChanged?.Invoke(s);
    }

    // ---------- connection ----------

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!Config.Enabled || !Needed)
                {
                    SetStatus(Config.Enabled ? "Not in use (no zones set up)" : "Lighting is off");
                    StopOwnOpenRgb();
                    await WaitAsync(1000, ct);
                    continue;
                }
                // The devices OpenRGB opens are fixed when it starts: if the ignore list changed since, start it again.
                if (OurOpenRgb() is { } ours)
                {
                    bool stale = ours.Ignore != OpenRgbSetup;
                    ours.Process.Dispose();
                    if (stale)
                    {
                        SetStatus("Restarting OpenRGB…");
                        StopOwnOpenRgb();
                        await Task.Delay(1000, ct);
                    }
                }
                using var client = await ConnectAsync(ct);
                _resizeAsked.Clear();
                _client = client;
                client.DevicesChanged += () => _refresh = true;
                _refresh = true;
                await DriveAsync(client, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                SetStatus("OpenRGB: " + ex.Message);
                Devices = [];
                DevicesChanged?.Invoke();
            }
            finally
            {
                _client = null;
                _custom.Clear();
            }
            await WaitAsync(3000, ct);
        }
    }

    private async Task WaitAsync(int ms, CancellationToken ct)
    {
        _wake = false;
        for (int waited = 0; waited < ms && !_wake; waited += 100) await Task.Delay(100, ct);
    }

    private async Task<OpenRgbClient> ConnectAsync(CancellationToken ct)
    {
        try { return await OpenRgbClient.ConnectAsync("127.0.0.1", Config.Port, ct); }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            if (!Config.StartOpenRgb) throw new IOException($"no OpenRGB server on port {Config.Port} (start OpenRGB with its SDK server on)");
        }

        if (_openRgb is not { HasExited: false }) LaunchOpenRgb();
        SetStatus("Starting OpenRGB…");
        // It opens the server port straight away and detects devices afterwards (DEVICE_LIST_UPDATED tells us when).
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(500, ct);
            if (_openRgb is { HasExited: true }) throw new IOException($"OpenRGB closed straight away (exit code {_openRgb.ExitCode})");
            try { return await OpenRgbClient.ConnectAsync("127.0.0.1", Config.Port, ct); }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { }
        }
        throw new IOException("OpenRGB started but its server didn't open");
    }

    private void LaunchOpenRgb()
    {
        var exe = Config.OpenRgbPath.Length > 0 ? Config.OpenRgbPath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenRGB", "OpenRGB.exe");
        if (!File.Exists(exe)) throw new IOException($"OpenRGB not found at {exe}");
        PrepareConfig();

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        foreach (var a in new[] { "--server", "--server-port", Config.Port.ToString(), "--noautoconnect", "--config", ConfigDir })
            psi.ArgumentList.Add(a);
        _openRgb = Process.Start(psi) ?? throw new IOException("OpenRGB didn't start");
        // Remember it (and what it was told to ignore) so a later run of ThermalLcd can recognise it as its own.
        try { File.WriteAllText(PidFile, $"{_openRgb.Id}|{_openRgb.StartTime.Ticks}|{OpenRgbSetup}"); } catch { /* only a note */ }
    }

    private static string PidFile => Path.Combine(ConfigDir, "openrgb.pid");

    /// <summary>The OpenRGB that ThermalLcd started (in this run or an earlier one), if it's still running.</summary>
    private static (Process Process, string Ignore)? OurOpenRgb()
    {
        try
        {
            var parts = File.ReadAllText(PidFile).Split('|', 3);
            var p = Process.GetProcessById(int.Parse(parts[0]));
            if (p.ProcessName.Equals("OpenRGB", StringComparison.OrdinalIgnoreCase) && p.StartTime.Ticks == long.Parse(parts[1]))
                return (p, parts[2]);
            p.Dispose();
        }
        catch { /* no note, or that process is gone */ }
        return null;
    }

    /// <summary>
    /// ThermalLcd's OpenRGB keeps its settings apart from the user's own OpenRGB: a copy of them, with detectors for
    /// ignored devices switched off so that OpenRGB never even opens those.
    /// </summary>
    private void PrepareConfig()
    {
        Directory.CreateDirectory(ConfigDir);
        var mine = Path.Combine(ConfigDir, "OpenRGB.json");
        var theirs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenRGB");
        if (!File.Exists(mine) && Directory.Exists(theirs))
            foreach (var f in Directory.EnumerateFiles(theirs).Where(f => f.EndsWith(".json") || f.EndsWith(".ors")))
                File.Copy(f, Path.Combine(ConfigDir, Path.GetFileName(f)), overwrite: false);

        JsonObject root;
        try { root = File.Exists(mine) ? JsonNode.Parse(File.ReadAllText(mine)) as JsonObject ?? [] : []; }
        catch { root = []; }
        if (root["Detectors"] is not JsonObject detectorsRoot) root["Detectors"] = detectorsRoot = [];
        if (detectorsRoot["detectors"] is not JsonObject detectors) detectorsRoot["detectors"] = detectors = [];

        // Known names; OpenRGB adds the rest itself on first run, then this runs again on the next start.
        string[] known = ["NZXT Kraken 2024 ELITE Series RGB", "NZXT Kraken X3 Series", "NZXT Kraken X3 Series RGB", "NZXT Kraken X2", "NZXT Kraken M2"];
        foreach (var name in known) detectors.TryAdd(name, true);
        foreach (var name in detectors.Select(p => p.Key).ToList())
            detectors[name] = !Config.Ignores(name) && name != OpenRgbKrakenName;

        // Its own server should not try to connect to another OpenRGB, and nothing should auto-apply a profile.
        File.WriteAllText(mine, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Close the OpenRGB that ThermalLcd started (never one the user runs themselves).</summary>
    private void StopOwnOpenRgb()
    {
        var p = _openRgb ?? OurOpenRgb()?.Process;
        _openRgb = null;
        if (p == null) return;
        try { if (!p.HasExited) { p.Kill(); p.WaitForExit(3000); } } catch { /* already gone */ }
        p.Dispose();
    }

    // ---------- drawing ----------

    private async Task DriveAsync(OpenRgbClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !client.Closed && Config.Enabled && Needed)
        {
            if (_refresh)
            {
                _refresh = false;
                var all = await client.DevicesAsync(ct);
                var list = all.Where(d => !Config.Ignores(d.Name) && d.Name != OpenRgbKrakenName).ToList();
                if (KrakenDevice() is { } kraken) list.Add(kraken);
                Devices = list;
                _custom.Clear();
                lock (_shown) _shown.Clear();
                SetStatus(Devices.Count == 0 ? "Looking for devices…" : "Connected: " + string.Join(", ", Devices.Select(d => d.Name)));
                DevicesChanged?.Invoke();
            }

            long start = _clock.ElapsedMilliseconds;
            // Right after boot OpenRGB is still detecting when we connect and may not announce when it's done:
            // keep asking until devices show up.
            if (Devices.Count == 0 && start - _lastList > 2000) { _lastList = start; _refresh = true; }
            if (ResizeZones(client)) continue;
            // OpenRGB applies colours in order and answers requests in the same queue: waiting for an answer after
            // each frame keeps us at the speed the controller really manages (about 15 updates a second on a Gigabyte
            // board with three headers) instead of piling up a backlog that makes changes show up late.
            if (DrawFrame(client)) await client.CountAsync(ct);

            int frameMs = 1000 / Math.Clamp(Config.Fps, 5, 60);
            int wait = frameMs - (int)(_clock.ElapsedMilliseconds - start);
            if (wait > 0) await Task.Delay(wait, ct);
        }
        if (!Config.Enabled) SetStatus("Lighting is off");
    }

    /// <summary>Apply LED counts set for addressable headers. True if anything changed (the device list is re-read).</summary>
    private readonly HashSet<(string Device, string Zone, int Size)> _resizeAsked = [];

    private bool ResizeZones(OpenRgbClient client)
    {
        bool changed = false;
        foreach (var d in Devices)
            foreach (var z in d.Zones.Where(z => z.Resizable))
            {
                int want;
                lock (ConfigLock)
                {
                    var rule = Config.Find(d.Name, z.Name);
                    if (rule == null || rule.Effect == LightEffect.None) continue;
                    // NZXT controllers detect what's plugged into each channel themselves, and resizing one makes
                    // OpenRGB add zones to the device over and over (gigabytes of memory): never resize those.
                    if (d.Name.Contains("NZXT", StringComparison.OrdinalIgnoreCase)) continue;
                    // Auto: OpenRGB can't tell how many LEDs are plugged into a header, and 0 shows nothing.
                    // Sending more than are there is harmless (the extra data runs off the end of the strip).
                    want = rule.LedCount > 0 ? rule.LedCount : z.LedsCount > 0 ? z.LedsCount : ZoneLighting.AutoLeds;
                }
                want = Math.Clamp(want, z.LedsMin, z.LedsMax);
                if (want == z.LedsCount) continue;
                // Ask once per size: if a controller doesn't take the new size, asking again on every frame would
                // flood OpenRGB and the editor with device-list reloads.
                if (!_resizeAsked.Add((d.Name, z.Name, want))) continue;
                client.ResizeZone(d.Index, z.Index, want);
                changed = true;
            }
        if (changed) _refresh = true;
        return changed;
    }

    // ---------- scenes, game mode, schedule ----------

    /// <summary>True while a game runs (from the screen's game detection).</summary>
    public Func<bool>? Gaming { get; set; }

    /// <summary>The zones were replaced (a scene was applied): the editor reloads.</summary>
    public event Action? ZonesReplaced;

    /// <summary>Scenes, hotkeys or automation changed (the main window re-registers hotkeys).</summary>
    public event Action? SettingsChanged;
    public void NotifySettingsChanged() => SettingsChanged?.Invoke();

    /// <summary>What's showing instead of the normal look right now ("" = normal), for the status line.</summary>
    public string Override { get; private set; } = "";

    public void ApplyScene(string name)
    {
        lock (ConfigLock)
        {
            var scene = Config.FindScene(name);
            if (scene == null) return;
            Config.Zones = LightingConfig.CloneZones(scene.Zones);
        }
        lock (_shown) _shown.Clear();
        Save();
        _refresh = true; // LED counts may differ
        ZonesReplaced?.Invoke();
    }

    /// <summary>Save the current look as a scene (replacing one with the same name).</summary>
    public void SaveScene(string name)
    {
        lock (ConfigLock)
        {
            var scene = Config.FindScene(name);
            if (scene == null) Config.Scenes.Add(scene = new LightingScene { Name = name });
            scene.Zones = LightingConfig.CloneZones(Config.Zones);
        }
        Save();
    }

    private string _lastScheduleKey = "";

    /// <summary>At each scheduled time, switch to that entry's scene (once; changes made afterwards stay).</summary>
    private void RunSchedule()
    {
        ScheduleEntry? due = null;
        DateTime dueAt = default;
        lock (ConfigLock)
        {
            var now = DateTime.Now;
            foreach (var e in Config.Schedule)
            {
                if (!TimeOnly.TryParse(e.Time, out var at) || Config.FindScene(e.Scene) == null) continue;
                var when = now.Date + at.ToTimeSpan();
                if (when > now) when = when.AddDays(-1); // most recent occurrence
                if (due == null || when > dueAt) { due = e; dueAt = when; }
            }
        }
        if (due == null) return;
        var key = $"{dueAt:yyyyMMddHHmm}|{due.Scene}";
        if (key == _lastScheduleKey) return;
        bool first = _lastScheduleKey.Length == 0;
        _lastScheduleKey = key;
        // On start-up only catch up if the switch was recent; otherwise keep what was set by hand.
        if (first && DateTime.Now - dueAt > TimeSpan.FromMinutes(2)) return;
        ApplyScene(due.Scene);
    }

    /// <summary>The rules to draw now: the game scene while gaming, otherwise the normal look.</summary>
    private List<ZoneLighting> ActiveRules()
    {
        lock (ConfigLock)
        {
            if (Config.GameScene.Length > 0 && Gaming?.Invoke() == true && Config.FindScene(Config.GameScene) is { } game)
            {
                Override = $"Game scene: {game.Name}";
                return LightingConfig.CloneZones(game.Zones);
            }
            Override = "";
            return LightingConfig.CloneZones(Config.Zones);
        }
    }

    // ---------- alerts and notifications ----------

    /// <summary>The alert showing right now, if any (for the editor).</summary>
    public AlertRule? ActiveAlert { get; private set; }

    private AlertRule? CheckAlerts()
    {
        lock (ConfigLock)
            foreach (var a in Config.Alerts.Where(a => a.Enabled))
            {
                var reading = a.SensorId.Length > 0 ? Sensors.SensorService.Instance.TryGet(a.SensorId) : Sensors.SensorService.Instance.FindAuto("cpu-temp");
                if (reading?.Value is float v && v >= a.Above) return a;
            }
        return null;
    }

    private static Color AlertColor(AlertRule a, float t) => a.Style switch
    {
        AlertStyle.Flash => (t * 4 % 2) < 1 ? a.Color : Color.Black,
        AlertStyle.Pulse => Effects.Scale(a.Color, 0.15f + 0.85f * (0.5f - 0.5f * MathF.Cos(t * MathF.PI * 2))),
        _ => a.Color,
    };

    private readonly NotificationWatcher _notifications = new();
    public string NotificationStatus => _notifications.Status;

    /// <summary>0..1: how strongly a notification pulse shows now (three quick pulses after each notification).</summary>
    private float NotificationPulse()
    {
        bool on;
        lock (ConfigLock) on = Config.NotificationPulse;
        _notifications.Enabled = on;
        if (!on) return 0;
        double since = (DateTime.UtcNow - _notifications.LastArrived).TotalSeconds;
        if (since < 0 || since > 1.8) return 0;
        return 0.5f - 0.5f * MathF.Cos((float)since * MathF.PI * 2 / 0.6f);
    }

    /// <summary>Show a test notification pulse (the editor's "Try it").</summary>
    public void TestNotification() => _notifications.Simulate();

    // ---------- drawing ----------

    private long _lastScheduleCheck, _lastList;

    /// <summary>
    /// Render every controlled zone and send what changed. True if anything was sent to OpenRGB.
    /// With <paramref name="kraken"/>, only the Kraken's zones (it has its own steady clock); otherwise everything else.
    /// </summary>
    private bool DrawFrame(OpenRgbClient? client, bool kraken = false)
    {
        float t = _clock.ElapsedMilliseconds / 1000f;
        float dim = Config.FollowScreenDimming ? Math.Clamp(Dimmer?.Invoke() ?? 1, 0, 1) : 1;

        if (!kraken && _clock.ElapsedMilliseconds - _lastScheduleCheck > 1000)
        {
            _lastScheduleCheck = _clock.ElapsedMilliseconds;
            RunSchedule();
            ActiveAlert = CheckAlerts();
        }
        var rules = ActiveRules();
        if (!kraken)
        {
            ColorSources.ScreenWanted = rules.Any(r => r.Effect == LightEffect.ScreenMatch);
            var beatRule = rules.FirstOrDefault(r => r.Effect == LightEffect.Beat);
            if (beatRule != null) ColorSources.UpdateBeat(beatRule.Sensitivity);
        }
        var alert = ActiveAlert;
        float pulse = NotificationPulse();
        Color pulseColor;
        lock (ConfigLock) pulseColor = Config.NotificationColor;
        bool sent = false;

        foreach (var d in Devices)
            foreach (var z in d.Zones)
            {
                if (z.LedsCount <= 0 || (d.Index == KrakenIndex) != kraken) continue;
                var rule = rules.FirstOrDefault(r => r.Device == d.Name && r.Zone == z.Name);
                bool controlled = rule != null && rule.Effect != LightEffect.None;
                // Alerts and notifications light every zone that ThermalLcd controls.
                if (!controlled) continue;
                if (!kraken && _custom.Add(d.Index)) client!.SetCustomMode(d.Index);

                Color[] colors;
                if (alert != null)
                {
                    colors = new Color[z.LedsCount];
                    Array.Fill(colors, AlertColor(alert, t));
                }
                else
                {
                    colors = Effects.RenderZone(rule!, z.LedsCount, t, fan => State(d.Index, z.Index, fan));
                    if (rule!.Reverse) Array.Reverse(colors);
                    float k = Math.Clamp(rule.Brightness, 0, 100) / 100f;
                    for (int i = 0; i < colors.Length; i++) colors[i] = Effects.Scale(colors[i], k);
                    if (pulse > 0)
                        for (int i = 0; i < colors.Length; i++) colors[i] = Effects.Lerp(colors[i], pulseColor, pulse);
                }
                if (dim < 1)
                    for (int i = 0; i < colors.Length; i++) colors[i] = Effects.Scale(colors[i], dim);

                // A Kraken built-in effect: the Kraken animates it itself, so it's sent once (again when a setting changes).
                // The look-alike drawn above only feeds the editor's preview.
                if (kraken)
                {
                    if (alert == null && pulse <= 0 && rule!.Effect >= LightEffect.KrakenSpectrum)
                    {
                        lock (_shown) _shown[(d.Index, z.Index)] = colors;
                        float k = Math.Clamp(rule.Brightness, 0, 100) / 100f * dim;
                        int level = Effects.KrakenSpeedLevel(rule.Speed);
                        string sig = $"{rule.Effect}|{rule.Color.ToArgb()}|{rule.Color2.ToArgb()}|{level}|{rule.Reverse}|{k:0.0}";
                        bool changed;
                        lock (_krakenHw) { changed = !_krakenHw.TryGetValue(z.Index, out var was) || was != sig; _krakenHw[z.Index] = sig; }
                        if (changed)
                        {
                            Color[] pick = rule.Effect == LightEffect.KrakenAlternating || rule.Color2 != rule.Color ? [rule.Color, rule.Color2] : [rule.Color];
                            Device.KrakenService.Instance.SetEffect(z.Index, rule.Effect, level, rule.Reverse, pick.Select(c => Effects.Scale(c, k)).ToArray());
                        }
                        continue;
                    }
                    bool wasHw;
                    lock (_krakenHw) wasHw = _krakenHw.Remove(z.Index);
                    if (wasHw) lock (_shown) _shown.Remove((d.Index, z.Index)); // back to streamed colours: send the next frame
                }

                var key = (d.Index, z.Index);
                bool same;
                lock (_shown)
                {
                    same = _shown.TryGetValue(key, out var old) && old.AsSpan().SequenceEqual(colors);
                    _shown[key] = colors;
                }
                if (same) continue;
                if (kraken) Device.KrakenService.Instance.SetLeds(z.Index, colors);
                else { client!.UpdateZoneLeds(d.Index, z.Index, colors); sent = true; }
            }
        return sent;
    }

    private EffectState State(int dev, int zone, int fan)
    {
        var key = (dev, zone, fan);
        lock (_state)
        {
            if (!_state.TryGetValue(key, out var s)) _state[key] = s = new EffectState();
            return s;
        }
    }

    public void Dispose()
    {
        Device.KrakenService.Instance.RgbChanged -= OnKrakenRgbChanged;
        _cts.Cancel();
        try { _loop?.Wait(1000); } catch { /* cancelled */ }
        _client?.Dispose();
        StopOwnOpenRgb();
        _cts.Dispose();
    }
}
