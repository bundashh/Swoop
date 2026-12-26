using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Swoop.Desktop;

/// <summary>A launchable Start-menu entry. Target is a .lnk/.url file, or an AppsFolder id when Packaged.</summary>
public sealed record AppEntry(string Name, string Target, bool Packaged = false, string? LinkTarget = null);

public sealed class AppControl : IApps, IWindowProbe, ICancellableApps
{
    const int MinScore = 350;
    static readonly TimeSpan LaunchWait = TimeSpan.FromSeconds(6);

    volatile IReadOnlyList<AppEntry> _index = [];
    readonly ManualResetEventSlim _indexed = new();

    public AppControl()
    {
        var thread = new Thread(BuildIndex) { IsBackground = true, Name = "swoop-app-index" };
        thread.SetApartmentState(ApartmentState.STA); // the shell COM objects need it
        thread.Start();
    }

    public nint ForegroundWindow => GetForegroundWindow();

    /// <summary>Top to bottom in z-order.</summary>
    public IReadOnlyList<WindowInfo> Windows()
    {
        var list = new List<WindowInfo>();
        var processes = new Dictionary<uint, string>();
        nint foreground = GetForegroundWindow(), shell = GetShellWindow();
        var buffer = new char[512];
        EnumWindows((h, _) =>
        {
            if (h == shell || !IsWindowVisible(h)) return true;
            long style = GetWindowLongPtr(h, -20);
            bool appWindow = (style & 0x40000) != 0;
            if (!appWindow && (style & (0x80 | 0x08000000)) != 0) return true; // tool or no-activate
            if (DwmGetWindowAttribute(h, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == Environment.ProcessId) return true;
            int length = GetWindowText(h, buffer, buffer.Length);
            if (length == 0) return true;
            var kind = ClassName(h);
            if (kind is "Progman" or "WorkerW" or "Shell_TrayWnd") return true;
            // Store apps are framed by a host process; name them after the process that owns the content.
            if (kind == "ApplicationFrameWindow") pid = ContentProcess(h, pid);
            if (!processes.TryGetValue(pid, out var process)) processes[pid] = process = ProcessName(pid);
            list.Add(new WindowInfo(h, new string(buffer, 0, length), process, h == foreground, IsIconic(h)));
            return true;
        }, 0);
        return list;
    }

    public bool Focus(string titleOrApp, out string result)
    {
        var window = BestWindow(titleOrApp ?? "", Windows());
        if (window is null) { result = $"no window matching '{titleOrApp}'"; return false; }
        return Bring(window, out result);
    }

    public Rectangle? Bounds(nint window) =>
        window != 0 && !IsIconic(window) && GetWindowRect(window, out var r) && r.Right > r.Left && r.Bottom > r.Top
            ? System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : null;

    public string ProcessName(nint window)
    {
        if (window == 0 || GetWindowThreadProcessId(window, out uint pid) == 0) return "";
        if (ClassName(window) == "ApplicationFrameWindow") pid = ContentProcess(window, pid);
        return ProcessName(pid);
    }

    public bool Open(string name, out string result) => Open(name, default, out result);

    public bool Open(string name, CancellationToken ct, out string result)
    {
        var query = (name ?? "").Trim();
        if (query.Length == 0 || !IsAppName(query))
        {
            result = $"'{query}' is not an app name; paths, URLs and commands are never run";
            return false;
        }

        var windows = Windows();
        var running = BestRunning(query, windows);
        if (running != null) return Bring(running, out result);

        try { _indexed.Wait(TimeSpan.FromSeconds(3), ct); }
        catch (OperationCanceledException) { result = "stopped"; return false; }
        var entry = Best(query, _index);
        if (entry is null) { result = $"no app named '{query}'"; return false; }

        running = BestRunning(entry.Name, windows);
        if (running != null) return Bring(running, out result);

        if (ct.IsCancellationRequested) { result = "stopped"; return false; }
        return Launch(entry, windows, ct, out result);
    }

    static bool Bring(WindowInfo window, out string result)
    {
        bool ok = Activate(window.Handle);
        result = ok ? $"focused {window.Title}" : $"Windows would not let '{window.Title}' come to the front";
        result = WithElevation(result, Elevation.IsAbove(window.Handle));
        return ok;
    }

    /// <summary>The warning goes first: the agent shortens long results from the end.</summary>
    public static string WithElevation(string result, bool elevated) =>
        elevated ? $"runs as administrator, Swoop cannot click or type in it: {result}" : result;

    bool Launch(AppEntry entry, IReadOnlyList<WindowInfo> before, CancellationToken ct, out string result)
    {
        var old = before.Select(w => w.Handle).ToHashSet();
        nint previous = GetForegroundWindow();
        try
        {
            InputDriver.Nudge();
            AllowSetForegroundWindow(-1); // the new app may take the foreground
            var start = entry.Packaged
                ? new ProcessStartInfo("explorer.exe", $"\"shell:AppsFolder\\{entry.Target}\"")
                : new ProcessStartInfo(entry.Target) { UseShellExecute = true };
            using var process = Process.Start(start);
        }
        catch (Exception e)
        {
            result = $"could not start {entry.Name}: {e.Message}";
            return false;
        }

        // Wait for its window, so that typing which follows "open" lands in the new app.
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < LaunchWait)
        {
            // Stopped: the owner is doing something else now, and a window pulled forward would take their keystrokes.
            if (ct.WaitHandle.WaitOne(40))
            {
                result = $"started {entry.Name}; stopped before its window came up";
                return true;
            }
            var now = Windows();
            var fresh = now.Where(w => !old.Contains(w.Handle)).ToList();
            // A single-instance app may just raise a window it already had (or hid under another title).
            var window = BestRunning(entry.Name, fresh) ?? BestWindow(entry.Name, fresh)
                ?? fresh.FirstOrDefault(w => w.IsForeground)
                ?? BestWindow(entry.Name, now.Where(w => w.IsForeground && w.Handle != previous));
            if (window is null || ct.IsCancellationRequested) continue;
            bool front = Activate(window.Handle);
            // The agent waits for the window to stop changing before typing into it, so there is no extra pause here.
            result = front ? $"started {entry.Name}" : $"started {entry.Name}, but it did not come to the front";
            result = WithElevation(result, Elevation.IsAbove(window.Handle));
            return true;
        }
        result = $"started {entry.Name}, but no window has appeared yet";
        return true;
    }

