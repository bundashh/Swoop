using System.Runtime.InteropServices;

namespace Swoop.Desktop;

/// <summary>Clicking and scrolling without the owner's cursor.</summary>
internal interface IPointerless
{
    /// <summary>
    /// True: done. False: nothing was touched, so the real mouse may do it. Throws InvalidOperationException when it was
    /// tried and may or may not have worked: the caller must not click as well.
    /// </summary>
    bool Click(Point at);
    bool Scroll(Point at, ScrollDirection direction, int notches);
}

/// <summary>What UI Automation says about one element, and what it can be told to do. A null state means "not offered".</summary>
internal interface IElement : IDisposable
{
    int Type { get; }
    Rectangle Bounds { get; }
    bool Enabled { get; }
    /// <summary>It is in a menu or drop-down above the front window.</summary>
    bool InPopup { get; }
    IElement? Parent { get; }
    bool CanInvoke { get; }
    void Invoke();
    int? Toggled { get; }
    void Toggle();
    bool? Selected { get; }
    void Select();
    /// <summary>0 collapsed, 1 expanded, 2 partly, 3 nothing to expand.</summary>
    int? Expanded { get; }
    void Expand(bool open);
    /// <summary>The text of a field that can be typed into; null if it cannot, or it cannot be told (passwords).</summary>
    string? Value { get; }
    bool Focused { get; }
    void Focus();
    /// <summary>How far along it is scrolled, 0..100, and how much of the whole is in view; null if it does not scroll that way.</summary>
    (double Percent, double View)? Scrolled(bool vertical);
    void ScrollTo(bool vertical, double percent);
}

/// <summary>
/// UI Automation patterns on the element at a point. Only where the pattern does what the click would have done:
/// everything else is left to the real mouse.
/// </summary>
internal sealed class Pointerless(Func<Point, IElement?> look, Func<nint> foreground) : IPointerless
{
    const int Button = 50000, CheckBox = 50002, ComboBox = 50003, Edit = 50004, Link = 50005, Image = 50006,
        ListItem = 50007, MenuItem = 50011, Radio = 50013, Slider = 50015, Spinner = 50016, TabItem = 50019, Text = 50020,
        TreeItem = 50024, Custom = 50025, Group = 50026, DataItem = 50029, SplitButton = 50031, WindowType = 50032, HeaderItem = 50035;
    const double NoticeableScroll = 0.01;

    internal readonly record struct Plan(Action Do, Func<bool>? Took = null);

    public int LookMs { get; init; } = 600;
    public int ActMs { get; init; } = 1500;
    public int EffectMs { get; init; } = 500;

    // Where a pattern just failed to show an effect: the next try there is the real mouse's.
    (Point At, long Until) _refused;

    public Pointerless() : this(UiaElement.AtPoint, GetForegroundWindow) { }

    public bool Click(Point at) => Attempt(at, hit => ForClick(hit, at));

    public bool Scroll(Point at, ScrollDirection direction, int notches) =>
        notches > 0 && Attempt(at, hit => ForScroll(hit, at, direction, notches));

    internal static Plan? ForClick(IElement hit, Point at)
    {
        IElement? e = hit;
        for (int up = 0; up < 3 && e is not null; up++, e = e.Parent)
        {
            if (!e.Bounds.Contains(at) || !e.Enabled) return null;
            if (OnClick(e) is { } plan) return plan;
            // Only words and pictures pass a click on to what is around them.
            if (e.Type is not (Text or Image)) return null;
        }
        return null;
    }

    static Plan? OnClick(IElement e)
    {
        switch (e.Type)
        {
            case Edit:
                // Only an empty field: in a filled one the click also says where the caret goes.
                return e.Value is "" && !e.Focused ? new Plan(e.Focus, () => e.Focused) : null;
            case ComboBox:
                return e.Value is null ? Flip(e) : null;   // one that takes text is a text field, not a list to open
            case CheckBox:
                return Switch(e) ?? Press(e);
            case Radio or TabItem:
                // Invoke first where there is one: some (WinForms radio buttons) accept Select and do nothing.
                return e.Selected switch { false => new Plan(e.CanInvoke ? e.Invoke : e.Select, () => e.Selected == true), null => Press(e), _ => null };
            case ListItem or TreeItem or DataItem:
                // Invoke would open it (a double click), and in a drop-down a click also commits and closes.
                if (e.InPopup || e.Toggled is not null || e.Selected != false) return null;
                return new Plan(() =>
                {
                    e.Select();
                    try { e.Focus(); } catch { /* selected is what the click was for */ }
                }, () => e.Selected == true);
            case MenuItem when e.Expanded == 0:
                return Flip(e);
            case Button or SplitButton or Link or MenuItem or HeaderItem:
                return Press(e) ?? Switch(e) ?? Flip(e);
            case Text or Image or Group or Custom:
                // Small enough that where inside it the click lands cannot matter.
                return e.Bounds is { Width: <= 420, Height: <= 64 } ? Press(e) : null;
            default:
                return null;
        }
    }

