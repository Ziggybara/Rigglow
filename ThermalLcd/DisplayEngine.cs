using System.Diagnostics;
using ThermalLcd.Device;
using ThermalLcd.Layout;
using ThermalLcd.Rendering;

namespace ThermalLcd;

/// <summary>
/// Background loop: keeps the LCD connected, renders the layout at the configured FPS,
/// raises a preview of every frame and streams it to the screen.
/// All reads of the layout happen under <see cref="ConfigLock"/>; the UI takes the same lock when it mutates the layout.
/// </summary>
public sealed class DisplayEngine : IDisposable
{
    private readonly LayoutConfig _cfg;
    private readonly FrameRenderer _renderer = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private IScreenDevice? _device;
    private DateTime _nextConnectAttempt = DateTime.MinValue;
    private VideoSource? _video;
    private Bitmap? _videoFrame;
    private bool _haveVideoFrame;
    private string? _lastVideoError;
    private int _framesSent;
    private long _renderTicks, _encodeTicks, _sendTicks;
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();

    public object ConfigLock { get; } = new();

    /// <summary>When false the screen is released (so TRCC can use it) and only the preview runs.</summary>
    public volatile bool SendToDevice = true;

    /// <summary>A new frame for the preview. The handler takes ownership of the bitmap.</summary>
    public event Action<Bitmap>? FrameRendered;
    public event Action<string>? DeviceStatusChanged;
    public event Action<string>? InfoChanged;

    public (LcdElement Element, RectangleF Box)[] Hitboxes { get; private set; } = [];
    public Size CanvasSize { get; private set; }
    /// <summary>Panel size before rotation (the connected screen's, or the fallback size).</summary>
    public Size NativeSize { get; private set; }
    public string DeviceStatus { get; private set; } = "Not connected";

    /// <summary>Page picked in the editor (0 = automatic: cycle, or the game page while gaming).</summary>
    public volatile int ForcedPage;

    /// <summary>Set by the UI from Windows' lock/unlock notifications.</summary>
    public volatile bool SessionLocked;

    /// <summary>Page currently shown, and the pages that exist (besides page 0 = every page).</summary>
    public int CurrentPage { get; private set; }
    public int[] Pages { get; private set; } = [];
    public bool GameRunning { get; private set; }

    /// <summary>Why the screen is dimmed or black right now (empty = full brightness). Shown in the status bar.</summary>
    public string Dimming { get; private set; } = "";

    /// <summary>Night / idle / lock brightness last applied: 1 = normal, 0 = black. The RGB lighting follows it.</summary>
    public float Brightness { get; private set; } = 1;

    /// <summary>Which screen this engine drives.</summary>
    public ScreenKind Kind { get; }

    public DisplayEngine(LayoutConfig cfg, ScreenKind kind = ScreenKind.Thermalright)
    {
        _cfg = cfg;
        Kind = kind;
    }

    private readonly Stopwatch _pageClock = Stopwatch.StartNew();
    private DateTime _nextGameCheck;

    /// <summary>Pick the page to show. Caller holds <see cref="ConfigLock"/>.</summary>
    private int ChoosePage(ScreenSettings s)
    {
        var pages = _cfg.Elements.Select(e => e.Page).Where(p => p > 0).Distinct().Order().ToArray();
        Pages = pages;

        if (DateTime.UtcNow >= _nextGameCheck)
        {
            _nextGameCheck = DateTime.UtcNow.AddSeconds(2);
            GameRunning = DetectGame(s.GamePrograms);
        }

        if (ForcedPage > 0) return ForcedPage;
        if (s.GamePage > 0 && GameRunning) return s.GamePage;
        var cycle = pages.Where(p => p != s.GamePage).ToArray();
        if (cycle.Length == 0) return pages.FirstOrDefault(1);
        if (s.PageSeconds <= 0) return cycle[0];
        long slot = (long)(_pageClock.Elapsed.TotalSeconds / s.PageSeconds);
        return cycle[(int)(slot % cycle.Length)];
    }

    private static bool DetectGame(string programs)
    {
        // AMD and some NVIDIA setups report fullscreen FPS; anything above 0 means a game (or fullscreen app) is up.
        if (Sensors.SensorService.Instance.FindAuto("fps")?.Value > 0) return true;
        foreach (var name in programs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var exe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
            var found = Process.GetProcessesByName(exe);
            bool any = found.Length > 0;
            foreach (var p in found) p.Dispose();
            if (any) return true;
        }
        return false;
    }

