using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

[assembly: InternalsVisibleTo("Swoop.Tests")]

namespace Swoop.Desktop;

/// <summary>
/// UI Automation reader over the raw COM vtables: one filtered FindAllBuildCache per window, no live element
/// references. Each window is read on its own throwaway thread, so a provider that hangs only loses its own
/// elements; Read never waits past its budget.
/// </summary>
public sealed unsafe class UiTree : IUiTree, IUiProbe
{
    const int NameLimit = 80;
    const int Button = 50000, CheckBox = 50002, ComboBox = 50003, Edit = 50004, Link = 50005, Image = 50006,
        ListItem = 50007, MenuItem = 50011, Radio = 50013, Slider = 50015, Spinner = 50016, TabItem = 50019,
        Text = 50020, TreeItem = 50024, DataItem = 50029, Document = 50030, SplitButton = 50031, HeaderItem = 50035,
        WindowType = 50032, Pane = 50033;
    const int SlowLimitMs = 900, CacheMs = 5000;

    internal enum Source { Window, Popup, Taskbar }

    internal readonly record struct Raw(int Type, string Name, string? Value, Rectangle Bounds,
        bool Enabled = true, bool Focused = false, bool Password = false, Source From = Source.Window);

    sealed class Job(nint hwnd, Source source, long deadline)
    {
        public readonly nint Hwnd = hwnd;
        public readonly Source From = source;
        public readonly long Deadline = deadline;
        public readonly long Started = Environment.TickCount64;
        public readonly ManualResetEventSlim Done = new();
        public volatile List<Raw>? Result;
    }

    // Threads still inside a call, per window: an app that never answers gets at most two.
    static readonly ConcurrentDictionary<nint, int> Busy = new();
    static readonly ConcurrentDictionary<uint, int> Woken = new();   // per Chromium process: full waits spent
    static readonly ConcurrentDictionary<nint, List<Raw>> TaskbarCache = new();
    static readonly Lazy<Com> Uia = new(() => new Com());
    static readonly ConcurrentDictionary<nint, Job> Latest = new();
    static readonly ConcurrentDictionary<nint, int> Took = new();   // how long the last finished read of a window needed
    // The last answer of a window, which may have arrived after anyone stopped waiting for it.
    static readonly ConcurrentDictionary<nint, (List<Raw> Raw, Rectangle Bounds, string Title, long At)> Seen = new();
    static int _probing;
    static readonly ConcurrentDictionary<nint, bool> Walking = new();   // at most one walk per window
    long _changedAt;

    public void Changed() => Volatile.Write(ref _changedAt, Environment.TickCount64);

    public UiTree() : this(wake: true) { }

    /// <summary>Warm up off the caller's thread. With wake, open browsers start building their trees now, not on the first request.</summary>
    internal UiTree(bool wake) => StartThread(() =>
    {
        try
        {
            _ = Uia.Value;
            if (!wake) return;
            var pids = new HashSet<uint>();
            EnumWindows((h, _) =>
            {
                if (IsWindowVisible(h) && !IsIconic(h) && !IsCloaked(h) && !IsHungAppWindow(h) && IsChromium(h)
                    && GetWindowThreadProcessId(h, out uint pid) != 0 && pids.Add(pid))
                    Start(h, Source.Window, Environment.TickCount64 + 1500);
                return pids.Count < 6;
            }, 0);
        }
        catch { /* Read reports nothing if UI Automation is unavailable */ }
    });