    static Plan? Press(IElement e) => e.CanInvoke ? new Plan(e.Invoke) : null;

    static Plan? Switch(IElement e) => e.Toggled is int was ? new Plan(e.Toggle, () => e.Toggled is int now && now != was) : null;

    static Plan? Flip(IElement e) =>
        e.Expanded is int was and (0 or 1) ? new Plan(() => e.Expand(was == 0), () => e.Expanded is int now && now != was) : null;

    internal static Plan? ForScroll(IElement hit, Point at, ScrollDirection direction, int notches)
    {
        bool vertical = direction is ScrollDirection.Up or ScrollDirection.Down;
        bool forward = direction is ScrollDirection.Down or ScrollDirection.Right;
        IElement? e = hit;
        for (int up = 0; up < 12 && e is not null; up++, e = e.Parent)
        {
            // Here the wheel may zoom or change a value instead of scrolling what is around it.
            if (e.Type is Image or Slider or Spinner or ComboBox or WindowType && e.Scrolled(vertical) is null) return null;
            if (e.Scrolled(vertical) is not { } now) continue;
            if (!e.Bounds.Contains(at) || (forward ? now.Percent >= 99.9 : now.Percent <= 0.1)) return null;
            // A notch moves about a sixth of what is in view, and at least 1%: lists round small moves to nothing.
            double step = now.View is > 0 and < 100 ? Math.Clamp(notches * 15 * now.View / (100 - now.View), Math.Min(notches, 100), 100) : notches * 5;
            double goal = Math.Clamp(now.Percent + (forward ? step : -step), 0, 100);
            var scroller = e;
            return new Plan(() => scroller.ScrollTo(vertical, goal),
                () => scroller.Scrolled(vertical) is { } after && Math.Abs(after.Percent - now.Percent) > NoticeableScroll);
        }
        return null;
    }

    /// <summary>
    /// Looks and acts on a thread of its own: a provider that hangs, or an Invoke that waits for the dialog it opened,
    /// cannot hold Swoop up. Once given up on while still looking, the thread never acts.
    /// </summary>
    bool Attempt(Point at, Func<IElement, Plan?> choose)
    {
        if (_refused.At == at && Environment.TickCount64 < _refused.Until) return false;
        const int Looking = 0, Acting = 1, Abandoned = 2;
        int state = Looking;
        nint before = 0;
        string? failure = null;
        var done = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            IElement? hit = null;
            try
            {
                if ((hit = look(at)) is null || choose(hit) is not { } plan) return;
                before = foreground();
                if (Interlocked.CompareExchange(ref state, Acting, Looking) != Looking) return;
                plan.Do();
                if (plan.Took is { } took && !Within(EffectMs, took)) failure = "showed no effect";
            }
            catch (Exception e)
            {
                if (Volatile.Read(ref state) == Acting) failure = "failed: " + e.Message;
            }
            finally
            {
                try { hit?.Dispose(); }
                finally { done.Set(); }
            }
        }) { IsBackground = true, Name = "uia-act" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();

        if (!done.Wait(LookMs))
        {
            if (Interlocked.CompareExchange(ref state, Abandoned, Looking) == Looking) return false;
            if (!done.Wait(ActMs))
            {
                // A dialog coming to the front is why such a call does not return.
                if (foreground() != before) return true;
                throw Unsure(at, "did not answer in time");
            }
        }
        if (Volatile.Read(ref state) != Acting) return false;
        if (failure is not null) throw Unsure(at, failure);
        return true;
    }

    InvalidOperationException Unsure(Point at, string what)
    {
        _refused = (at, Environment.TickCount64 + 30_000);
        return new InvalidOperationException($"the control {what}; it may or may not have worked, so look before trying again");
    }

    static bool Within(int milliseconds, Func<bool> happened)
    {
        long until = Environment.TickCount64 + milliseconds;
        while (!happened())
        {
            if (Environment.TickCount64 >= until) return false;
            Thread.Sleep(20);
        }
        return true;
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
}

