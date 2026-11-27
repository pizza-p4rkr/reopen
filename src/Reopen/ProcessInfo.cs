using System.Runtime.InteropServices;
using System.Text;
using static Reopen.Native;

namespace Reopen;

/// <summary>
/// What Reopen can learn about a running process so it can start it again later: its exe, its command line,
/// the folder it was working in, whether it's a packaged (Store) app, and whether it runs elevated. All of it
/// has to be read while the process is alive. Stays on this PC (closed.json); never logged.
/// </summary>
internal sealed class ProcessFacts
{
    public string Exe = "";
    public string CommandLine = "";
    public string WorkingDir = "";
    public string AppId = "";          // AppUserModelID for packaged apps
    public bool Elevated;
    public bool Readable;              // false: protected or elevated beyond our reach

    /// <summary>
    /// Reopen itself runs as administrator (UAC off, Windows Sandbox, or started "as administrator"). Then
    /// elevated apps can be read and restarted without a prompt, so they count like any other.
    /// </summary>
    public static readonly bool SelfElevated = Environment.IsPrivilegedProcess;

    public static ProcessFacts Read(uint pid)
    {
        var f = new ProcessFacts();
        IntPtr p = OpenProcess(PROCESS_QUERY_LIMITED, false, pid);
        if (p == IntPtr.Zero) return f;
        try
        {
            var sb = new StringBuilder(1024);
            int n = sb.Capacity;
            if (QueryFullProcessImageName(p, 0, sb, ref n)) f.Exe = sb.ToString();
            if (!OpenProcessToken(p, TOKEN_QUERY, out IntPtr token)) return f;   // elevated or protected: can't read
            try { f.Elevated = GetTokenInformation(token, TokenElevation, out int e, 4, out _) && e != 0; }
            finally { CloseHandle(token); }
            f.CommandLine = CommandLineOf(p);
            int len = 0;
            if (GetApplicationUserModelId(p, ref len, null) == 122 /* ERROR_INSUFFICIENT_BUFFER */ && len > 0)
            {
                var id = new StringBuilder(len);
                if (GetApplicationUserModelId(p, ref len, id) == 0) f.AppId = id.ToString();
            }
            f.Readable = f.Exe.Length > 0;
        }
        catch { }
        finally { CloseHandle(p); }
        f.WorkingDir = WorkingDirOf(pid);
        return f;
    }

    static string CommandLineOf(IntPtr p)
    {
        int size = 4096;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                int st = NtQueryInformationProcess(p, 60 /* ProcessCommandLineInformation */, buf, size, out int need);
                if (st == unchecked((int)0xC0000004) /* length mismatch */ && need > size) { size = need; continue; }
                if (st != 0) return "";
                int length = (ushort)Marshal.ReadInt16(buf);
                IntPtr text = Marshal.ReadIntPtr(buf, IntPtr.Size);
                return length > 0 ? Marshal.PtrToStringUni(text, length / 2) : "";
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return "";
    }

    /// <summary>The process's current folder, read from its process parameters (best effort).</summary>
    static string WorkingDirOf(uint pid)
    {
        IntPtr p = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (p == IntPtr.Zero) return "";
        try
        {
            IsWow64Process(p, out bool wow);
            if (wow)
            {
                IntPtr peb32 = IntPtr.Zero;
                IntPtr box = Marshal.AllocHGlobal(IntPtr.Size);
                try
                {
                    if (NtQueryInformationProcess(p, 26 /* ProcessWow64Information */, box, IntPtr.Size, out _) != 0) return "";
                    peb32 = Marshal.ReadIntPtr(box);
                }
                finally { Marshal.FreeHGlobal(box); }
                if (peb32 == IntPtr.Zero) return "";
                long pars = ReadU32(p, peb32 + 0x10);
                if (pars == 0) return "";
                int len = ReadU16(p, (IntPtr)(pars + 0x24));
                long text = ReadU32(p, (IntPtr)(pars + 0x28));
                return ReadString(p, (IntPtr)text, len);
            }
            else
            {
                var pbi = new PROCESS_BASIC_INFORMATION();
                if (NtQueryInformationProcess(p, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) != 0) return "";
                long pars = ReadI64(p, pbi.PebBaseAddress + 0x20);
                if (pars == 0) return "";
                int len = ReadU16(p, (IntPtr)(pars + 0x38));
                long text = ReadI64(p, (IntPtr)(pars + 0x40));
                return ReadString(p, (IntPtr)text, len);
            }
        }
        catch { return ""; }
        finally { CloseHandle(p); }
    }