    public IReadOnlyList<UiElement> Read(nint window, Rectangle monitor, int maxElements, TimeSpan budget)
    {
        var clock = Stopwatch.StartNew();
        // A window that is slow but answers gets longer; one that does not answer at all never finishes a read.
        bool stretched = Took.TryGetValue(window, out int needed) && needed > budget.TotalMilliseconds;
        if (stretched)
            budget = TimeSpan.FromMilliseconds(Math.Max(budget.TotalMilliseconds, Math.Min(needed * 1.25, SlowLimitMs)));
        long deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds, changed = Volatile.Read(ref _changedAt);
        TimeSpan Left(double until) => TimeSpan.FromMilliseconds(Math.Max(0, until - clock.Elapsed.TotalMilliseconds));
        double limit = Math.Max(0, budget.TotalMilliseconds - 8);   // leaves time to arrange the result

        var jobs = new List<Job>();
        var popupRects = new Dictionary<Job, Rectangle>();
        var windowRect = Rectangle.Empty;
        Job? whole = null;
        if (window != 0 && IsWindow(window) && !IsHungAppWindow(window))
        {
            windowRect = Bounds(window);
            Add(whole = Start(window, Source.Window, deadline, changed));
            foreach (var popup in Popups(window))
                if (Start(popup, Source.Popup, deadline) is { } job) { jobs.Add(job); popupRects[job] = Bounds(popup); }
        }
        void Add(Job? job) { if (job != null) jobs.Add(job); }

        // A full-screen app hides the taskbar. (The desktop also spans the monitor, but hides nothing.)
        nint tray = windowRect.Contains(monitor) && ClassName(window) is not ("Progman" or "WorkerW") ? 0 : Taskbar(monitor);
        if (tray == window) tray = 0;
        var taskbar = tray != 0 && !IsHungAppWindow(tray) ? Start(tray, Source.Taskbar, deadline) : null;

        // A big window's one query can outlast the budget, and until it ends it says nothing. So walk the window too,
        // element by element: what that has found by the limit is better than an empty list.
        ConcurrentQueue<Raw>? walked = null;
        if (whole != null && !whole.Done.Wait(Left(limit * (stretched ? 0.75 : 0.6))) && whole.Result == null)
            walked = Walk(window, deadline - 8);
        foreach (var job in jobs) job.Done.Wait(Left(limit));
        // The taskbar is a bonus: it may not stretch a fast read by much. Its last answer stands in if it is late.
        taskbar?.Done.Wait(Left(jobs.Count == 0 ? limit : Math.Min(limit, 90)));

        var raw = new List<Raw>();
        var covers = new List<Rectangle>();
        // Late this time: what it said last still holds if nothing has been done to it since.
        if (windowRect != Rectangle.Empty && !jobs.Any(j => j.Hwnd == window && j.Result != null)
            && Seen.TryGetValue(window, out var seen) && seen.At >= changed && Environment.TickCount64 - seen.At < CacheMs
            && seen.Bounds == windowRect && seen.Title == Title(window))
        {
            jobs.RemoveAll(j => j.Hwnd == window);
            var stand = new Job(window, Source.Window, deadline) { Result = seen.Raw };
            jobs.Insert(0, stand);
        }
        // Nothing whole, now or from before: what the walk has so far.
        if (walked != null && !jobs.Any(j => j.Hwnd == window && j.Result != null))
        {
            jobs.RemoveAll(j => j.Hwnd == window);
            jobs.Insert(0, new Job(window, Source.Window, deadline) { Result = [.. walked] });
        }

        foreach (var job in jobs)
        {
            var found = job.Result;
            if (found == null) continue;
            var area = job.From == Source.Popup ? popupRects[job] : windowRect;
            int before = raw.Count;
            foreach (var r in found)
                if (area.Contains(Center(r.Bounds))) raw.Add(r);
            // A real menu hides what is under it; a tooltip or a window-sized overlay host must not.
            if (job.From == Source.Popup && (long)area.Width * area.Height * 10 < (long)windowRect.Width * windowRect.Height * 9
                && raw.Skip(before).Any(r => r.Type != Text))
                covers.Add(area);
        }
        if (covers.Count > 0)
            raw.RemoveAll(r => r.From == Source.Window && covers.Any(c => c.Contains(Center(r.Bounds))));

        if (tray != 0 && (taskbar?.Result ?? TaskbarCache.GetValueOrDefault(tray)) is { } bar) raw.AddRange(bar);

        return Arrange(raw, monitor, maxElements);
    }

