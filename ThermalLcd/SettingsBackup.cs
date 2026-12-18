using System.IO.Compression;
using System.Text.Json;

namespace ThermalLcd;

/// <summary>
/// All settings as one archive: every screen layout, lighting (zones, groups, scenes, automation), cooling curves, recent colours.
/// Also keeps rolling automatic backups in the "backups" folder.
/// A restore is staged in a folder and applied at the next start, before anything loads,
/// so the running app can't save its old settings over the restored ones.
/// </summary>
internal static class SettingsBackup
{
    public static string Folder => ThermalLcd.SettingsFiles.Folder;
    public static string BackupFolder => Path.Combine(Folder, "backups");
    private static string PendingFolder => Path.Combine(Folder, "restore-pending");
    private const string Marker = "thermallcd-settings.txt"; // name kept so older backups match
    private const int KeepAutomatic = 10;

    /// <summary>The settings files: each .json in the folder, plus the recent colours. Not OpenRGB's own config, backups or temp files.</summary>
    private static bool IsSettingsFile(string name) =>
        name == Path.GetFileName(name) &&
        (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || name.Equals("recent-colors.txt", StringComparison.OrdinalIgnoreCase));

    private static List<string> SettingsFiles() =>
        Directory.Exists(Folder) ? [.. Directory.GetFiles(Folder).Where(p => IsSettingsFile(Path.GetFileName(p))).Order()] : [];

    /// <summary>Write every settings file to one zip. Returns how many files went in.</summary>
    public static int Export(string zipPath)
    {
        var files = SettingsFiles();
        string tmp = zipPath + ".tmp";
        File.Delete(tmp);
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            foreach (var f in files)
            {
                // Read with sharing so a save in progress elsewhere doesn't fail the backup.
                using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dst = zip.CreateEntry(Path.GetFileName(f), CompressionLevel.Optimal).Open();
                src.CopyTo(dst);
            }
            using var w = new StreamWriter(zip.CreateEntry(Marker).Open());
            w.WriteLine($"Rigglow settings, saved {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            foreach (var f in files) w.WriteLine(Path.GetFileName(f));
        }
        File.Move(tmp, zipPath, overwrite: true);
        return files.Count;
    }

    /// <summary>A backup in the backups folder; only the newest few are kept. Never throws.</summary>
    public static string? AutoBackup(string reason)
    {
        try
        {
            if (SettingsFiles().Count == 0) return null;
            Directory.CreateDirectory(BackupFolder);
            string path = Path.Combine(BackupFolder, $"settings-{DateTime.Now:yyyyMMdd-HHmmss}-{reason}.zip");
            Export(path);
            foreach (var old in new DirectoryInfo(BackupFolder).GetFiles("settings-*.zip")
                         .OrderByDescending(f => f.LastWriteTimeUtc).Skip(KeepAutomatic))
                old.Delete();
            return path;
        }
        catch { return null; }
    }

    /// <summary>At start: one automatic backup a day.</summary>
    public static void DailyBackup()
    {
        try
        {
            var last = Directory.Exists(BackupFolder)
                ? new DirectoryInfo(BackupFolder).GetFiles("settings-*.zip").Select(f => f.LastWriteTime).DefaultIfEmpty().Max()
                : default;
            if (DateTime.Now - last > TimeSpan.FromHours(20)) AutoBackup("daily");
        }
        catch { /* a backup is a nicety: never stop the app starting */ }
    }

    /// <summary>The settings files in an archive, after checking they are readable. Throws with a plain message if not.</summary>
    public static List<string> Check(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var names = new List<string>();
        foreach (var e in zip.Entries)
        {
            if (e.FullName == Marker || !IsSettingsFile(e.FullName)) continue;
            if (e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var s = e.Open();
                try { JsonDocument.Parse(s).Dispose(); }
                catch (JsonException) { throw new InvalidDataException($"{e.FullName} in the archive is damaged."); }
            }
            names.Add(e.FullName);
        }
        if (names.Count == 0) throw new InvalidDataException("This archive has no Rigglow settings in it.");
        return names;
    }

    /// <summary>Back up the current settings, then stage the archive for the next start. Returns the backup's path.</summary>
    public static string? StageRestore(string zipPath)
    {
        var names = Check(zipPath);
        string? backup = AutoBackup("before-restore");
        if (Directory.Exists(PendingFolder)) Directory.Delete(PendingFolder, recursive: true);
        Directory.CreateDirectory(PendingFolder);
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var name in names) zip.GetEntry(name)!.ExtractToFile(Path.Combine(PendingFolder, name));
        return backup;
    }

    /// <summary>At start, before anything loads: put a staged restore in place. Files the archive didn't have are left as they are.</summary>
    public static void ApplyPendingRestore()
    {
        if (!Directory.Exists(PendingFolder)) return;
        try
        {
            foreach (var f in Directory.GetFiles(PendingFolder))
                File.Copy(f, Path.Combine(Folder, Path.GetFileName(f)), overwrite: true);
            Directory.Delete(PendingFolder, recursive: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not restore the settings:\n{ex.Message}\n\nYour previous settings are in:\n{BackupFolder}", "Rigglow");
        }
    }
}
