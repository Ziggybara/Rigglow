using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ThermalLcd.Layout;

namespace ThermalLcd.Rendering;

/// <summary>
/// Decodes a video (or GIF) in a looping ffmpeg process, scaled and cropped to the canvas,
/// at real-time speed. Keeps only the newest frame.
/// </summary>
public sealed class VideoSource : IDisposable
{
    private readonly Process _process;
    private readonly Thread _reader;
    private readonly object _lock = new();
    private readonly int _frameBytes;
    private byte[] _front;
    private bool _hasFrame;
    private volatile bool _stopping;
    private string? _lastStderr;

    public string Path { get; }
    public Size Size { get; }
    public int Fps { get; }
    public VideoFit Fit { get; }
    public string? Error { get; private set; }

    /// <summary>Frames per second actually produced: the video's own rate, or an even fraction of it under the cap.</summary>
    public double OutputFps { get; }

    /// <summary>Released once per decoded frame, so the renderer can draw exactly when a new frame exists.</summary>
    private readonly SemaphoreSlim _frameSignal = new(0, 1);

    /// <summary>The file being decoded: <see cref="Path"/> or its shrunk copy from <see cref="VideoCache"/>.</summary>
    public string PlayingPath { get; }

    /// <param name="fps">Highest frame rate wanted (the screen's FPS setting).</param>

    public VideoSource(string ffmpeg, string path, Size size, int fps, VideoFit fit = VideoFit.Crop, string? playPath = null)
    {
        Path = path;
        PlayingPath = playPath ?? path;
        Fit = fit;
        Size = size;
        Fps = fps;
        _frameBytes = size.Width * size.Height * 3;
        _front = new byte[_frameBytes];

        // Keep the video's own cadence (24 stays 24) so motion is even; only halve/third it when over the cap
        // (60 → 30), never resample to an unrelated rate, which shows every few frames twice.
        double native = ProbeFps(ffmpeg, path);
        string rate = "";
        if (native > 0)
        {
            int k = Math.Max(1, (int)Math.Ceiling(native / Math.Max(1, fps) - 0.01));
            OutputFps = native / k;
            if (k > 1) rate = $",fps={OutputFps.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}";
        }
        else
        {
            OutputFps = fps;
            rate = $",fps={fps}";
        }

        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[]
        {
            "-hide_banner", "-loglevel", "error",
            // Decode on the graphics card when possible (falls back to the CPU): 4K H.264/HEVC is heavy in software.
            "-hwaccel", "auto",
            "-stream_loop", "-1", "-re", "-i", PlayingPath,
            "-an",
            "-vf", Filter(size, fit) + rate,
            "-pix_fmt", "bgr24", "-f", "rawvideo", "pipe:1",
        }) psi.ArgumentList.Add(a);