    /// <summary>Filter, de-duplicate, keep the most useful, number in reading order.</summary>
    internal static List<UiElement> Arrange(List<Raw> raw, Rectangle monitor, int maxElements)
    {
        var items = new List<Raw>(raw.Count);
        var seen = new HashSet<(int, string, Rectangle)>();
        foreach (var r in raw)
        {
            if (r.Bounds.Width < 3 || r.Bounds.Height < 3 || !monitor.Contains(Center(r.Bounds))) continue;
            var name = Clean(r.Name);
            var value = r.Password || r.Value == null ? null : Clean(r.Value);
            if (name.Length == 0 && r.Type is not (Edit or ComboBox or CheckBox or Radio or Slider or Document)) continue;
            // Long prose is left to the screenshot; only short text names things.
            if (r.Type == Text && r.Name.Length > 100) continue;
            var item = r with { Name = name, Value = string.IsNullOrEmpty(value) || value == name ? null : value };
            if (seen.Add((item.Type, item.Name, item.Bounds))) items.Add(item);
        }

        // Labels that only repeat the control they sit on.
        var controls = items.Where(i => i.Type is not (Text or Image or Document)).ToList();
        items.RemoveAll(t => t.Type is Text or Image && controls.Any(c =>
            c.Bounds.Contains(Center(t.Bounds)) && c.Name.Contains(t.Name.TrimEnd('…'), StringComparison.OrdinalIgnoreCase)));

        // "Close" means nothing on its own when there are twelve tabs.
        var tabs = items.Where(i => i.Type == TabItem).ToList();
        for (int i = 0; i < items.Count; i++)
        {
            var b = items[i];
            if (b.Type != Button || !b.Name.StartsWith("Close", StringComparison.OrdinalIgnoreCase) || b.Name.Length > 16) continue;
            foreach (var tab in tabs)
                if (tab.Bounds.Contains(Center(b.Bounds))) { items[i] = b with { Name = Clean("Close tab " + tab.Name) }; break; }
        }

        var kept = items.OrderBy(Rank).ThenBy(i => i.Bounds.Y).ThenBy(i => i.Bounds.X).Take(Math.Max(0, maxElements))
            .OrderBy(i => Center(i.Bounds).Y).ToList();

        // Rows: things within a few pixels of each other vertically read left to right.
        for (int start = 0, end; start < kept.Count; start = end)
        {
            for (end = start + 1; end < kept.Count && Center(kept[end].Bounds).Y - Center(kept[start].Bounds).Y <= 12; end++) { }
            kept.Sort(start, end - start, Comparer<Raw>.Create((a, b) => a.Bounds.X.CompareTo(b.Bounds.X)));
        }

        return kept.Select((r, i) => new UiElement(i + 1, Role(r.Type), r.Name, r.Value, r.Bounds, r.Enabled, r.Focused, r.Password)).ToList();
    }

    static int Rank(Raw r)
    {
        int rank = r.Focused ? 0
            : r.Type == Text ? 6
            : r.From == Source.Taskbar ? 5
            : r.From == Source.Popup ? 1
            : r.Type is Edit or ComboBox or Document ? 1
            : r.Type is Button or TabItem or MenuItem or CheckBox or Radio or SplitButton ? 2
            : 3;
        return r.Enabled ? rank : rank + 4;
    }

    static string Role(int type) => type switch
    {
        Button or SplitButton => "button", CheckBox => "checkbox", ComboBox => "combobox", Edit => "edit",
        Link => "link", Image => "image", ListItem => "listitem", MenuItem => "menuitem", Radio => "radio",
        Slider => "slider", Spinner => "spinner", TabItem => "tab", Text => "text", TreeItem => "treeitem",
        DataItem => "item", Document => "document", HeaderItem => "header", Pane => "pane", WindowType => "window", _ => "control",
    };

    static Point Center(Rectangle r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

    static string Clean(string s)
    {
        var sb = new StringBuilder(Math.Min(s.Length, NameLimit + 1));
        bool space = false;
        foreach (var c in s)
        {
            // Private-use glyphs are icon fonts; format characters are bidi marks.
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = sb.Length > 0; continue; }
            if (c is >= '\uE000' and <= '\uF8FF' or '￼' or >= '​' and <= '‏') continue;
            if (space) sb.Append(' ');
            space = false;
            sb.Append(c);
            if (sb.Length > NameLimit) { sb.Length = NameLimit - 1; sb.Append('…'); break; }
        }
        return sb.ToString();
    }