    /// <summary>Brightness for the screen right now: 1 = normal, 0 = black. Caller holds <see cref="ConfigLock"/>.</summary>
    private float ChooseBrightness(ScreenSettings s)
    {
        if (s.BlankWhenLocked && SessionLocked) { Dimming = "Screen off (Windows locked)"; return 0; }
        if (s.BlankAfterIdleMinutes > 0 && !GameRunning && IdleTime() >= TimeSpan.FromMinutes(s.BlankAfterIdleMinutes))
        {
            Dimming = $"Screen off (idle {s.BlankAfterIdleMinutes} min)";
            return 0;
        }
        if (s.NightMode && TimeOnly.TryParse(s.NightStart, out var from) && TimeOnly.TryParse(s.NightEnd, out var to))
        {
            var now = TimeOnly.FromDateTime(DateTime.Now);
            bool night = from <= to ? now >= from && now < to : now >= from || now < to; // may span midnight
            if (night)
            {
                Dimming = $"Night mode ({Math.Clamp(s.NightBrightness, 0, 100)}%)";
                return Math.Clamp(s.NightBrightness, 0, 100) / 100f;
            }
        }
        Dimming = "";
        return 1;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    private static TimeSpan IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }

    public const int MaxFps = 60;

    // Frames waiting to go to the screen. One slot: while the screen receives frame N, frame N+1 is drawn and
    // encoded, then waits here. Drawing and USB transfer overlap instead of taking turns.
    private sealed record OutFrame(IScreenDevice Device, ScreenFrame Frame);
    private readonly System.Threading.Channels.Channel<OutFrame> _outbox =
        System.Threading.Channels.Channel.CreateBounded<OutFrame>(new System.Threading.Channels.BoundedChannelOptions(1)
        {
            FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = true,
        });
    private Task? _sender;
    private volatile IScreenDevice? _failedDevice;
    private volatile string? _sendError;
    private int _lastJpegBytes;

    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
    private bool _timerRaised;

    public void Start()
    {
        if (_loop != null) return;
        // Windows' default timer ticks every ~15.6 ms, which makes frame pacing lumpy at 30+ fps.
        _timerRaised = timeBeginPeriod(1) == 0;
        _sender = Task.Run(() => SendLoopAsync(_cts.Token));
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var next = TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { SetInfo("Render error: " + ex.Message); }

            // With a video playing, draw exactly when it has a new frame: no frame shown twice or skipped.
            if (PacingVideo() is { } clock)
            {
                try { await clock.WaitForFrameAsync(TimeSpan.FromSeconds(2.5 / Math.Max(1, clock.OutputFps)), ct); }
                catch (OperationCanceledException) { break; }
                next = sw.Elapsed;
                continue;
            }

            int fps;
            lock (ConfigLock) fps = Math.Clamp(_cfg.Screen.Fps, 1, MaxFps);
            // Aim at a steady beat; if we fell behind (the screen is the bottleneck), carry on straight away.
            next += TimeSpan.FromSeconds(1.0 / fps);
            var wait = next - sw.Elapsed;
            if (wait < -TimeSpan.FromSeconds(0.25)) next = sw.Elapsed; // don't try to catch up after a long stall
            try
            {
                if (wait > TimeSpan.FromMilliseconds(1)) await Task.Delay(wait, ct);
                else await Task.Yield();
            }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>The video that sets the beat: the background video, else the largest playing video item.</summary>
    private VideoSource? PacingVideo()
    {
        if (_video != null) return _video;
        VideoSource? best = null;
        foreach (var ev in _elementVideos.Values)
            if (ev.Source is { Error: null } s && (best == null || s.Size.Width * s.Size.Height > best.Size.Width * best.Size.Height))
                best = s;
        return best;
    }

    /// <summary>Sends queued frames to the screen, one at a time, as fast as USB allows.</summary>
    private async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var f in _outbox.Reader.ReadAllAsync(ct))
            {
                long t = Stopwatch.GetTimestamp();
                try { await f.Device.SendAsync(f.Frame, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    // The drawing loop drops and reconnects the device; just report which one failed.
                    _failedDevice = f.Device;
                    _sendError = ex.Message;
                    continue;
                }
                Interlocked.Add(ref _sendTicks, Stopwatch.GetTimestamp() - t);
                _lastJpegBytes = f.Frame.Bytes;
                int sent = Interlocked.Increment(ref _framesSent);
                if (_fpsClock.Elapsed >= TimeSpan.FromSeconds(2))
                {
                    double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency / Math.Max(1, sent);
                    SetInfo($"Sending {sent / _fpsClock.Elapsed.TotalSeconds:F1} fps, {_lastJpegBytes / 1024} KB/frame "
                            + $"(draw {Ms(Interlocked.Exchange(ref _renderTicks, 0)):F0} ms, encode {Ms(Interlocked.Exchange(ref _encodeTicks, 0)):F0} ms, "
                            + $"send {Ms(Interlocked.Exchange(ref _sendTicks, 0)):F0} ms)");
                    Interlocked.Exchange(ref _framesSent, 0);
                    _fpsClock.Restart();
                }
            }
        }
        catch (OperationCanceledException) { /* stopping */ }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (_sendError is { } err)
        {
            _sendError = null;
            if (_failedDevice != null && ReferenceEquals(_failedDevice, _device)) DropDevice("Screen lost: " + err);
        }
        if (Kind == ScreenKind.Turing35 && _device != null)
        {
            bool values;
            lock (ConfigLock) values = _cfg.Screen.ScreenType == ScreenType.Values;
            if ((_device is Device.ValueScreen) != values) DropDevice("Switching screen type");
        }
        await EnsureDeviceAsync(ct);

