using System.Text.Json;

namespace Reopen;

/// <summary>One window that closed: enough to start it again and put it back where it was.</summary>
internal sealed class ClosedWindow
{
    public string Name { get; set; } = "";          // "Notepad", "File Explorer"
    public string Title { get; set; } = "";
    public string Class { get; set; } = "";
    public string Exe { get; set; } = "";
    public string CommandLine { get; set; } = "";
    public string WorkingDir { get; set; } = "";
    public string AppId { get; set; } = "";          // packaged apps
    public string Folder { get; set; } = "";         // File Explorer windows
    /// <summary>The file it had open, when the command line didn't say (found from the title; see <see cref="Files"/>).</summary>
    public string File { get; set; } = "";
    /// <summary>For an app that closed to the tray: its window, still there but hidden (0 otherwise).</summary>
    public long Hwnd { get; set; }
    /// <summary>"normal" or "max" (a window closed while minimized comes back as it would have restored).</summary>
    public string State { get; set; } = "normal";
    /// <summary>The restored rectangle in screen pixels: left, top, right, bottom.</summary>
    public int[] Normal { get; set; } = new int[4];
    /// <summary>Where it showed (differs from Normal for snapped windows); -32000s when unknown.</summary>
    public int[] Frame { get; set; } = { -32000, -32000, -32000, -32000 };
    public DateTime ClosedAt { get; set; }

    public bool IsFolder => Folder.Length > 0;

    /// <summary>"Notepad · report.txt"</summary>
    public string Label => Detail.Length > 0 ? $"{Name} · {Detail}" : Name;

    /// <summary>The interesting part of the title: "report.txt - Notepad" → "report.txt".</summary>
    public string Detail
    {
        get
        {
            string t = Title.Trim().TrimStart('*').TrimEnd('●', '*').Trim();
            foreach (var sep in new[] { " - ", " — ", " – " })
            {
                int i = t.LastIndexOf(sep, StringComparison.Ordinal);
                if (i > 0) { t = t[..i].Trim(); break; }
            }
            if (t.Equals(Name, StringComparison.OrdinalIgnoreCase)) return "";
            return t.Length > 48 ? t[..48] + "…" : t;
        }
    }

    public static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalSeconds < 60) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours} h ago";
        return t.ToString("d MMM");
    }
}

/// <summary>
/// Some apps (Windows 11 Notepad and other Store apps, apps that open files from their own dialog) don't
/// have the open file in their command line. When the title names a file ("report.txt - Notepad"), look
/// for it in the app's working folder and in Windows' Recent items (where Explorer and the Open dialog
/// note what was opened), so it can be handed back to the app on reopen.
/// </summary>
internal static class Files
{
    public static string Guess(ClosedWindow e)
    {
        if (e.IsFolder || ProcessFacts.ArgumentsOf(e.CommandLine).Length > 0) return "";
        string name = e.Detail;
        if (name.Length < 3 || name.EndsWith('…') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "";
        string ext = Path.GetExtension(name);
        if (ext.Length < 2 || ext.Length > 6 || ext.Skip(1).Any(c => !char.IsLetterOrDigit(c))) return "";
        try
        {
            if (e.WorkingDir.Length > 0 && System.IO.File.Exists(Path.Combine(e.WorkingDir, name))) return Path.Combine(e.WorkingDir, name);
            string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Recent), name + ".lnk");
            if (!System.IO.File.Exists(lnk)) return "";
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            string target = (string)shell.CreateShortcut(lnk).TargetPath;
            return target.Length > 0 && System.IO.File.Exists(target) &&
                   Path.GetFileName(target).Equals(name, StringComparison.OrdinalIgnoreCase) ? target : "";
        }
        catch { return ""; }
    }
}

/// <summary>%APPDATA%\Reopen\closed.json: the "recently closed" stack, newest first. Local only.</summary>
internal sealed class ClosedList
{
    public List<ClosedWindow> Items { get; set; } = new();

    public static string FilePath => Path.Combine(Settings.Dir, "closed.json");

    public static ClosedList Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<ClosedList>(File.ReadAllText(FilePath), Settings.Opts) ?? new();
        }
        catch (Exception ex) { Log.Write($"closed list unreadable, starting fresh: {ex.Message}"); }
        return new();
    }

    DateTime _lastPush = DateTime.MinValue;
    string _lastExe = "";
    int _burst;

    /// <summary>
    /// Put a closed window on top. More windows of the same program closing within a second are usually
    /// that program taking its other windows down with it: they go under the one that closed first, so the
    /// key still brings back what you actually closed. Two different programs closing quickly are both you,
    /// so the newest goes on top as always.
    /// </summary>
    public void Push(ClosedWindow w)
    {
        bool sameBurst = (DateTime.Now - _lastPush).TotalMilliseconds < 1000 && w.Exe.Length > 0 &&
                         string.Equals(w.Exe, _lastExe, StringComparison.OrdinalIgnoreCase) && !w.IsFolder;
        _burst = sameBurst ? _burst + 1 : 0;
        _lastPush = DateTime.Now;
        _lastExe = w.Exe;
        Items.Insert(Math.Min(_burst, Items.Count), w);
        int keep = Settings.Current.KeepCount;
        if (Items.Count > keep) Items.RemoveRange(keep, Items.Count - keep);
        Write();
    }

    public void Remove(ClosedWindow w)
    {
        Items.Remove(w);
        Write();
    }

    public void Clear()
    {
        Items.Clear();
        Write();
    }

    public void Write()
    {
        try
        {
            Directory.CreateDirectory(Settings.Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Settings.Opts));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) { Log.Write($"couldn't save the closed list: {ex.Message}"); }
    }
}