/// <summary>One live element over the raw COM vtables. Disposing the one that was looked up releases all that came of it.</summary>
internal sealed unsafe class UiaElement : IElement
{
    const int InvokeId = 10000, ValueId = 10002, ScrollId = 10004, ExpandId = 10005, SelectionItemId = 10010, ToggleId = 10015;

    static readonly Lazy<(nint Automation, nint Walker)> Uia = new(() =>
    {
        CoIncrementMTAUsage(out _);
        Guid clsid = new("e22ad333-b25f-460c-83d0-0581107395c9"), iid = new("34723aff-0c9d-49d0-9896-7ab52df8cd8a");
        nint automation, walker;
        Check(CoCreateInstance(&clsid, 0, 1, &iid, &automation));
        Check(((delegate* unmanaged<nint, nint*, int>)Slot(automation, 14))(automation, &walker));
        return (automation, walker);
    });

    readonly nint _element;
    readonly List<nint> _owned;
    readonly bool _root;
    readonly Dictionary<int, nint> _patterns = [];

    UiaElement(nint element, List<nint> owned, bool root, bool inPopup)
    {
        (_element, _owned, _root, InPopup) = (element, owned, root, inPopup);
        owned.Add(element);
    }

    /// <summary>The element at a point of the front window or a menu of it; null anywhere else.</summary>
    internal static IElement? AtPoint(Point at)
    {
        var old = SetThreadDpiAwarenessContext(-4);
        try
        {
            nint window = WindowFromPoint(at), root = window == 0 ? 0 : GetAncestor(window, 2), front = GetForegroundWindow();
            if (root == 0 || front == 0) return null;
            if (root == front) return Hit(at, inPopup: false);
            // A click elsewhere would also bring that window forward, which a pattern does not.
            return IsPopupOf(root, front) ? Hit(at, inPopup: true) : null;
        }
        finally
        {
            if (old != 0) SetThreadDpiAwarenessContext(old);
        }
    }

    /// <summary>Asked twice: browsers answer the first hit test from an old picture of the page.</summary>
    internal static IElement? Hit(Point at, bool inPopup)
    {
        var (automation, _) = Uia.Value;
        nint first = 0, second = 0;
        if (((delegate* unmanaged<nint, Point, nint*, int>)Slot(automation, 7))(automation, at, &first) < 0 || first == 0) return null;
        try
        {
            Thread.Sleep(30);
            if (((delegate* unmanaged<nint, Point, nint*, int>)Slot(automation, 7))(automation, at, &second) < 0 || second == 0) return null;
            int same = 0;
            ((delegate* unmanaged<nint, nint, nint, int*, int>)Slot(automation, 3))(automation, first, second, &same);
            if (same == 0) return null;
            var found = new UiaElement(second, [], root: true, inPopup);
            second = 0;
            return found;
        }
        finally
        {
            Release(first);
            if (second != 0) Release(second);
        }
    }

    internal static IElement? FromHandle(nint window)
    {
        var (automation, _) = Uia.Value;
        nint element = 0;
        return ((delegate* unmanaged<nint, nint, nint*, int>)Slot(automation, 6))(automation, window, &element) >= 0 && element != 0
            ? new UiaElement(element, [], root: true, inPopup: false) : null;
    }

    public void Dispose()
    {
        if (!_root) return;
        foreach (var p in _owned) Release(p);
        _owned.Clear();
    }

    public bool InPopup { get; }
    public int Type => Int(21);
    public bool Enabled => Int(28) != 0;
    public bool Focused => Int(26) != 0;

    public Rectangle Bounds
    {
        get
        {
            int* r = stackalloc int[4];
            return ((delegate* unmanaged<nint, int*, int>)Slot(_element, 43))(_element, r) < 0 ? default : Rectangle.FromLTRB(r[0], r[1], r[2], r[3]);
        }
    }

    public IElement? Parent
    {
        get
        {
            var walker = Uia.Value.Walker;
            nint parent = 0;
            return ((delegate* unmanaged<nint, nint, nint*, int>)Slot(walker, 3))(walker, _element, &parent) >= 0 && parent != 0
                ? new UiaElement(parent, _owned, root: false, InPopup) : null;
        }
    }

    public bool CanInvoke => Pattern(InvokeId) != 0;
    public void Invoke() => Call(InvokeId, 3);

    public int? Toggled => Read(ToggleId, 4);
    public void Toggle() => Call(ToggleId, 3);