        Size native, canvas;
        ScreenRotation rotation;
        int quality, backlight;
        float brightness;
        Bitmap frame;
        long t0 = Stopwatch.GetTimestamp();
        lock (ConfigLock)
        {
            var s = _cfg.Screen;
            int page = ChoosePage(s);
            CurrentPage = page;
            brightness = ChooseBrightness(s);
            Brightness = brightness;
            native = _device is { NativeSize.IsEmpty: false }
                ? _device.NativeSize
                : new Size(Math.Clamp(s.FallbackWidth, 16, 4096), Math.Clamp(s.FallbackHeight, 16, 4096));
            rotation = s.Rotation;
            quality = s.JpegQuality;
            backlight = s.Backlight;
            canvas = rotation is ScreenRotation.Rotate90 or ScreenRotation.Rotate270
                ? new Size(native.Height, native.Width)
                : native;

            if (Kind == ScreenKind.Turing35 && s.ScreenType == ScreenType.Values)
            {
                // The screen draws its own design from two numbers: preview those instead of a layout.
                frame = Device.ValueScreen.RenderPreview(canvas);
                Hitboxes = [];
            }
            else
            {
                UpdateVideo(s, canvas);
                var elementFrames = UpdateElementVideos(s);
                frame = _renderer.Render(_cfg, canvas, _haveVideoFrame ? _videoFrame : null, elementFrames, page, out var boxes);
                Hitboxes = boxes;
            }
            CanvasSize = canvas;
            NativeSize = native;
        }
        Interlocked.Add(ref _renderTicks, Stopwatch.GetTimestamp() - t0);

        var dev = _device;
        // While black, one frame a second is plenty to keep the screen black.
        bool skip = brightness <= 0 && DateTime.UtcNow - _lastBlackSent < TimeSpan.FromSeconds(1);
        ScreenFrame? payload = null;
        if (dev != null && SendToDevice && !skip)
        {
            long t1 = Stopwatch.GetTimestamp();
            payload = PrepareForDevice(dev, frame, rotation, brightness, new FrameOptions(quality, backlight));
            Interlocked.Add(ref _encodeTicks, Stopwatch.GetTimestamp() - t1);
            if (brightness <= 0) _lastBlackSent = DateTime.UtcNow;
        }

        // The RGB lighting's "Screen match" follows the main screen's colours.
        if (Kind == ScreenKind.Thermalright) Lighting.ColorSources.OfferScreenFrame(frame);

        // Hand the preview its frame first, then wait for the screen's slot (this is what paces us to USB speed).
        if (FrameRendered is { } handler) handler(frame);
        else frame.Dispose();