        _process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
        _process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _lastStderr = e.Data; };
        _process.BeginErrorReadLine();
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "ffmpeg reader" };
        _reader.Start();
    }

    /// <summary>ffmpeg scale filter that turns any input into exactly <paramref name="size"/>.</summary>
    internal static string Filter(Size size, VideoFit fit)
    {
        int w = size.Width, h = size.Height;
        return fit switch
        {
            VideoFit.Fit => $"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:color=black",
            VideoFit.Stretch => $"scale={w}:{h}",
            _ => $"scale={w}:{h}:force_original_aspect_ratio=increase,crop={w}:{h}",
        };
    }

    private void ReadLoop()
    {
        var stream = _process.StandardOutput.BaseStream;
        var buf = new byte[_frameBytes];
        try
        {
            while (!_stopping)
            {
                int off = 0;
                while (off < _frameBytes)
                {
                    int n = stream.Read(buf, off, _frameBytes - off);
                    if (n <= 0)
                    {
                        if (!_stopping) Error = "ffmpeg stopped: " + (_lastStderr ?? "no output");
                        return;
                    }
                    off += n;
                }
                lock (_lock)
                {
                    (buf, _front) = (_front, buf);
                    _hasFrame = true;
                }
                if (_frameSignal.CurrentCount == 0)
                    try { _frameSignal.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
            }
        }
        catch (Exception ex) when (!_stopping) { Error = ex.Message; }
        catch { /* stopping */ }
    }

    /// <summary>Copy the newest decoded frame into a 24bpp bitmap of <see cref="Size"/>. False until the first frame arrives.</summary>
    public bool CopyLatestTo(Bitmap target)
    {
        lock (_lock)
        {
            if (!_hasFrame) return false;
            var data = target.LockBits(new Rectangle(Point.Empty, Size), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                int row = Size.Width * 3;
                for (int y = 0; y < Size.Height; y++)
                    Marshal.Copy(_front, y * row, data.Scan0 + y * data.Stride, row);
            }
            finally { target.UnlockBits(data); }
            return true;
        }
    }

    /// <summary>Wait until a frame newer than the last one drawn arrives (or the timeout passes).</summary>
    public Task<bool> WaitForFrameAsync(TimeSpan timeout, CancellationToken ct) => _frameSignal.WaitAsync(timeout, ct);

    private static readonly Dictionary<string, (double Fps, Size Size)> ProbeCache = [];

    private static double ProbeFps(string ffmpeg, string path) => Probe(ffmpeg, path).Fps;

    /// <summary>The video's pixel size via ffprobe, or empty if unknown.</summary>
    public static Size ProbeSize(string ffmpeg, string path) => Probe(ffmpeg, path).Size;

    /// <summary>The video's own frame rate and size via ffprobe (next to ffmpeg); 0 / empty if unknown. Cached per file.</summary>
    private static (double Fps, Size Size) Probe(string ffmpeg, string path)
    {
        string key;
        try { key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks; }
        catch { return (0, Size.Empty); }
        lock (ProbeCache) if (ProbeCache.TryGetValue(key, out var cached)) return cached;

        double fps = 0;
        int width = 0, height = 0;
        var ffprobe = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");
        if (File.Exists(ffprobe))
        {
            try
            {
                var psi = new ProcessStartInfo(ffprobe)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                };
                foreach (var a in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height,avg_frame_rate,r_frame_rate", "-of", "csv=p=0", path })
                    psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!;
                var output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(5000);
                // e.g. "3840,2160,24/1,24/1": whole numbers are width then height; the first rate that parses wins.
                foreach (var part in output.Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (int.TryParse(part.Trim(), out var whole))
                    {
                        if (width == 0) width = whole; else if (height == 0) height = whole;
                        continue;
                    }
                    if (fps > 0) continue;
                    var nd = part.Trim().Split('/');
                    if (nd.Length == 2 && double.TryParse(nd[0], System.Globalization.CultureInfo.InvariantCulture, out var n)
                        && double.TryParse(nd[1], System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0 && n / d is > 1 and < 241)
                    {
                        fps = n / d;
                    }
                }
            }
            catch { /* unknown rate: fall back to the FPS setting */ }
        }
        var result = (fps, width > 0 && height > 0 ? new Size(width, height) : Size.Empty);
        lock (ProbeCache) ProbeCache[key] = result;
        return result;
    }

    public void Dispose()
    {
        _stopping = true;
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        _reader.Join(1000);
        _process.Dispose();
    }

    private static string? _cachedFfmpeg;
    private static DateTime _nextSearch;

    /// <summary>
    /// Locate ffmpeg.exe: the configured path, next to the app, PATH (re-read from the registry so a
    /// freshly installed ffmpeg is found without restarting), then common install folders.
    /// A failed search is retried at most every 5 seconds.
    /// </summary>
    public static string? FindFfmpeg(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        if (_cachedFfmpeg != null && File.Exists(_cachedFfmpeg)) return _cachedFfmpeg;
        if (DateTime.UtcNow < _nextSearch) return null;
        _nextSearch = DateTime.UtcNow.AddSeconds(5);
        return _cachedFfmpeg = Search();
    }

    private static string? Search()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<string> { System.IO.Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe") };

        var pathDirs = new[]
        {
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
        };
        foreach (var dir in pathDirs.SelectMany(p => (p ?? "").Split(System.IO.Path.PathSeparator)))
            if (!string.IsNullOrWhiteSpace(dir))
                candidates.Add(System.IO.Path.Combine(Environment.ExpandEnvironmentVariables(dir.Trim()), "ffmpeg.exe"));

        candidates.Add(System.IO.Path.Combine(local, @"Microsoft\WinGet\Links\ffmpeg.exe"));
        candidates.Add(@"C:\ffmpeg\bin\ffmpeg.exe");
        candidates.Add(@"C:\Program Files\ffmpeg\bin\ffmpeg.exe");
        candidates.Add(@"C:\ProgramData\chocolatey\bin\ffmpeg.exe");
        candidates.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"scoop\shims\ffmpeg.exe"));
        try
        {
            // winget's portable install lands in Packages\Gyan.FFmpeg_*\ffmpeg-*\bin\ffmpeg.exe
            var packages = System.IO.Path.Combine(local, @"Microsoft\WinGet\Packages");
            if (Directory.Exists(packages))
                foreach (var pkg in Directory.EnumerateDirectories(packages, "*FFmpeg*"))
                    candidates.AddRange(Directory.EnumerateFiles(pkg, "ffmpeg.exe", SearchOption.AllDirectories));
        }
        catch (Exception) { /* not readable: skip */ }

        foreach (var p in candidates)
        {
            try { if (File.Exists(p)) return p; }
            catch (ArgumentException) { }
        }
        return null;
    }
}
