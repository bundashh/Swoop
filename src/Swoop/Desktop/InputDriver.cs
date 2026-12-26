using System.Runtime.InteropServices;

namespace Swoop.Desktop;

/// <summary>
/// Mouse and keyboard. All points are physical virtual-desktop pixels. A click or scroll goes through UI Automation when
/// it can, leaving the owner's cursor alone; otherwise the cursor is borrowed for SendInput and put back.
/// Move (hover) and nothing else leaves it where Swoop put it.
/// </summary>
public sealed class InputDriver : IInput
{
    const int BatchUnits = 32;
    const uint InputMouse = 0, InputKeyboard = 1;
    const uint KeyExtended = 0x1, KeyUp = 0x2, KeyUnicode = 0x4;
    const uint MouseMove = 0x1, LeftDown = 0x2, LeftUp = 0x4, RightDown = 0x8, RightUp = 0x10,
        MiddleDown = 0x20, MiddleUp = 0x40, Wheel = 0x800, HWheel = 0x1000, VirtualDesk = 0x4000, Absolute = 0x8000;
    const ushort VkTab = 0x09, VkReturn = 0x0D, VkDummy = 0xE8;

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseData { public int Dx, Dy; public int Data; public uint Flags, Time; public nint Extra; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyData { public ushort Vk, Scan; public uint Flags, Time; public nint Extra; }

    [StructLayout(LayoutKind.Explicit)]
    public struct Union { [FieldOffset(0)] public MouseData Mouse; [FieldOffset(0)] public KeyData Key; }

    [StructLayout(LayoutKind.Sequential)]
    public struct InputEvent { public uint Type; public Union Data; }

    public readonly record struct KeyStroke(ushort Vk, bool Extended = false, bool Modifier = false, bool Shift = false);

    readonly Func<InputEvent[], int> _send;
    readonly bool _real;

    readonly Func<Point?, string?>? _elevated; // names the elevated window that would swallow the input, if any

    readonly IPointerless? _pointerless;
    readonly Func<Point>? _cursor; // where the owner's cursor is; without it there is nothing to put back
    Point? _put;                   // where this borrowing last put it

    public InputDriver() => (_send, _real, _elevated, _pointerless, _cursor) = (SendReal, true, Elevation.Blocker, new Pointerless(), () => CursorPosition);

    /// <summary>For tests: events go to <paramref name="sink"/> (returns how many it accepted) instead of Windows.</summary>
    public InputDriver(Func<InputEvent[], int> sink, Func<Point?, string?>? elevated = null) => (_send, _elevated) = (sink, elevated);

    internal InputDriver(Func<InputEvent[], int> sink, IPointerless? pointerless, Func<Point>? cursor) =>
        (_send, _pointerless, _cursor) = (sink, pointerless, cursor);

    public Point CursorPosition
    {
        get
        {
            using var _ = new Dpi();
            GetCursorPos(out var p);
            return new Point(p.X, p.Y);
        }
    }

    public void Move(Point screen)
    {
        using var _ = new Dpi();
        Reachable(screen);
        MoveTo(screen);
    }

    void MoveTo(Point screen)
    {
        var desk = VirtualDesktop();
        var p = Clamp(screen, desk);
        var n = Normalize(p, desk);
        Send(Mouse(MouseMove | Absolute | VirtualDesk, n.X, n.Y));
        _put = p;
        // Rounding or a monitor edge can leave the cursor a pixel off; put it exactly where asked.
        if (_real && GetCursorPos(out var at) && (at.X != p.X || at.Y != p.Y)) SetCursorPos(p.X, p.Y);
    }

    public void Click(Point screen, MouseButton button = MouseButton.Left, int count = 1)
    {
        using var _ = new Dpi();
        Reachable(screen);
        // Right, middle and double clicks have no pattern. A pattern that fails throws: never a second, real click.
        if (button == MouseButton.Left && count == 1 && _pointerless?.Click(screen) == true) return;
        // A right click's menu is often placed where the cursor is when the app gets round to it.
        Borrow(button == MouseButton.Left ? 60 : 150, () =>
        {
            ReleaseHeldModifiers();
            MoveTo(screen);
            Pause(12); // lets the target process the move (hover state) before the press
            var (down, up) = ButtonFlags(button);
            for (int i = 0; i < Math.Clamp(count, 1, 3); i++)
            {
                if (i > 0) Pause(30);
                try
                {
                    Send(Mouse(down));
                    Pause(10);
                }
                finally { Release(Mouse(up)); }
            }
        });
    }

    public void Drag(Point from, Point to)
    {
        using var _ = new Dpi();
        Reachable(from);
        Reachable(to);
        Borrow(150, () =>
        {
            ReleaseHeldModifiers();
            MoveTo(from);
            Pause(20);
            var (down, up) = ButtonFlags(MouseButton.Left);
            try
            {
                Send(Mouse(down));
                Pause(60); // drag detection needs a held press before movement
                const int steps = 12;
                for (int i = 1; i <= steps; i++)
                {
                    MoveTo(new Point(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps));
                    Pause(8);
                }
                Pause(50);
            }
            finally { Release(Mouse(up)); }
        });
    }

    public void Scroll(Point at, ScrollDirection direction, int notches)
    {
        using var _ = new Dpi();
        Reachable(at);
        if (_pointerless?.Scroll(at, direction, notches) == true) return;
        Borrow(60, () =>
        {
            ReleaseHeldModifiers();
            MoveTo(at);
            Pause(10);
            var (flag, delta) = WheelFor(direction);
            for (int i = 0, n = Math.Clamp(notches, 0, 100); i < n; i++)
            {
                if (i > 0) Pause(5);
                Send(Mouse(flag, data: delta));
            }
        });
    }

    /// <summary>
    /// Real mouse input, then the cursor goes back to where the owner had it, once the app has had a moment to read it.
    /// If it is no longer where Swoop put it, the owner moved it (perhaps to the corner, to stop) and it is left alone.
    /// </summary>
    void Borrow(int settle, Action act)
    {
        var home = _cursor?.Invoke();
        _put = null;
        try
        {
            act();
            Pause(settle);
        }
        finally
        {
            if (home is { } back && _put is { } put && _cursor!() is var now && Math.Abs(now.X - put.X) <= 2 && Math.Abs(now.Y - put.Y) <= 2)
            {
                try { MoveTo(back); }
                catch (Exception e) { Console.Error.WriteLine($"cursor not put back: {e.Message}"); }
            }
        }
    }

    public void TypeText(string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ReleaseHeldModifiers();
        bool first = true, afterKey = false;
        foreach (var (chunk, vk) in SplitText(text))
        {
            ct.ThrowIfCancellationRequested();
            if (first || afterKey) Reachable(null); // Enter or Tab may have brought up an elevated window
            // Enter and Tab get a breath on both sides so autocomplete and focus changes keep up.
            if (!first) Pause(vk != 0 || afterKey ? 15 : 1);
            first = false;
            afterKey = vk != 0;
            if (vk != 0) { Tap(vk); continue; }
            var events = new InputEvent[chunk.Length * 2];
            for (int i = 0; i < chunk.Length; i++)
            {
                events[2 * i] = Keyboard(0, chunk[i], KeyUnicode);
                events[2 * i + 1] = Keyboard(0, chunk[i], KeyUnicode | KeyUp);
            }
            Send(events);
        }
    }

    public void Key(string combo)
    {
        // Not a key: win+down only restores a maximized window, so ask the window itself (WM_SYSCOMMAND, SC_MINIMIZE).
        if (combo.Equals("minimize", StringComparison.OrdinalIgnoreCase))
        {
            Reachable(null);
            if (_real && !PostMessageW(GetForegroundWindow(), 0x0112, 0xF020, 0))
                throw new InvalidOperationException("Windows did not let Swoop minimize the window in front.");
            return;
        }
        var keys = ParseChord(combo); // throws before anything is pressed
        if (Reserved(keys) is { } reserved) throw new InvalidOperationException(reserved);
        Reachable(null);
        ReleaseHeldModifiers();
        var pressed = new Stack<KeyStroke>();
        try
        {
            foreach (var k in keys)
            {
                pressed.Push(k); // pushed first: a partly delivered press must still be released
                Send(KeyEvent(k, false));
                if (k.Modifier && _real) Pause(2);
            }
        }
        finally
        {
            while (pressed.Count > 0) Release(KeyEvent(pressed.Pop(), true));
        }
    }

    void Reachable(Point? at)
    {
        if (_elevated?.Invoke(at) is { } window) throw new InvalidOperationException(Elevation.Message(window));
    }

    // ---- pure parts ----

    /// <summary>Chords Windows ignores from SendInput although it reports success; null for every other chord.</summary>
    static string? Reserved(IReadOnlyList<KeyStroke> keys)
    {
        bool Has(int vk) => keys.Any(k => k.Vk == vk);
        if (Has(0x11) && Has(0x12) && Has(0x2E)) return "Windows ignores a simulated ctrl+alt+delete; only the owner can press it.";
        if (keys.Count == 2 && Has(0x5B) && Has('L')) return "Windows ignores a simulated win+l; only the owner can lock the PC this way.";
        return null;
    }

    /// <summary>Screen pixel to the 0..65535 space of MOUSEEVENTF_VIRTUALDESK, aiming at the middle of the pixel.</summary>
    public static Point Normalize(Point screen, Rectangle desktop)
    {
        var p = Clamp(screen, desktop);
        return new Point(
            (int)(((p.X - desktop.X) * 65536L + 32768) / desktop.Width),
            (int)(((p.Y - desktop.Y) * 65536L + 32768) / desktop.Height));
    }

    public static Point Clamp(Point p, Rectangle r) =>
        new(Math.Clamp(p.X, r.Left, r.Right - 1), Math.Clamp(p.Y, r.Top, r.Bottom - 1));

    /// <summary>Splits text into Unicode runs (surrogate pairs never cut) and Enter/Tab presses (Vk != 0).</summary>
    public static IEnumerable<(string Text, ushort Vk)> SplitText(string text)
    {
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '\n' or '\t' or '\r')
            {
                if (i > start) yield return (text[start..i], 0);
                start = i + 1;
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;
                yield return ("", c == '\t' ? VkTab : VkReturn);
                continue;
            }
            int length = i - start + 1;
            if (length >= BatchUnits && !char.IsHighSurrogate(c))
            {
                yield return (text.Substring(start, length), 0);
                start = i + 1;
            }
        }
        if (start < text.Length) yield return (text[start..], 0);
    }

    /// <summary>Keys of a chord such as "ctrl+shift+t", in press order (modifiers first).</summary>
    public static IReadOnlyList<KeyStroke> ParseChord(string combo)
    {
        var s = (combo ?? "").Trim();
        if (s.Length == 0) throw new ArgumentException("empty key combo");
        var parts = new List<string>();
        // A trailing "+" is the plus key itself: "+", "ctrl++".
        if (s == "+" || s.EndsWith("++"))
        {
            parts.AddRange(s[..^1].Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            parts.Add("plus");
        }
        else parts.AddRange(s.Split('+', StringSplitOptions.TrimEntries));

        var keys = new List<KeyStroke>();
        foreach (var part in parts)
        {
            var name = part.ToLowerInvariant();
            if (name.Length > 1) name = name.Replace(" ", "").Replace("_", "").Replace("-", "");
            if (!Names.TryGetValue(name, out var key)) throw new ArgumentException($"unknown key '{part}' in '{combo}'");
            keys.Add(key);
        }
        if (keys.Any(k => k.Shift) && !keys.Any(k => k.Vk == 0x10)) keys.Insert(0, Names["shift"]);
        return keys.OrderBy(k => k.Modifier ? 0 : 1).DistinctBy(k => k.Vk).ToList();
    }

    static readonly Dictionary<string, KeyStroke> Names = BuildNames();

    static Dictionary<string, KeyStroke> BuildNames()
    {
        var d = new Dictionary<string, KeyStroke>(StringComparer.Ordinal);
        void Add(string names, int vk, bool extended = false, bool modifier = false, bool shift = false)
        {
            foreach (var n in names.Split(' ')) d[n] = new KeyStroke((ushort)vk, extended, modifier, shift);
        }
        Add("ctrl control lctrl", 0x11, modifier: true);
        Add("alt option lalt", 0x12, modifier: true);
        Add("shift lshift", 0x10, modifier: true);
        Add("win windows meta super cmd lwin", 0x5B, true, true);
        Add("enter return", VkReturn);
        Add("esc escape", 0x1B);
        Add("tab", VkTab);
        Add("space spacebar", 0x20);
        Add("backspace bksp", 0x08);
        Add("delete del", 0x2E, true);
        Add("insert ins", 0x2D, true);
        Add("home", 0x24, true);
        Add("end", 0x23, true);
        Add("pageup pgup prior", 0x21, true);
        Add("pagedown pgdn pgdown next", 0x22, true);
        Add("left arrowleft leftarrow", 0x25, true);
        Add("up arrowup uparrow", 0x26, true);
        Add("right arrowright rightarrow", 0x27, true);
        Add("down arrowdown downarrow", 0x28, true);
        Add("capslock", 0x14);
        Add("numlock", 0x90, true);
        Add("scrolllock", 0x91);
        Add("pause", 0x13);
        Add("printscreen prtsc prtscn", 0x2C, true);
        Add("apps menu contextmenu", 0x5D, true);
        Add("browserback", 0xA6, true);
        Add("browserforward", 0xA7, true);
        Add("volumemute mute", 0xAD, true);
        Add("volumedown", 0xAE, true);
        Add("volumeup", 0xAF, true);
        Add("medianext nexttrack", 0xB0, true);
        Add("mediaprev mediaprevious prevtrack previoustrack", 0xB1, true);
        Add("mediastop", 0xB2, true);
        Add("playpause mediaplaypause play", 0xB3, true);
        for (int i = 1; i <= 24; i++) Add($"f{i}", 0x6F + i);
        for (char c = 'a'; c <= 'z'; c++) Add(c.ToString(), c - 32);
        for (char c = '0'; c <= '9'; c++) Add(c.ToString(), c);

        // US layout punctuation.
        Add("; semicolon", 0xBA);
        Add("= equals equal", 0xBB);
        Add(", comma", 0xBC);
        Add("- minus hyphen dash", 0xBD);
        Add(". period dot", 0xBE);
        Add("/ slash", 0xBF);
        Add("` backtick grave", 0xC0);
        Add("[ leftbracket", 0xDB);
        Add("\\ backslash", 0xDC);
        Add("] rightbracket", 0xDD);
        Add("' quote apostrophe", 0xDE);
        // "ctrl++" is zoom in: apps expect the =/+ key, with or without shift.
        Add("plus", 0xBB);
        const string shifted = "!@#$%^&*()", digits = "1234567890";
        for (int i = 0; i < shifted.Length; i++) Add(shifted[i].ToString(), digits[i], shift: true);
        Add(":", 0xBA, shift: true);
        Add("<", 0xBC, shift: true);
        Add("_ underscore", 0xBD, shift: true);
        Add(">", 0xBE, shift: true);
        Add("?", 0xBF, shift: true);
        Add("~", 0xC0, shift: true);
        Add("{", 0xDB, shift: true);
        Add("|", 0xDC, shift: true);
        Add("}", 0xDD, shift: true);
        Add("\"", 0xDE, shift: true);
        return d;
    }

    public static (uint Flag, int Delta) WheelFor(ScrollDirection direction) => direction switch
    {
        ScrollDirection.Up => (Wheel, 120),
        ScrollDirection.Down => (Wheel, -120),
        ScrollDirection.Right => (HWheel, 120),
        _ => (HWheel, -120),
    };

    // ---- sending ----

    (uint Down, uint Up) ButtonFlags(MouseButton button)
    {
        // SendInput names physical buttons; honour a left-handed swap so "Left" stays the primary click.
        if (_real && GetSystemMetrics(23) != 0 && button != MouseButton.Middle)
            button = button == MouseButton.Left ? MouseButton.Right : MouseButton.Left;
        return button switch
        {
            MouseButton.Right => (RightDown, RightUp),
            MouseButton.Middle => (MiddleDown, MiddleUp),
            _ => (LeftDown, LeftUp),
        };
    }

    /// <summary>The owner may still be holding the hotkey that started Swoop; that would turn typing into shortcuts.</summary>
    void ReleaseHeldModifiers()
    {
        if (!_real) return;
        var held = new List<InputEvent>();
        bool menuKey = false;
        foreach (int vk in (ReadOnlySpan<int>)[0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C])
        {
            if ((GetAsyncKeyState(vk) & 0x8000) == 0) continue;
            menuKey |= vk is 0xA4 or 0xA5 or 0x5B or 0x5C;
            held.Add(KeyEvent(new KeyStroke((ushort)vk, vk is 0xA3 or 0xA5 or 0x5B or 0x5C), true));
        }
        if (held.Count == 0) return;
        // A lone Alt or Win release opens a menu; an unused key in between prevents that.
        if (menuKey) held.InsertRange(0, [Keyboard(VkDummy, 0, 0), Keyboard(VkDummy, 0, KeyUp)]);
        Release([.. held]);
    }

    void Tap(ushort vk)
    {
        var k = new KeyStroke(vk);
        try { Send(KeyEvent(k, false)); }
        finally { Release(KeyEvent(k, true)); }
    }

    void Send(params InputEvent[] events)
    {
        if (events.Length > 0 && _send(events) != events.Length)
            throw new InvalidOperationException("Windows blocked the input (locked screen, UAC prompt or elevated window).");
    }

    /// <summary>For releases in finally blocks: never throws, so it cannot hide the original error or skip other releases.</summary>
    void Release(params InputEvent[] events)
    {
        try { _send(events); }
        catch (Exception e) { Console.Error.WriteLine($"input release failed: {e.Message}"); }
    }

    void Pause(int ms)
    {
        if (_real) Thread.Sleep(ms);
    }

    static InputEvent Mouse(uint flags, int x = 0, int y = 0, int data = 0) => new()
    {
        Type = InputMouse,
        Data = new Union { Mouse = new MouseData { Dx = x, Dy = y, Data = data, Flags = flags } },
    };

    static InputEvent Keyboard(ushort vk, ushort scan, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new Union { Key = new KeyData { Vk = vk, Scan = scan, Flags = flags } },
    };

    static InputEvent KeyEvent(KeyStroke k, bool up) =>
        Keyboard(k.Vk, (ushort)MapVirtualKey(k.Vk, 0), (k.Extended ? KeyExtended : 0) | (up ? KeyUp : 0));

    static int SendReal(InputEvent[] events) => (int)SendInput((uint)events.Length, events, Marshal.SizeOf<InputEvent>());

    /// <summary>A zero-distance mouse move: makes this process the last input sender, which Windows requires to change focus.</summary>
    internal static void Nudge() => SendReal([Mouse(MouseMove)]);

    Rectangle VirtualDesktop() => new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    /// <summary>Physical coordinates on this thread even if the host process was not started DPI aware.</summary>
    readonly struct Dpi : IDisposable
    {
        readonly nint _old;
        public Dpi() => _old = SetThreadDpiAwarenessContext(-4);
        public void Dispose()
        {
            if (_old != 0) SetThreadDpiAwarenessContext(_old);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativePoint { public int X, Y; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, InputEvent[] inputs, int size);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out NativePoint p);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")] static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] static extern nint SetThreadDpiAwarenessContext(nint context);
}
