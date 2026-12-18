using ThermalLcd.Device;
using ThermalLcd.UI;

namespace ThermalLcd;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (CommandLine.Run(args) is int exitCode) return exitCode; // diagnostics and --install-startup

        ApplicationConfiguration.Initialize();
        Theme.Init();
        CrashLog.Install();
        FriendlyNames.Register();
        // Every colour in the settings panel uses the modern picker and shows as hex.
        System.ComponentModel.TypeDescriptor.AddAttributes(typeof(Color),
            new System.ComponentModel.EditorAttribute(typeof(ModernColorEditor), typeof(System.Drawing.Design.UITypeEditor)),
            new System.ComponentModel.TypeConverterAttribute(typeof(HexColorConverter)));

        // One copy at a time: two would fight over the screen and overwrite each other's layout.
        // After "Restart as admin" the old copy is still closing, so wait for it a little.
        using var instance = AcquireSingleInstance(args.Contains("--restarted") ? TimeSpan.FromSeconds(15) : TimeSpan.Zero);
        if (instance == null)
        {
            MessageBox.Show("Rigglow is already running. Look for its icon in the system tray (it may be under the ^ arrow).",
                "Rigglow", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }

        // The previous copy has exited (we hold the mutex), so nothing can save over a restore now.
        SettingsBackup.ApplyPendingRestore();
        SettingsBackup.DailyBackup();

        int shot = Array.IndexOf(args, "--screenshot");
        if (shot >= 0 && shot + 1 < args.Length) MainForm.ScreenshotPath = args[shot + 1];
        Application.Run(new MainForm(startInTray: args.Contains("--tray")));
        return 0;
    }

    /// <summary>A named mutex held for the app's lifetime, or null if another copy holds it.</summary>
    private static Mutex? AcquireSingleInstance(TimeSpan wait)
    {
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                var m = new Mutex(false, @"Local\ThermalLcd.SingleInstance");
                try
                {
                    if (m.WaitOne(TimeSpan.Zero)) return m;
                }
                catch (AbandonedMutexException) { return m; } // previous copy was killed: it's ours now
                m.Dispose();
            }
            catch (UnauthorizedAccessException) { /* held by an admin copy: counts as running */ }
            if (DateTime.UtcNow >= deadline) return null;
            Thread.Sleep(250);
        }
    }
}