    static bool Activate(nint window)
    {
        nint popup = GetLastActivePopup(window); // a modal dialog must get the focus, not its disabled owner
        if (popup != 0 && popup != window && IsWindowVisible(popup)) window = popup;
        if (IsIconic(window)) ShowWindowAsync(window, 9);
        if (Ready(GetForegroundWindow(), window, IsIconic(window))) return true;

        InputDriver.Nudge();
        SetForegroundWindow(window);
        if (WaitForeground(window, 100)) return true;

        // Share input state with the current foreground thread, which is allowed to hand focus over.
        uint me = GetCurrentThreadId();
        nint current = GetForegroundWindow();
        uint other = current == 0 || IsHungAppWindow(current) ? 0 : GetWindowThreadProcessId(current, out _);
        bool attached = other != 0 && other != me && AttachThreadInput(me, other, true);
        try
        {
            BringWindowToTop(window);
            SetForegroundWindow(window);
        }
        finally
        {
            if (attached) AttachThreadInput(me, other, false);
        }
        if (WaitForeground(window, 100)) return true;

        SwitchToThisWindow(window, true);
        return WaitForeground(window, 200);
    }

    static bool WaitForeground(nint window, int ms)
    {
        var clock = Stopwatch.StartNew();
        while (!Ready(GetForegroundWindow(), window, IsIconic(window)))
        {
            if (clock.ElapsedMilliseconds >= ms) return false;
            Thread.Sleep(10);
        }
        return true;
    }

    /// <summary>A minimized window can be the foreground one while its restore is pending; keys sent then are lost.</summary>
    public static bool Ready(nint foreground, nint window, bool minimized) => foreground == window && !minimized;