    // ---- reading ----

    static Job? Start(nint hwnd, Source source, long deadline, long changed = 0)
    {
        // Two are already stuck: wait for the newer one rather than report nothing, unless input has been sent since.
        if (Busy.GetValueOrDefault(hwnd) >= 2) return Latest.TryGetValue(hwnd, out var pending) && pending.Started >= changed ? pending : null;
        Busy.AddOrUpdate(hwnd, 1, (_, n) => n + 1);
        var job = new Job(hwnd, source, deadline);
        Latest[hwnd] = job;
        StartThread(() => Run(job));
        return job;
    }

    static ConcurrentQueue<Raw>? Walk(nint hwnd, long deadline)
    {
        if (!Walking.TryAdd(hwnd, true)) return null;
        var found = new ConcurrentQueue<Raw>();
        StartThread(() =>
        {
            try { Uia.Value.Walk(hwnd, deadline, found); }
            catch { /* what was found stands */ }
            finally { Walking.TryRemove(hwnd, out _); }
        });
        return found;
    }

    // The two ways of reading a window, apart, so that they can be compared.
    internal static List<Raw> QueryWhole(nint window) => OnOwnThread(() => Uia.Value.Query(window, Source.Window));
    internal static List<Raw> WalkWhole(nint window, TimeSpan time) => OnOwnThread(() =>
    {
        var found = new ConcurrentQueue<Raw>();
        Uia.Value.Walk(window, Environment.TickCount64 + (long)time.TotalMilliseconds, found);
        return found.ToList();
    });

    static List<Raw> OnOwnThread(Func<List<Raw>> read)
    {
        List<Raw> result = [];
        var thread = new Thread(() => result = read()) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        return result;
    }

    public UiElement? Focused() => Ask(com => com.Focused() is { } r ? Element(r) : null, 150);

    public IReadOnlyList<UiElement> At(Point screen) => Ask(com => com.At(screen).Select(Element).ToList(), 250) ?? [];

    static UiElement Element(Raw r) => new(0, Role(r.Type), Clean(r.Name), r.Password || r.Value == null ? null : Clean(r.Value),
        r.Bounds, r.Enabled, r.Focused, r.Password);

    /// <summary>One question on a throwaway thread, like a read: a provider that hangs costs no more than the wait.</summary>
    static T? Ask<T>(Func<Com, T?> question, int milliseconds) where T : class
    {
        if (Volatile.Read(ref _probing) >= 3) return null;
        Interlocked.Increment(ref _probing);
        T? answer = null;
        var done = new ManualResetEventSlim();
        StartThread(() =>
        {
            try { answer = question(Uia.Value); }
            catch { /* unknown */ }
            finally
            {
                Interlocked.Decrement(ref _probing);
                done.Set();
            }
        });
        return done.Wait(milliseconds) ? answer : null;
    }

    static string Title(nint h)
    {
        char* buffer = stackalloc char[256];
        return new string(buffer, 0, Math.Max(0, InternalGetWindowText(h, buffer, 256)));
    }