    static byte[]? Bytes(IntPtr p, IntPtr at, int n)
    {
        if (n <= 0 || n > 65536) return null;
        var b = new byte[n];
        return ReadProcessMemory(p, at, b, n, out IntPtr got) && got == n ? b : null;
    }
    static int ReadU16(IntPtr p, IntPtr at) => Bytes(p, at, 2) is { } b ? BitConverter.ToUInt16(b) : 0;
    static long ReadU32(IntPtr p, IntPtr at) => Bytes(p, at, 4) is { } b ? BitConverter.ToUInt32(b) : 0;
    static long ReadI64(IntPtr p, IntPtr at) => Bytes(p, at, 8) is { } b ? BitConverter.ToInt64(b) : 0;
    static string ReadString(IntPtr p, IntPtr at, int len)
    {
        if (at == IntPtr.Zero || Bytes(p, at, len) is not { } b) return "";
        string s = Encoding.Unicode.GetString(b).TrimEnd('\\');
        return s.EndsWith(':') ? s + "\\" : s;      // "C:" → "C:\"
    }

    static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "cmd", "powershell", "pwsh", "WindowsTerminal", "OpenConsole", "conhost", "svchost", "sihost",
        "services", "wininit", "winlogon", "RuntimeBroker", "Switchboard", "HaloDesk", "Reopen",
    };

    /// <summary>
    /// The program that started this one, when it's the same app: still running, started earlier, and its
    /// exe sits in the same folder or one above (Steam\steam.exe over Steam\bin\cef\…\steamwebhelper.exe).
    /// Null when this one is the app itself.
    /// </summary>
    public static (uint pid, ProcessFacts facts)? AppParent(uint pid, string exe)
    {
        uint parent = ParentOf(pid, out long childStart);
        if (parent == 0 || exe.Length == 0) return null;
        if (ParentOf(parent, out long parentStart) == uint.MaxValue || parentStart == 0 || parentStart > childStart) return null;
        var p = Read(parent);
        if (!p.Readable || (p.Elevated && !ProcessFacts.SelfElevated) || Shells.Contains(Path.GetFileNameWithoutExtension(p.Exe))) return null;
        string pDir = Path.GetDirectoryName(p.Exe) ?? "", cDir = Path.GetDirectoryName(exe) ?? "";
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (pDir.Length == 0 || pDir.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) return null;
        bool sameApp = cDir.Equals(pDir, StringComparison.OrdinalIgnoreCase) ||
                       cDir.StartsWith(pDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        return sameApp ? (parent, p) : null;
    }

    /// <summary>Who started a process (0 if unknown, uint.MaxValue if it can't be opened) and when it started.</summary>
    static uint ParentOf(uint pid, out long start)
    {
        start = 0;
        IntPtr p = OpenProcess(PROCESS_QUERY_LIMITED, false, pid);
        if (p == IntPtr.Zero) return uint.MaxValue;
        try
        {
            if (GetProcessTimes(p, out start, out _, out _, out _) == false) start = 0;
            var pbi = new PROCESS_BASIC_INFORMATION();
            if (NtQueryInformationProcess(p, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) != 0) return 0;
            return (uint)pbi.InheritedFromUniqueProcessId.ToInt64();
        }
        finally { CloseHandle(p); }
    }

    /// <summary>Everything after the program itself in a command line ("C:\x\a.exe" -b c → -b c).</summary>
    public static string ArgumentsOf(string commandLine)
    {
        string s = commandLine.TrimStart();
        if (s.Length == 0) return "";
        int end;
        if (s[0] == '"')
        {
            end = s.IndexOf('"', 1);
            end = end < 0 ? s.Length : end + 1;
        }
        else
        {
            end = s.IndexOf(' ');
            if (end < 0) end = s.Length;
        }
        string args = s[end..].Trim();
        // Store apps and COM servers get tokens from Windows rather than arguments from you (Notepad's
        // /SESSION:… points at a session that's gone once it closed): those mean "no arguments".
        foreach (var token in new[] { "/SESSION:", "-ServerName:", "-Embedding", "/Embedding", "/factory,", "-ToastActivated" })
            if (args.StartsWith(token, StringComparison.OrdinalIgnoreCase)) return "";
        return args;
    }
}