    // ---- index ----

    void BuildIndex()
    {
        try
        {
            var files = StartMenuFiles();
            _index = files; // names are usable while targets and packaged apps are still being read
            var all = new List<AppEntry>(ResolveLinks(files));
            _index = [.. all];
            all.AddRange(PackagedApps());
            _index = all;
        }
        catch (Exception e) { Console.Error.WriteLine($"app index: {e.Message}"); }
        finally { _indexed.Set(); }
    }

    static List<AppEntry> StartMenuFiles()
    {
        var list = new List<AppEntry>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
        {
            var root = Environment.GetFolderPath(folder);
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, "*", options))
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext == ".lnk" || ext == ".url" && IsGameLink(file))
                    list.Add(new AppEntry(Path.GetFileNameWithoutExtension(file), file));
            }
        }
        return list;
    }

    /// <summary>Start-menu .url files are web links, except the ones game launchers create for installed games.</summary>
    static bool IsGameLink(string file)
    {
        try
        {
            var url = File.ReadLines(file).FirstOrDefault(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))?[4..];
            return url != null && (url.StartsWith("steam://rungameid/", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("com.epicgames.launcher://apps/", StringComparison.OrdinalIgnoreCase));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    static IEnumerable<AppEntry> ResolveLinks(List<AppEntry> files)
    {
        dynamic? shell = Type.GetTypeFromProgID("WScript.Shell") is { } t ? Activator.CreateInstance(t) : null;
        foreach (var entry in files)
        {
            string? target = null;
            if (shell != null && entry.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                try { target = (string)shell!.CreateShortcut(entry.Target).TargetPath; }
                catch (Exception e) when (e is COMException or ArgumentException or IOException or UnauthorizedAccessException) { }
            }
            yield return entry with { LinkTarget = target };
        }
    }

    static List<AppEntry> PackagedApps()
    {
        var list = new List<AppEntry>();
        try
        {
            if (Type.GetTypeFromProgID("Shell.Application") is not { } type) return list;
            dynamic shell = Activator.CreateInstance(type)!;
            foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
            {
                string name = item.Name, id = item.Path;
                if (!id.Contains("://") && !id.Contains('"'))
                    list.Add(new AppEntry(name, id, true, id));
            }
        }
        catch (Exception e) { Console.Error.WriteLine($"app index (packaged): {e.Message}"); }
        return list;
    }

    // ---- matching (pure) ----

    /// <summary>False for anything shaped like a path, URL or command line.</summary>
    public static bool IsAppName(string name) =>
        name.Length is > 0 and <= 80
        && name.IndexOfAny(['\\', '"', '|', '<', '>', '%', '\r', '\n']) < 0
        && !name.Contains("://") && !name.Contains("&&")
        && !name.StartsWith('/') && !name.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        && !(name.Length > 1 && name[1] == ':');

    static readonly Dictionary<string, string> Spoken = new()
    {
        ["vscode"] = "visual studio code", ["vs code"] = "visual studio code", ["explorer"] = "file explorer",
        ["files"] = "file explorer", ["cmd"] = "command prompt", ["ms paint"] = "paint", ["calc"] = "calculator",
    };

    /// <summary>App name to the process names it runs as, for apps whose two names differ.</summary>
    static readonly Dictionary<string, string[]> Processes = new()
    {
        ["chrome"] = ["chrome"], ["google chrome"] = ["chrome"], ["firefox"] = ["firefox"], ["mozilla firefox"] = ["firefox"],
        ["edge"] = ["msedge"], ["microsoft edge"] = ["msedge"], ["visual studio code"] = ["code"],
        ["word"] = ["winword"], ["microsoft word"] = ["winword"], ["excel"] = ["excel"], ["microsoft excel"] = ["excel"],
        ["powerpoint"] = ["powerpnt"], ["microsoft powerpoint"] = ["powerpnt"], ["outlook"] = ["outlook", "olk"],
        ["command prompt"] = ["cmd"], ["terminal"] = ["windowsterminal"], ["task manager"] = ["taskmgr"],
        ["calculator"] = ["calculatorapp"], ["settings"] = ["systemsettings"], ["paint"] = ["mspaint"],
        ["teams"] = ["ms teams", "teams"], ["microsoft teams"] = ["ms teams", "teams"],
    };

    static readonly string[] Vendors = ["microsoft", "google", "mozilla", "adobe"];
    static readonly string[] JunkWords =
        ["help", "readme", "documentation", "docs", "manual", "manuals", "website", "web", "license", "faq", "support", "release"];
    static readonly string[] JunkExtensions = [".chm", ".hlp", ".html", ".htm", ".txt", ".pdf", ".rtf", ".md", ".url"];

    /// <summary>Lower-case words without accents or punctuation ('+' and '#' stay: Notepad++, C#).</summary>
    static string[] Words(string text)
    {
        var s = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format) continue;
            if (char.IsLetterOrDigit(c) || c is '+' or '#') s.Append(char.ToLowerInvariant(c));
            else if (c != '\'') s.Append(' ');
        }
        return s.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    static string Canonical(string query)
    {
        var joined = string.Join(' ', Words(query));
        return Spoken.GetValueOrDefault(joined, joined);
    }

    /// <summary>How well a spoken or typed name fits a title; 0 = not at all, 1000 = exactly.</summary>
    public static int Score(string query, string name)
    {
        var q = Words(Canonical(query));
        var n = Words(name);
        if (q.Length == 0 || n.Length == 0) return 0;
        int score = ScoreWords(q, n);
        if (n.Length > 1 && Vendors.Contains(n[0])) score = Math.Max(score, ScoreWords(q, n[1..]) - 20);
        return score;
    }

    static int ScoreWords(string[] q, string[] n)
    {
        string a = string.Concat(q), b = string.Concat(n);
        if (q.SequenceEqual(n)) return 1000;
        if (a == b) return 970;
        // Shorter names win ties; version numbers do not make a name longer.
        int extra = Math.Clamp(n.Where(w => !w.All(char.IsAsciiDigit)).Sum(w => w.Length) - a.Length, 0, 99);
        if (n.Length >= q.Length && q.Select((w, i) => n[i].StartsWith(w, StringComparison.Ordinal)).All(x => x))
            return 850 - extra;
        if (Abbreviates(q, 0, n, 0)) return 700 - extra;
        if (a.Length >= 4 && b.Contains(a, StringComparison.Ordinal)) return 550 - extra;
        int allowed = a.Length >= 8 ? 2 : a.Length >= 5 ? 1 : 0;
        if (allowed > 0 && Math.Abs(a.Length - b.Length) <= allowed && Distance(a, b) <= allowed) return 500;
        return 0;
    }

    /// <summary>Every query word is, in order, the start of a name word or the initials of several ("vs" = Visual Studio).</summary>
    static bool Abbreviates(string[] q, int i, string[] n, int j)
    {
        if (i == q.Length) return true;
        for (int k = j; k < n.Length; k++)
        {
            if (n[k].StartsWith(q[i], StringComparison.Ordinal) && Abbreviates(q, i + 1, n, k + 1)) return true;
            int length = q[i].Length;
            if (length >= 2 && k + length <= n.Length && Enumerable.Range(0, length).All(x => n[k + x][0] == q[i][x])
                && Abbreviates(q, i + 1, n, k + length)) return true;
        }
        return false;
    }

    static int Distance(string a, string b)
    {
        var row = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) row[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[b.Length];
    }

    static bool IsUninstaller(AppEntry e) =>
        Words(e.Name).Any(w => w.StartsWith("uninstall") || w == "uninst")
        || e.LinkTarget is { } t && Path.GetFileName(t) is var f
            && (f.StartsWith("unins", StringComparison.OrdinalIgnoreCase) || f.StartsWith("uninstall", StringComparison.OrdinalIgnoreCase));

    /// <summary>The entry to launch for a name, or null. Uninstallers are only ever chosen when asked for by that word.</summary>
    public static AppEntry? Best(string query, IEnumerable<AppEntry> entries)
    {
        var asked = Words(Canonical(query));
        bool uninstall = asked.Any(w => w.StartsWith("uninstall"));
        AppEntry? best = null;
        int bestScore = MinScore - 1;
        foreach (var entry in entries)
        {
            if (entry.LinkTarget is { } link && link.Contains("://")) continue;
            if (!uninstall && IsUninstaller(entry)) continue;
            int score = Score(query, entry.Name);
            if (score < MinScore) continue;
            // Help files and web links lose to any real program, but stay reachable when nothing else fits.
            bool junk = Words(entry.Name).Any(w => JunkWords.Contains(w) && !asked.Contains(w))
                || entry.LinkTarget is { Length: > 0 } t && JunkExtensions.Contains(Path.GetExtension(t).ToLowerInvariant());
            if (junk) score = Math.Max(MinScore, score - 500);
            if (score > bestScore) (best, bestScore) = (entry, score);
        }
        return best;
    }

    /// <summary>The window to bring forward for a title or app name; the topmost wins a tie.</summary>
    public static WindowInfo? BestWindow(string query, IEnumerable<WindowInfo> windows)
    {
        var wanted = Canonical(query);
        if (wanted.Length == 0) return null;
        return windows
            .Select(w => (w, score: Math.Max(RunningScore(wanted, w), Math.Max(Score(query, w.Title), Score(query, w.ProcessName)))))
            .Where(x => x.score >= 400)
            .OrderByDescending(x => x.score) // stable: z-order breaks ties
            .Select(x => x.w).FirstOrDefault();
    }

    /// <summary>A window that clearly is this app (stricter than BestWindow, so "open x" does not land on a page about x).</summary>
    public static WindowInfo? BestRunning(string name, IEnumerable<WindowInfo> windows)
    {
        var wanted = Canonical(name);
        if (wanted.Length == 0) return null;
        return windows.Select(w => (w, score: RunningScore(wanted, w)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .Select(x => x.w).FirstOrDefault();
    }

    static int RunningScore(string wanted, WindowInfo window)
    {
        var process = string.Join(' ', Words(window.ProcessName));
        if (process.Replace(" ", "") == wanted.Replace(" ", "")
            || Processes.TryGetValue(wanted, out var names) && names.Contains(process)) return 1000;
        if (string.Join(' ', Words(window.Title)) == wanted) return 950;
        // "Untitled - Notepad", "Page — Mozilla Firefox": the app name is the last part of the title.
        var parts = window.Title.Split([" - ", " — ", " – "], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return 0;
        var last = Words(parts[^1]);
        if (last.Length > 1 && Vendors.Contains(last[0]) && string.Join(' ', last[1..]) == wanted) return 900;
        return string.Join(' ', last) == wanted ? 900 : 0;
    }

    // ---- native ----

    static string ClassName(nint window)
    {
        var buffer = new char[256];
        return new string(buffer, 0, GetClassName(window, buffer, buffer.Length));
    }

    static uint ContentProcess(nint frame, uint host)
    {
        uint found = host;
        EnumChildWindows(frame, (child, _) =>
        {
            GetWindowThreadProcessId(child, out uint pid);
            if (pid == host) return true;
            found = pid;
            return false;
        }, 0);
        return found;
    }

    static string ProcessName(uint pid)
    {
        nint process = OpenProcess(0x1000, false, pid); // works for elevated processes too
        if (process == 0) return "";
        try
        {
            var buffer = new char[1024];
            int size = buffer.Length;
            return QueryFullProcessImageName(process, 0, buffer, ref size)
                ? Path.GetFileNameWithoutExtension(new string(buffer, 0, size)) : "";
        }
        finally { CloseHandle(process); }
    }

    delegate bool EnumProc(nint window, nint param);

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, nint param);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint parent, EnumProc proc, nint param);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint window, [Out] char[] text, int max);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, [Out] char[] text, int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern nint GetLastActivePopup(nint window);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(nint window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] static extern void SwitchToThisWindow(nint window, bool altTab);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(nint process, uint flags, [Out] char[] name, ref int size);
}