    public bool? Selected => Read(SelectionItemId, 6) is int n ? n != 0 : null;
    public void Select() => Call(SelectionItemId, 3);

    public int? Expanded => Read(ExpandId, 5);
    public void Expand(bool open) => Call(ExpandId, open ? 3 : 4);

    public string? Value
    {
        get
        {
            var pattern = Pattern(ValueId);
            if (pattern == 0 || Int(35) != 0 || Read(ValueId, 5) != 0) return null;
            nint text = 0;
            if (((delegate* unmanaged<nint, nint*, int>)Slot(pattern, 4))(pattern, &text) < 0) return null;
            if (text == 0) return "";
            var value = Marshal.PtrToStringBSTR(text);
            Marshal.FreeBSTR(text);
            return value;
        }
    }

    public void Focus() => Check(((delegate* unmanaged<nint, int>)Slot(_element, 3))(_element));

    public (double Percent, double View)? Scrolled(bool vertical)
    {
        var pattern = Pattern(ScrollId);
        if (pattern == 0 || Read(ScrollId, vertical ? 10 : 9) is not (not null and not 0)) return null;
        double percent = 0, view = 0;
        if (((delegate* unmanaged<nint, double*, int>)Slot(pattern, vertical ? 6 : 5))(pattern, &percent) < 0 || percent < 0) return null;
        ((delegate* unmanaged<nint, double*, int>)Slot(pattern, vertical ? 8 : 7))(pattern, &view);
        return (percent, view);
    }

    public void ScrollTo(bool vertical, double percent)
    {
        var pattern = Pattern(ScrollId);
        const double Stay = -1;   // UIA_ScrollPatternNoScroll
        Check(((delegate* unmanaged<nint, double, double, int>)Slot(pattern, 4))(pattern, vertical ? Stay : percent, vertical ? percent : Stay));
    }

    nint Pattern(int id)
    {
        if (_patterns.TryGetValue(id, out var known)) return known;
        Guid iid = new(id switch
        {
            InvokeId => "fb377fbe-8ea6-46d5-9c73-6499642d3059",
            ValueId => "a94cd8b1-0844-4cd6-9d2d-640537ab39e9",
            ScrollId => "88f4d42a-e881-459d-a77c-73bbbb7e02dc",
            ExpandId => "619be086-1f4e-4ee4-bafa-210128738730",
            SelectionItemId => "a8efa66a-0fda-421a-9194-38021f3578ea",
            _ => "94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70",
        });
        nint pattern = 0;
        if (((delegate* unmanaged<nint, int, Guid*, nint*, int>)Slot(_element, 14))(_element, id, &iid, &pattern) < 0) pattern = 0;
        if (pattern != 0) _owned.Add(pattern);
        return _patterns[id] = pattern;
    }

    void Call(int id, int slot)
    {
        var pattern = Pattern(id);
        if (pattern == 0) throw new InvalidOperationException("the control no longer offers that");
        Check(((delegate* unmanaged<nint, int>)Slot(pattern, slot))(pattern));
    }

    int? Read(int id, int slot)
    {
        var pattern = Pattern(id);
        int value = 0;
        return pattern != 0 && ((delegate* unmanaged<nint, int*, int>)Slot(pattern, slot))(pattern, &value) >= 0 ? value : null;
    }

    int Int(int slot)
    {
        int value = 0;
        ((delegate* unmanaged<nint, int*, int>)Slot(_element, slot))(_element, &value);
        return value;
    }

    static bool IsPopupOf(nint popup, nint front)
    {
        GetWindowThreadProcessId(popup, out uint a);
        GetWindowThreadProcessId(front, out uint b);
        int style = (int)GetWindowLongPtr(popup, -16);
        return a == b && (style & unchecked((int)0x80000000)) != 0 && (style & 0x00C00000) != 0x00C00000;   // WS_POPUP, no caption
    }

    static void* Slot(nint com, int index) => (*(void***)com)[index];
    static void Release(nint com) => ((delegate* unmanaged<nint, uint>)Slot(com, 2))(com);
    static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    [DllImport("ole32")] static extern int CoIncrementMTAUsage(out nint cookie);
    [DllImport("ole32")] static extern int CoCreateInstance(Guid* clsid, nint outer, int context, Guid* iid, nint* result);
    [DllImport("user32")] static extern nint WindowFromPoint(Point point);
    [DllImport("user32")] static extern nint GetForegroundWindow();
    [DllImport("user32")] static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32")] static extern nint SetThreadDpiAwarenessContext(nint context);
}
