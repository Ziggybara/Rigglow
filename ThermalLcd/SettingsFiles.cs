namespace ThermalLcd;

/// <summary>Where the settings live (%AppData%\ThermalLcd) and how they're read and written.</summary>
internal static class SettingsFiles
{
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ThermalLcd");

    public static string PathOf(string name) => Path.Combine(Folder, name);

    /// <summary>Write through a temporary file, so a crash or power cut mid-save never leaves half a file.</summary>
    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Read a settings file, or start fresh if there is none. A file that can't be read is copied aside first:
    /// otherwise the next save would replace it with the defaults.
    /// </summary>
    public static T LoadOrNew<T>(string path, Func<string, T?> parse) where T : new()
    {
        if (!File.Exists(path)) return new T();
        try { return parse(File.ReadAllText(path)) ?? new T(); }
        catch
        {
            KeepUnreadable(path);
            return new T();
        }
    }

    /// <summary>Copy an unreadable file to "name.unreadable-date-time"; returns where it went.</summary>
    public static string KeepUnreadable(string path)
    {
        string keep = $"{path}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
        try { File.Copy(path, keep, overwrite: false); return keep; }
        catch { return "(could not keep a copy)"; }
    }
}
