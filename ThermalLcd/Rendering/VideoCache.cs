using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ThermalLcd.Layout;

namespace ThermalLcd.Rendering;

/// <summary>
/// Makes a one-off copy of a big video (e.g. 4K) already shrunk and cropped to the size it's shown at, so playback
/// only has to decode a small file. Copies live in %LocalAppData%\ThermalLcd\video-cache and are reused until the
/// original changes. One copy is made at a time, in the background; the original plays meanwhile.
/// </summary>
public static class VideoCache
{
    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThermalLcd", "video-cache");

    private static readonly object Lock = new();
    private static string? _activeKey;
    private static Process? _active;
    private static readonly HashSet<string> Failed = [];

    /// <summary>Set while a copy is being made (for the status bar).</summary>
    public static string? Working { get; private set; }

    /// <summary>
    /// The file to play for <paramref name="path"/> shown at <paramref name="size"/>: the small copy if it's ready,
    /// otherwise the original. With <paramref name="start"/>, begins making the copy when it's worth it.
    /// </summary>
    public static string Resolve(string ffmpeg, string path, Size size, VideoFit fit, bool start)
    {
        if (!TryKey(path, size, fit, out var key)) return path;
        var cached = Path.Combine(Folder, key + ".mp4");
        if (File.Exists(cached)) return cached;
        if (start) Begin(ffmpeg, path, size, fit, key, cached);
        return path;
    }

    private static bool TryKey(string path, Size size, VideoFit fit, out string key)
    {
        key = "";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            var raw = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{Even(size.Width)}x{Even(size.Height)}|{fit}";
            key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();
            return true;
        }
        catch { return false; }
    }

    private static int Even(int v) => (v + 1) / 2 * 2; // H.264 needs even sizes; playback trims the extra pixel

    private static void Begin(string ffmpeg, string path, Size size, VideoFit fit, string key, string cached)
    {
        lock (Lock)
        {
            if (_activeKey == key || Failed.Contains(key)) return;
            if (!WorthIt(ffmpeg, path, size)) { Failed.Add(key); return; }

            // Only the latest request matters (e.g. after a resize): stop an older job.
            try { if (_active is { HasExited: false }) _active.Kill(entireProcessTree: true); } catch { }
            _active?.Dispose();

            Directory.CreateDirectory(Folder);
            var tmp = Path.Combine(Folder, key + ".part.mp4");
            var even = new Size(Even(size.Width), Even(size.Height));
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            foreach (var a in new[]
            {
                "-hide_banner", "-loglevel", "error", "-y",
                "-hwaccel", "auto", "-i", path,
                "-an", "-vf", VideoSource.Filter(even, fit),
                // High quality (the screen gets a JPEG of it anyway), quick to decode, frequent keyframes for clean loops.
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "17", "-pix_fmt", "yuv420p", "-g", "48",
                "-movflags", "+faststart", tmp,
            }) psi.ArgumentList.Add(a);

            Process p;
            try { p = Process.Start(psi)!; }
            catch { Failed.Add(key); return; }
            p.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            p.StandardError.BaseStream.CopyToAsync(Stream.Null);
            p.PriorityClass = ProcessPriorityClass.BelowNormal; // don't steal time from games
            _active = p;
            _activeKey = key;
            Working = $"Optimising “{Path.GetFileName(path)}” for the screen (one-time)…";

            p.EnableRaisingEvents = true;
            p.Exited += (_, _) =>
            {
                lock (Lock)
                {
                    bool ok = false;
                    try { ok = p.ExitCode == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0; } catch { }
                    try
                    {
                        if (ok) File.Move(tmp, cached, overwrite: true);
                        else if (File.Exists(tmp)) File.Delete(tmp);
                    }
                    catch { ok = false; }
                    if (!ok && _activeKey == key) Failed.Add(key);
                    if (_activeKey == key) { _activeKey = null; _active = null; Working = null; }
                }
            };
        }
    }

    /// <summary>Only bother when the original is clearly bigger than needed (at least 1.5× the pixels) or very big.</summary>
    private static bool WorthIt(string ffmpeg, string path, Size size)
    {
        var src = VideoSource.ProbeSize(ffmpeg, path);
        if (src.IsEmpty) return false;
        long have = (long)src.Width * src.Height, need = (long)size.Width * size.Height;
        return have >= need * 3 / 2;
    }

    public static void StopAll()
    {
        lock (Lock)
        {
            try { if (_active is { HasExited: false }) _active.Kill(entireProcessTree: true); } catch { }
            _active = null;
            _activeKey = null;
            Working = null;
        }
    }
}