        if (payload != null) await _outbox.Writer.WriteAsync(new OutFrame(dev!, payload), ct);
    }

    private async Task EnsureDeviceAsync(CancellationToken ct)
    {
        if (!SendToDevice)
        {
            if (_device != null) DropDevice("Paused (screen released)");
            return;
        }
        if (_device != null || DateTime.UtcNow < _nextConnectAttempt) return;
        _nextConnectAttempt = DateTime.UtcNow.AddSeconds(3);
        try
        {
            bool valuesOnly;
            lock (ConfigLock) valuesOnly = _cfg.Screen.ScreenType == ScreenType.Values;
            var dev = await ScreenDevices.OpenAsync(Kind, ct, valuesOnly);
            _device = dev;
            if (!dev.NativeSize.IsEmpty)
                lock (ConfigLock)
                {
                    // Remember the real panel size so the preview is right even when the screen is unplugged.
                    _cfg.Screen.FallbackWidth = dev.NativeSize.Width;
                    _cfg.Screen.FallbackHeight = dev.NativeSize.Height;
                }
            SetDeviceStatus("Connected: " + dev.Description);
            _framesSent = 0;
            _fpsClock.Restart();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetDeviceStatus("Not connected: " + ex.Message);
        }
    }

    private void DropDevice(string status)
    {
        _device?.Dispose();
        _device = null;
        _nextConnectAttempt = DateTime.UtcNow.AddSeconds(3);
        SetDeviceStatus(status);
    }

    private void UpdateVideo(ScreenSettings s, Size canvas)
    {
        int fps = Math.Clamp(s.Fps, 1, MaxFps);
        bool want = s.Mode == BackgroundMode.Video && File.Exists(s.VideoPath);
        if (_video != null && (!want || _video.Path != s.VideoPath || _video.Size != canvas || _video.Fps != fps
                               || CacheReady(s, _video, canvas, VideoFit.Crop)))
        {
            _video.Dispose();
            _video = null;
            _haveVideoFrame = false;
        }

        if (want && _video == null)
        {
            var ffmpeg = VideoSource.FindFfmpeg(s.FfmpegPath);
            if (ffmpeg == null)
            {
                FfmpegMissing();
                return;
            }
            var play = VideoCache.Resolve(ffmpeg, s.VideoPath, canvas, VideoFit.Crop, start: true);
            try { _video = new VideoSource(ffmpeg, s.VideoPath, canvas, fps, VideoFit.Crop, play); }
            catch (Exception ex) { ReportVideoError("Video: " + ex.Message); return; }
            _lastVideoError = null;
        }

        if (_video == null) return;
        if (_video.Error is { } err) ReportVideoError(err);
        if (_videoFrame == null || _videoFrame.Size != canvas)
        {
            _videoFrame?.Dispose();
            _videoFrame = new Bitmap(canvas.Width, canvas.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            _haveVideoFrame = false;
        }
        if (_video.CopyLatestTo(_videoFrame)) _haveVideoFrame = true;
    }

    /// <summary>Decoder state for one video item.</summary>
    private sealed class ElementVideo : IDisposable
    {
        public VideoSource? Source;
        public Bitmap? Frame;
        public bool HasFrame;
        public Size PendingSize;
        public DateTime PendingSince;

        public void Dispose()
        {
            Source?.Dispose();
            Frame?.Dispose();
        }
    }

    private readonly Dictionary<VideoElement, ElementVideo> _elementVideos = [];
    private readonly Dictionary<VideoElement, Bitmap> _elementFrames = [];

    /// <summary>
    /// Keep one ffmpeg decoder per visible video item. A size change only restarts the decoder once the
    /// size has been stable for a moment, so dragging a resize handle doesn't spawn a process per mouse move
    /// (meanwhile the old frames are simply stretched to the new box).
    /// </summary>
    private IReadOnlyDictionary<VideoElement, Bitmap> UpdateElementVideos(ScreenSettings s)
    {
        _elementFrames.Clear();
        int fps = Math.Clamp(s.Fps, 1, MaxFps);
        if (_renderer.VideoUnavailable != null && VideoSource.FindFfmpeg(s.FfmpegPath) != null)
        {
            _renderer.VideoUnavailable = null; // ffmpeg has appeared (e.g. just installed)
            if (_lastVideoError == FfmpegMissingText) { _lastVideoError = null; SetInfo(""); }
        }
        var now = DateTime.UtcNow;
        var active = new HashSet<VideoElement>();

        foreach (var v in _cfg.Elements.OfType<VideoElement>())
        {
            if (!v.Visible || !File.Exists(v.Path)) continue;
            active.Add(v);
            var size = new Size(Math.Clamp(v.Width, 16, 4096), Math.Clamp(v.Height, 16, 4096));
            if (!_elementVideos.TryGetValue(v, out var ev)) _elementVideos[v] = ev = new ElementVideo();

            bool restart = ev.Source == null || ev.Source.Path != v.Path || ev.Source.Fps != fps || ev.Source.Fit != v.Fit
                           || CacheReady(s, ev.Source, size, v.Fit);
            if (!restart && ev.Source!.Size != size)
            {
                if (ev.PendingSize != size) { ev.PendingSize = size; ev.PendingSince = now; }
                else if (now - ev.PendingSince > TimeSpan.FromMilliseconds(400)) restart = true;
            }

            if (restart)
            {
                var ffmpeg = VideoSource.FindFfmpeg(s.FfmpegPath);
                if (ffmpeg == null) { FfmpegMissing(); continue; }
                ev.Dispose();
                ev.HasFrame = false;
                try
                {
                    var play = VideoCache.Resolve(ffmpeg, v.Path, size, v.Fit, start: true);
                    ev.Source = new VideoSource(ffmpeg, v.Path, size, fps, v.Fit, play);
                    ev.Frame = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                }
                catch (Exception ex)
                {
                    ev.Source = null;
                    ReportVideoError($"Video “{v.Name}”: {ex.Message}");
                    continue;
                }
            }

            if (ev.Source!.Error is { } err) ReportVideoError($"Video “{v.Name}”: {err}");
            if (ev.Source.CopyLatestTo(ev.Frame!)) ev.HasFrame = true;
            if (ev.HasFrame) _elementFrames[v] = ev.Frame!;
        }

        // Stop decoders for items that were removed, hidden or lost their file.
        foreach (var stale in _elementVideos.Keys.Where(k => !active.Contains(k)).ToList())
        {
            _elementVideos[stale].Dispose();
            _elementVideos.Remove(stale);
        }
        ReportCacheStatus();
        return _elementFrames;
    }

    private DateTime _nextCacheCheck;
    private string? _cacheStatus;

    /// <summary>
    /// True when <paramref name="src"/> still plays the full-size original but the shrunk copy has just finished,
    /// so the decoder should restart on the copy. Checked at most once a second.
    /// </summary>
    private bool CacheReady(ScreenSettings s, VideoSource? src, Size size, VideoFit fit)
    {
        if (src == null || src.PlayingPath != src.Path || src.Size != size || DateTime.UtcNow < _nextCacheCheck) return false;
        var ffmpeg = VideoSource.FindFfmpeg(s.FfmpegPath);
        return ffmpeg != null && VideoCache.Resolve(ffmpeg, src.Path, size, fit, start: false) != src.Path;
    }

    private void ReportCacheStatus()
    {
        if (DateTime.UtcNow >= _nextCacheCheck) _nextCacheCheck = DateTime.UtcNow.AddSeconds(1);
        var status = VideoCache.Working;
        if (status == _cacheStatus) return;
        _cacheStatus = status;
        SetInfo(status ?? "Video optimised: now playing the screen-sized copy");
    }

    private const string FfmpegMissingText = "ffmpeg not found: install FFmpeg (winget install Gyan.FFmpeg) or set FfmpegPath";

    private void FfmpegMissing()
    {
        _renderer.VideoUnavailable = "⚠ ffmpeg not installed";
        ReportVideoError(FfmpegMissingText);
    }

    private void ReportVideoError(string message)
    {
        if (message == _lastVideoError) return;
        _lastVideoError = message;
        SetInfo(message);
    }

    private DateTime _lastBlackSent;

    /// <summary>Rotate and dim a copy for the screen (the preview keeps the full-brightness frame), then let the device encode it.</summary>
    private static ScreenFrame? PrepareForDevice(IScreenDevice device, Bitmap frame, ScreenRotation rotation, float brightness, FrameOptions options)
    {
        if (rotation == ScreenRotation.None && brightness >= 1) return device.Prepare(frame, options);
        using var copy = (Bitmap)frame.Clone();
        if (brightness < 1)
        {
            using var g = Graphics.FromImage(copy);
            using var shade = new SolidBrush(Color.FromArgb((int)Math.Round((1 - Math.Clamp(brightness, 0, 1)) * 255), 0, 0, 0));
            g.FillRectangle(shade, 0, 0, copy.Width, copy.Height);
        }
        if (rotation != ScreenRotation.None)
            copy.RotateFlip(rotation switch
            {
                ScreenRotation.Rotate90 => RotateFlipType.Rotate90FlipNone,
                ScreenRotation.Rotate180 => RotateFlipType.Rotate180FlipNone,
                _ => RotateFlipType.Rotate270FlipNone,
            });
        return device.Prepare(copy, options);
    }

    private void SetDeviceStatus(string s)
    {
        if (s == DeviceStatus) return;
        DeviceStatus = s;
        DeviceStatusChanged?.Invoke(s);
    }

    private void SetInfo(string s) => InfoChanged?.Invoke(s);

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _cts.Cancel();
        _outbox.Writer.TryComplete();
        try { _loop?.Wait(2000); } catch { /* cancelled */ }
        try { _sender?.Wait(2000); } catch { /* cancelled */ }
        if (_timerRaised) timeEndPeriod(1);
        VideoCache.StopAll();
        Sensors.AudioService.Stop();
        _video?.Dispose();
        _videoFrame?.Dispose();
        foreach (var ev in _elementVideos.Values) ev.Dispose();
        _elementVideos.Clear();
        _device?.Dispose();
        _renderer.Dispose();
        _cts.Dispose();
    }
}
