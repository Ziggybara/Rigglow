namespace ThermalLcd;

/// <summary>
/// Records unexpected errors in %LocalAppData%\ThermalLcd\crash.log (newest last, trimmed to ~1 MB) so they can be
/// diagnosed afterwards, and tells the user without closing the app where it can carry on.
/// </summary>
internal static class CrashLog
{
    public static readonly string FilePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThermalLcd", "crash.log");

    private static readonly object Lock = new();
    private static DateTime _lastShown;

    public static void Install()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Report(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write(e.ExceptionObject as Exception, "fatal");
        TaskScheduler.UnobservedTaskException += (_, e) => { Write(e.Exception, "background task"); e.SetObserved(); };
    }

    public static void Write(Exception? ex, string kind = "error")
    {
        try
        {
            lock (Lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 1_000_000) File.Delete(FilePath);
                File.AppendAllText(FilePath,
                    $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} ({kind}, v{Application.ProductVersion}, admin={Environment.IsPrivilegedProcess})\n{ex}\n\n");
            }
        }
        catch { /* never let logging crash the app */ }
    }

    /// <summary>An error on the UI thread: log it, say so (at most every few seconds), and keep running.</summary>
    private static void Report(Exception ex)
    {
        Write(ex);
        if (DateTime.UtcNow - _lastShown < TimeSpan.FromSeconds(5)) return; // don't stack dialogs if it repeats
        _lastShown = DateTime.UtcNow;
        MessageBox.Show(
            $"Something went wrong, but Rigglow is still running.\n\n{ex.GetType().Name}: {ex.Message}\n\nDetails were saved to:\n{FilePath}",
            "Rigglow", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