    static void StartThread(ThreadStart body)
    {
        var thread = new Thread(body) { IsBackground = true, Name = "uia" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    static void Run(Job job)
    {
        try
        {
            var com = Uia.Value;
            if (job.From == Source.Window && IsChromium(job.Hwnd))
                ReadChromium(com, job);
            else
                job.Result = com.Query(job.Hwnd, job.From);
            if (job.From == Source.Taskbar && job.Result is { Count: > 0 } bar) TaskbarCache[job.Hwnd] = bar;
            if (job.From == Source.Window && job.Result is { } result)
            {
                Seen[job.Hwnd] = (result, Bounds(job.Hwnd), Title(job.Hwnd), job.Started);
                Took[job.Hwnd] = (int)(Environment.TickCount64 - job.Started);
                Forget();
            }
        }
        catch { /* a window that vanishes or refuses is simply not listed */ }
        finally
        {
            job.Done.Set();
            Latest.TryRemove(new(job.Hwnd, job));   // only a read still in flight is worth waiting on
            Busy.AddOrUpdate(job.Hwnd, 0, (_, n) => n - 1);
        }
    }

    // Old answers hold thousands of elements each and are of no further use.
    static void Forget()
    {
        if (Seen.Count <= 4) return;
        foreach (var (window, seen) in Seen)
            if (Environment.TickCount64 - seen.At >= CacheMs) Seen.TryRemove(window, out _);
    }

    // Chromium (and Electron) builds its tree only once someone asks, asynchronously: the first answers can hold
    // the toolbar and only part of the page. Wake it, then ask until it stops growing. Once a page has been seen the
    // process is not waited for again; a covered window shows no page, so that alone gets one more try.
    static void ReadChromium(Com com, Job job)
    {
        GetWindowThreadProcessId(job.Hwnd, out uint pid);
        int waits = Woken.GetValueOrDefault(pid);
        bool first = waits < 2, page = false;
        if (first) Wake(com, job.Hwnd);
        for (int previous = -1, same = 0; ;)
        {
            var found = com.Query(job.Hwnd, job.From);
            job.Result = found;
            same = found.Count == previous ? same + 1 : 0;
            previous = found.Count;
            // Some Electron apps never expose a document, so a long quiet spell also ends the wait.
            if (!first) break;
            page = HasPageContent(found);
            if (same >= (page ? 1 : 3) || Environment.TickCount64 + 60 >= job.Deadline) break;
            Thread.Sleep(60);
        }
        if (first) Woken[pid] = page ? 2 : waits + 1;
    }

    static bool IsChromium(nint h) => ClassName(h).StartsWith("Chrome_WidgetWin", StringComparison.Ordinal);

    static bool HasPageContent(List<Raw> found)
    {
        foreach (var doc in found)
            if (doc.Type == Document && found.Any(r => r.Type != Document && doc.Bounds.Contains(Center(r.Bounds))))
                return true;
        return false;
    }

    static void Wake(Com com, nint window)
    {
        // Object id 1 is what Chromium treats as "a screen reader is here".
        SendMessageTimeout(window, 0x003D, 0, 1, 0x0002, 50, out _);
        EnumChildWindows(window, (child, _) =>
        {
            if (ClassName(child) != "Chrome_RenderWidgetHostHWND") return true;
            SendMessageTimeout(child, 0x003D, 0, 1, 0x0002, 50, out _);
            com.Touch(child);
            return true;
        }, 0);
    }

    // ---- windows ----

    /// <summary>Menus, drop-downs and owned popups of the same process that sit above the window.</summary>
    static List<nint> Popups(nint window)
    {
        var found = new List<nint>();
        GetWindowThreadProcessId(window, out uint pid);
        EnumWindows((h, _) =>
        {
            if (h == window) return false;   // enumeration is top-down: the rest is underneath
            if (!IsWindowVisible(h) || GetWindowThreadProcessId(h, out uint p) == 0 || p != pid || IsCloaked(h)) return true;
            var r = Bounds(h);
            if (r.Width < 8 || r.Height < 8) return true;
            int style = (int)GetWindowLongPtr(h, -16);
            var cls = ClassName(h);
            if (cls == "tooltips_class32") return true;
            bool popup = (style & unchecked((int)0x80000000)) != 0 && (style & 0x00C00000) != 0x00C00000;
            if (popup || cls == "#32768" || Owns(window, h)) found.Add(h);
            return found.Count < 4;
        }, 0);
        return found;
    }

    static bool Owns(nint owner, nint h)
    {
        for (int i = 0; i < 8 && (h = GetWindow(h, 4)) != 0; i++)
            if (h == owner) return true;
        return false;
    }

    static nint Taskbar(Rectangle monitor)
    {
        foreach (var cls in (ReadOnlySpan<string>)["Shell_TrayWnd", "Shell_SecondaryTrayWnd"])
            for (nint h = 0; (h = FindWindowEx(0, h, cls, null)) != 0;)
                if (IsWindowVisible(h) && monitor.Contains(Center(Bounds(h)))) return h;
        return 0;
    }

    static Rectangle Bounds(nint h) => GetWindowRect(h, out var r) ? r.ToRectangle() : Rectangle.Empty;

    static bool IsCloaked(nint h) => DwmGetWindowAttribute(h, 14, out int cloaked, 4) == 0 && cloaked != 0;

    static string ClassName(nint h)
    {
        char* buffer = stackalloc char[64];
        int n = GetClassName(h, buffer, 64);
        return new string(buffer, 0, n);
    }

    // ---- COM ----

    /// <summary>The automation object, condition and cache request. All are free-threaded and live as long as the process.</summary>
    sealed class Com
    {
        const int PBounds = 30001, PType = 30003, PName = 30005, PFocus = 30008, PEnabled = 30010, PPassword = 30019,
            POffscreen = 30022, PInvokable = 30031, PValue = 30045, PSelected = 30079, PToggle = 30086;

        static readonly int[] Listed = [Button, CheckBox, ComboBox, Edit, Link, ListItem, MenuItem, Radio, Slider,
            Spinner, TabItem, Text, TreeItem, DataItem, Document, SplitButton, HeaderItem];

        readonly nint automation, condition, cache, full, walking, walker;

        public Com()
        {
            CoIncrementMTAUsage(out _);
            Guid clsid = new("e22ad333-b25f-460c-83d0-0581107395c9"), iid = new("34723aff-0c9d-49d0-9896-7ab52df8cd8a");
            nint p;
            Check(CoCreateInstance(&clsid, 0, 1, &iid, &p));
            automation = p;
            ((delegate* unmanaged<nint, uint, int>)Slot(p, 61))(p, 1000);   // ConnectionTimeout
            ((delegate* unmanaged<nint, uint, int>)Slot(p, 63))(p, 3000);   // TransactionTimeout

            var types = Listed;
            var any = stackalloc nint[types.Length + 1];
            for (int i = 0; i < types.Length; i++) any[i] = Property(PType, Variant.Int(types[i]));
            any[types.Length] = Property(PInvokable, Variant.Bool(true));   // clickable divs and custom controls
            nint or, and;
            Check(((delegate* unmanaged<nint, nint*, int, nint*, int>)Slot(p, 30))(p, any, types.Length + 1, &or));
            Check(((delegate* unmanaged<nint, nint, nint, nint*, int>)Slot(p, 25))(p, Property(POffscreen, Variant.Bool(false)), or, &and));
            condition = and;

            cache = Request(live: false);
            full = Request(live: true);   // walking to a parent needs a live reference
            walking = Request(live: true, POffscreen, PInvokable);   // what the condition asks, asked of each element
            nint w;
            Check(((delegate* unmanaged<nint, nint*, int>)Slot(p, 14))(p, &w));
            walker = w;
        }

        nint Request(bool live, params int[] also)
        {
            nint request;
            Check(((delegate* unmanaged<nint, nint*, int>)Slot(automation, 20))(automation, &request));
            foreach (int id in (int[])[PBounds, PType, PName, PFocus, PEnabled, PPassword, PValue, PSelected, PToggle, .. also])
                Check(((delegate* unmanaged<nint, int, int>)Slot(request, 3))(request, id));
            if (!live) Check(((delegate* unmanaged<nint, int, int>)Slot(request, 11))(request, 0));   // AutomationElementMode_None
            return request;
        }

        public Raw? Focused()
        {
            nint e;
            if (((delegate* unmanaged<nint, nint, nint*, int>)Slot(automation, 12))(automation, cache, &e) < 0 || e == 0) return null;
            try { return ReadElement(e, Source.Window); }
            finally { Release(e); }
        }

        /// <summary>The element at a point, then the controls around it.</summary>
        public List<Raw> At(Point point)
        {
            var found = new List<Raw>();
            nint e;
            if (((delegate* unmanaged<nint, Point, nint, nint*, int>)Slot(automation, 11))(automation, point, full, &e) < 0 || e == 0)
                return found;
            for (int up = 0; up < 4 && e != 0; up++)
            {
                var raw = ReadElement(e, Source.Window);
                if (up == 0 ? raw != null : raw is { Type: Button or SplitButton or MenuItem or Link or ListItem or TabItem or CheckBox })
                    found.Add(raw!.Value);
                nint parent = 0;
                if (raw is not { Type: WindowType or Document }
                    && ((delegate* unmanaged<nint, nint, nint, nint*, int>)Slot(walker, 9))(walker, e, full, &parent) < 0) parent = 0;
                Release(e);
                e = parent;
            }
            if (e != 0) Release(e);
            return found;
        }

        nint Property(int id, Variant value)
        {
            nint result;
            Check(((delegate* unmanaged<nint, int, Variant, nint*, int>)Slot(automation, 23))(automation, id, value, &result));
            return result;
        }

        nint Element(nint hwnd)
        {
            nint element;
            return ((delegate* unmanaged<nint, nint, nint*, int>)Slot(automation, 6))(automation, hwnd, &element) >= 0 ? element : 0;
        }

        public void Touch(nint hwnd)
        {
            nint element = Element(hwnd);
            if (element != 0) Release(element);
        }

        public List<Raw> Query(nint hwnd, Source source)
        {
            var list = new List<Raw>();
            nint root = Element(hwnd);
            if (root == 0) return list;
            nint array = 0;
            try
            {
                if (((delegate* unmanaged<nint, int, nint, nint, nint*, int>)Slot(root, 8))(root, 7, condition, cache, &array) < 0 || array == 0)
                    return list;
                int length;
                Check(((delegate* unmanaged<nint, int*, int>)Slot(array, 3))(array, &length));
                list.Capacity = Math.Min(length, 4000);
                for (int i = 0; i < length && list.Count < 4000; i++)
                {
                    nint e;
                    if (((delegate* unmanaged<nint, int, nint*, int>)Slot(array, 4))(array, i, &e) < 0 || e == 0) continue;
                    try { if (ReadElement(e, source) is { } raw) list.Add(raw); }
                    finally { Release(e); }
                }
                return list;
            }
            finally
            {
                if (array != 0) Release(array);
                Release(root);
            }
        }

        /// <summary>
        /// The same elements as <see cref="Query"/>, one call at a time. An element is added after everything inside it,
        /// so a walk cut short never lists a row or a card without the buttons it holds: a click there is then still asked about.
        /// </summary>
        public void Walk(nint hwnd, long deadline, ConcurrentQueue<Raw> found)
        {
            nint root = Element(hwnd);
            if (root == 0) return;
            try { Inside(root, 0, deadline, found); }
            finally { Release(root); }
        }

        /// <summary>False when not all of what is inside the element was seen.</summary>
        bool Inside(nint parent, int depth, long deadline, ConcurrentQueue<Raw> found)
        {
            nint e = 0;
            if (depth > 60 || Environment.TickCount64 >= deadline
                || ((delegate* unmanaged<nint, nint, nint, nint*, int>)Slot(walker, 10))(walker, parent, walking, &e) < 0) return false;
            bool all = true;
            while (e != 0)
            {
                nint next = 0;
                try
                {
                    if (!Property(e, POffscreen).TakeBool())
                    {
                        if (!Inside(e, depth + 1, deadline, found)) all = false;
                        else if ((Array.IndexOf(Listed, Int(e, 53)) >= 0 || Property(e, PInvokable).TakeBool())
                            && ReadElement(e, Source.Window) is { } raw) found.Enqueue(raw);
                    }
                    if (Environment.TickCount64 >= deadline
                        || ((delegate* unmanaged<nint, nint, nint, nint*, int>)Slot(walker, 12))(walker, e, walking, &next) < 0) all = false;
                }
                finally { Release(e); }
                e = next;
            }
            return all;
        }

        static Raw? ReadElement(nint e, Source source)
        {
            Rect r;
            if (((delegate* unmanaged<nint, Rect*, int>)Slot(e, 75))(e, &r) < 0 || r.Right <= r.Left || r.Bottom <= r.Top)
                return null;
            int type = Int(e, 53);
            bool password = Int(e, 67) != 0;
            string? value = type switch
            {
                Edit or ComboBox or Document or Slider or Spinner => password ? null : Property(e, PValue).TakeString(),
                CheckBox => Property(e, PToggle).TakeInt() switch { 1 => "on", 0 => "off", _ => "mixed" },
                Radio or TabItem or ListItem or TreeItem => Property(e, PSelected).TakeBool() ? "selected" : null,
                _ => null,
            };
            return new Raw(type, String(e, 55), value, r.ToRectangle(), Int(e, 60) != 0, Int(e, 58) != 0, password, source);
        }

        static int Int(nint e, int slot)
        {
            int value = 0;
            ((delegate* unmanaged<nint, int*, int>)Slot(e, slot))(e, &value);
            return value;
        }

        static string String(nint e, int slot)
        {
            nint bstr = 0;
            if (((delegate* unmanaged<nint, nint*, int>)Slot(e, slot))(e, &bstr) < 0 || bstr == 0) return "";
            var s = Head(bstr);
            Marshal.FreeBSTR(bstr);
            return s;
        }

        // A document's value can be megabytes; only its start is ever shown.
        public static string Head(nint bstr) => new((char*)bstr, 0, Math.Min((int)(*(uint*)(bstr - 4) / 2), 200));

        static Variant Property(nint e, int id)
        {
            Variant v = default;
            ((delegate* unmanaged<nint, int, Variant*, int>)Slot(e, 12))(e, id, &v);
            return v;
        }

        static void* Slot(nint com, int index) => (*(void***)com)[index];
        static void Release(nint com) => ((delegate* unmanaged<nint, uint>)Slot(com, 2))(com);
        static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Variant
    {
        public ushort Type, R1, R2, R3;
        public nint Data, Extra;

        public static Variant Int(int value) => new() { Type = 3, Data = value };
        public static Variant Bool(bool value) => new() { Type = 11, Data = value ? 0xFFFF : 0 };

        public string? TakeString()
        {
            var s = Type == 8 && Data != 0 ? Com.Head(Data) : null;
            fixed (Variant* p = &this) VariantClear(p);
            return s;
        }

        public int TakeInt()
        {
            int n = Type == 3 ? (int)Data : -1;
            fixed (Variant* p = &this) VariantClear(p);
            return n;
        }

        public bool TakeBool()
        {
            bool b = Type == 11 && (short)Data != 0;
            fixed (Variant* p = &this) VariantClear(p);
            return b;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    delegate bool WindowProc(nint hwnd, nint param);

    [DllImport("ole32")] static extern int CoIncrementMTAUsage(out nint cookie);
    [DllImport("ole32")] static extern int CoCreateInstance(Guid* clsid, nint outer, int context, Guid* iid, nint* result);
    [DllImport("oleaut32")] static extern int VariantClear(Variant* v);
    [DllImport("user32")] static extern bool IsWindow(nint h);
    [DllImport("user32")] static extern bool IsWindowVisible(nint h);
    [DllImport("user32")] static extern bool IsHungAppWindow(nint h);
    [DllImport("user32")] static extern bool IsIconic(nint h);
    [DllImport("user32")] static extern bool GetWindowRect(nint h, out Rect r);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32")] static extern nint GetWindow(nint h, uint cmd);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint h, int index);
    [DllImport("user32", EntryPoint = "GetClassNameW")] static extern int GetClassName(nint h, char* name, int max);
    [DllImport("user32", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string cls, string? title);
    [DllImport("user32")] static extern bool EnumWindows(WindowProc proc, nint param);
    [DllImport("user32")] static extern bool EnumChildWindows(nint parent, WindowProc proc, nint param);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW")] static extern nint SendMessageTimeout(nint h, uint msg, nint w, nint l, uint flags, uint timeout, out nint result);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(nint h, int attribute, out int value, int size);
    [DllImport("user32")] static extern int InternalGetWindowText(nint h, char* text, int max);
}
