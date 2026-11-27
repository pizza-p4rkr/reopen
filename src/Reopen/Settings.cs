using System.Text.Json;

namespace Reopen;

/// <summary>%APPDATA%\Reopen\settings.json, a flat object. Edit it, then run Reopen.exe --reload (most things are in the tray too).</summary>
internal sealed class Settings
{
    /// <summary>Remember windows as they close and answer the key. Off: neither.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>"Bring back the last closed". "Off" for none.</summary>
    public string Key { get; set; } = "Ctrl+Shift+T";
    /// <summary>
    /// With the key on Ctrl+Shift+T: apps (process names, comma-separated) that use Ctrl+Shift+T themselves
    /// (reopen tab, new tab). When one of them is in front, the key goes to it untouched.
    /// </summary>
    public string PassThroughApps { get; set; } =
        "chrome, msedge, firefox, opera, opera_gx, brave, vivaldi, arc, zen, librewolf, waterfox, floorp, thorium, iexplore, " +
        "Code, Cursor, Windsurf, VSCodium, devenv, WindowsTerminal, idea64, pycharm64, rider64, webstorm64, clion64, goland64, " +
        "studio64, notepad++, sublime_text";
    /// <summary>How many closed windows to remember.</summary>
    public int KeepCount { get; set; } = 25;
    /// <summary>Put a reopened window back where it was (screen, size, maximized).</summary>
    public bool PutBackWhereItWas { get; set; } = true;
    /// <summary>How long to wait for a reopened app's window to show up.</summary>
    public int WaitSeconds { get; set; } = 10;
    /// <summary>Show the little card when something is reopened.</summary>
    public bool ShowCard { get; set; } = true;
    /// <summary>The first-run card has been shown (and Start with Windows switched on).</summary>
    public bool Welcomed { get; set; }
    /// <summary>Testing only: when set, Reopen only remembers windows whose title starts with this.</summary>
    public string OnlyTitlesStartingWith { get; set; } = "";

    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Reopen");
    public static string FilePath => Path.Combine(Dir, "settings.json");

    internal static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Settings Current { get; private set; } = Load();

    public HashSet<string> PassThroughSet() => new(
        PassThroughApps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                       .Select(s => s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s),
        StringComparer.OrdinalIgnoreCase);

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return Clean(JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Opts) ?? new());
        }
        catch (Exception ex) { Log.Write($"settings unreadable, using defaults: {ex.Message}"); }
        var fresh = new Settings();
        Save(fresh);
        return fresh;
    }

    public static void Reload() => Current = Load();

    public static void Save(Settings s)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s, Opts));
        }
        catch (Exception ex) { Log.Write($"couldn't save settings: {ex.Message}"); }
    }

    static Settings Clean(Settings s)
    {
        s.KeepCount = Math.Clamp(s.KeepCount, 1, 100);
        s.WaitSeconds = Math.Clamp(s.WaitSeconds, 2, 60);
        if (string.IsNullOrWhiteSpace(s.Key)) s.Key = "Off";
        s.PassThroughApps ??= new Settings().PassThroughApps;
        s.OnlyTitlesStartingWith ??= "";
        return s;
    }
}

/// <summary>reopen.log: what happened, by app name and window title only (never command lines).</summary>
internal static class Log
{
    static readonly object Gate = new();

    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Settings.Dir);
                string path = Path.Combine(Settings.Dir, "reopen.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000)
                    File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
