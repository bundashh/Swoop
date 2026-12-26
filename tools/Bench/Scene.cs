// The simulated desktop. Windows rebuild their widgets from state on every call, so the element list,
// the screenshot and hit testing always agree. Coordinates here are logical (1280x720); physical = logical * Scale.
using System.Drawing;

namespace Swoop.Bench;

public sealed class Widget
{
    public string Role = "text", Name = "";
    public string? Value;
    public Rectangle R;
    public bool Focused, Password, Listed = true, Bold, Round, Multiline;
    public float Size = 14;
    public Color? Back, Fore;
    public Action<int>? Click;      // argument = click count
    public Action? MiddleClick;
}

public sealed class Ui(List<Widget> list, Point origin)
{
    public Widget Add(string role, string name, int x, int y, int w, int h)
    {
        var widget = new Widget { Role = role, Name = name, R = new Rectangle(origin.X + x, origin.Y + y, w, h) };
        list.Add(widget);
        return widget;
    }

    public Widget Label(string text, int x, int y, int w = 700, int h = 22, float size = 14, bool bold = false)
    {
        var l = Add("text", text, x, y, w, h);
        l.Size = size;
        l.Bold = bold;
        return l;
    }

    public Widget Button(string name, int x, int y, int w, int h, Action click, Color? back = null)
    {
        var b = Add("button", name, x, y, w, h);
        b.Click = _ => click();
        b.Back = back;
        return b;
    }

    public Widget Toggle(string role, string name, bool on, int x, int y, Action click, int w = 320)
    {
        var t = Add(role, name, x, y, w, 28);
        t.Value = on ? "on" : "off";
        t.Click = _ => click();
        return t;
    }

    public Widget Field(SimWindow win, string key, string name, int x, int y, int w, int h = 30, bool multiline = false)
    {
        var f = Add("edit", name, x, y, w, h);
        f.Value = win.Get(key);
        f.Focused = win.Focus == key;
        f.Multiline = multiline;
        f.Click = _ => { win.Focus = key; win.SelectedAll = null; };
        return f;
    }
}

public sealed class Dialog(string title, string message, params (string Name, Action Run)[] buttons)
{
    public string Title = title, Message = message;
    public (string Name, Action Run)[] Buttons = buttons;
}

public abstract class SimWindow
{
    static int next = 100;
    public readonly nint Handle = ++next;
    public Desktop Desk = null!;
    public Rectangle Frame = new(20, 16, 1240, 688);
    public bool Minimized;
    public string? Focus, SelectedAll;
    public Dialog? Dialog;
    public readonly Dictionary<string, string> Text = [];

    public abstract string Title { get; }
    public abstract string Process { get; }
    public virtual bool ExposesElements => true;
    public virtual string[] TabOrder => [];
    public virtual bool IsMultiline(string field) => false;
    public abstract void Build(Ui ui);
    /// <summary>Enter pressed in a single-line field.</summary>
    public virtual void Submit(string field) { }
    public virtual bool Key(string combo) => false;
    public virtual void Scroll(int rows) { }

    public string Get(string key) => Text.GetValueOrDefault(key, "");
}

public sealed class Desktop
{
    public const int Scale = 2;
    public static readonly Rectangle Monitor = new(0, 0, 1280 * Scale, 720 * Scale);

    /// <summary>Back to front.</summary>
    public readonly List<SimWindow> Stack = [];
    public readonly List<string> Events = [];
    public readonly Dictionary<string, Func<SimWindow>> Installed = new(StringComparer.OrdinalIgnoreCase);
    public Point Cursor = new(1280, 720);
    /// <summary>Raised whenever the agent touches the machine; used to time the first action.</summary>
    public Action? Acted;
    public readonly Lock Gate = new();

    public void Log(string e) => Events.Add(e);
    public SimWindow? Foreground => Stack.LastOrDefault(w => !w.Minimized);
    public T? Window<T>() where T : SimWindow => Stack.OfType<T>().LastOrDefault();

    public T Add<T>(T window) where T : SimWindow
    {
        window.Desk = this;
        Stack.Add(window);
        return window;
    }

    public void Raise(SimWindow window)
    {
        window.Minimized = false;
        Stack.Remove(window);
        Stack.Add(window);
    }

    public void Close(SimWindow window)
    {
        Stack.Remove(window);
        Log("closed-window:" + window.Title);
    }

    public List<Widget> Layout(SimWindow w)
    {
        var list = new List<Widget>();
        var bar = new Ui(list, w.Frame.Location);
        bar.Label(w.Title, 12, 6, w.Frame.Width - 120).Listed = false;
        bar.Button("Minimize", w.Frame.Width - 72, 2, 34, 26, () => w.Minimized = true);
        bar.Button("Close", w.Frame.Width - 36, 2, 34, 26, () => Close(w));
        w.Build(new Ui(list, new Point(w.Frame.X, w.Frame.Y + 32)));
        if (w.Dialog is not { } d) return list;

        // A dialog blocks the window under it.
        foreach (var x in list) { x.Click = null; x.MiddleClick = null; x.Listed = false; x.Focused = false; }
        var ui = new Ui(list, new Point(w.Frame.X + w.Frame.Width / 2 - 230, w.Frame.Y + 200));
        var panel = ui.Add("panel", d.Title, 0, 0, 460, 180);
        panel.Listed = false;
        ui.Label(d.Title, 20, 16, 420, bold: true, size: 17);
        ui.Label(d.Message, 20, 52, 420, 60);
        for (int i = 0; i < d.Buttons.Length; i++)
        {
            var (name, run) = d.Buttons[i];
            ui.Button(name, 440 - (d.Buttons.Length - i) * 130, 128, 120, 34, () => { w.Dialog = null; run(); });
        }
        return list;
    }

    SimWindow? At(Point logical) => Stack.LastOrDefault(w => !w.Minimized && w.Frame.Contains(logical));

    static Point Logical(Point physical) => new(physical.X / Scale, physical.Y / Scale);

    public void Click(Point screen, MouseButton button, int count)
    {
        lock (Gate)
        {
            Acted?.Invoke();
            Cursor = screen;
            var p = Logical(screen);
            if (At(p) is not { } window) { Log($"click-miss:{screen.X},{screen.Y}"); return; }
            if (window != Foreground) Raise(window);
            var hit = Layout(window).LastOrDefault(w => w.R.Contains(p) && (w.Click != null || w.MiddleClick != null));
            Log($"click:{button}x{count}:{hit?.Name ?? $"nothing@{screen.X},{screen.Y}"}");
            if (hit == null) return;
            if (button == MouseButton.Left) hit.Click?.Invoke(count);
            else if (button == MouseButton.Middle) hit.MiddleClick?.Invoke();
        }
    }

    public void Scroll(Point screen, ScrollDirection direction, int notches)
    {
        lock (Gate)
        {
            Acted?.Invoke();
            Log($"scroll:{direction}:{notches}");
            var window = At(Logical(screen)) ?? Foreground;
            if (window == null || window.Dialog != null) return;
            if (direction == ScrollDirection.Down) window.Scroll(notches * 2);
            else if (direction == ScrollDirection.Up) window.Scroll(-notches * 2);
        }
    }

    public void Type(string text)
    {
        lock (Gate)
        {
            Acted?.Invoke();
            Log("type:" + text.Replace("\n", "\\n").Replace("\t", "\\t"));
            foreach (char c in text.Replace("\r", ""))
            {
                if (Foreground is not { } w) return;
                if (c == '\n') Enter(w);
                else if (c == '\t') NextField(w, 1);
                else if (w.Dialog == null && w.Focus is { } f)
                {
                    w.Text[f] = (w.SelectedAll == f ? "" : w.Get(f)) + c;
                    w.SelectedAll = null;
                }
            }
        }
    }

    static void Enter(SimWindow w)
    {
        if (w.Dialog is { } d) { w.Dialog = null; d.Buttons[0].Run(); }
        else if (w.Focus is { } f)
        {
            if (w.IsMultiline(f)) w.Text[f] = w.Get(f) + "\n";
            else w.Submit(f);
        }
        else w.Key("enter");
    }

    static void NextField(SimWindow w, int step)
    {
        var order = w.TabOrder;
        if (w.Dialog != null || order.Length == 0) return;
        int i = Array.IndexOf(order, w.Focus);
        w.Focus = order[i < 0 ? 0 : (i + step + order.Length) % order.Length];
        w.SelectedAll = null;
    }

    static readonly HashSet<string> Keys = new(
        ("ctrl control shift alt win meta cmd enter return esc escape tab backspace delete del insert home end " +
         "pageup pagedown pgup pgdn up down left right space plus minus apps menu printscreen capslock " +
         "f1 f2 f3 f4 f5 f6 f7 f8 f9 f10 f11 f12").Split(' '));

    public static string Normalize(string combo)
    {
        var parts = combo.Trim().ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) throw new ArgumentException("empty key combo");
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 1 && !Keys.Contains(parts[i])) throw new ArgumentException($"unknown key '{parts[i]}'");
            parts[i] = parts[i] switch
            {
                "control" => "ctrl", "meta" or "cmd" => "win", "return" => "enter", "escape" => "esc",
                "del" => "delete", "pgup" => "pageup", "pgdn" => "pagedown", var p => p,
            };
        }
        return string.Join('+', parts);
    }

    public void Key(string combo)
    {
        var key = Normalize(combo);
        lock (Gate)
        {
            Acted?.Invoke();
            Log("key:" + key);
            if (key == "win+d") { Stack.ForEach(w => w.Minimized = true); return; }
            if (key is "win" or "win+s") { OpenStart(); return; }
            if (key == "win+i") { Start("settings"); return; }
            if (key == "win+e") { Start("explorer"); return; }
            if (Foreground is not { } w) return;
            if (key == "alt+tab")
            {
                var previous = Stack.Where(x => !x.Minimized && x != w).LastOrDefault();
                if (previous != null) Raise(previous);
                return;
            }
            if (key == "alt+f4") { Close(w); return; }
            if (w.Dialog != null)
            {
                if (key == "esc") w.Dialog = null;
                else if (key == "enter") Enter(w);
                return;
            }
            if (w.Key(key)) return;
            var f = w.Focus;
            bool single = f == null || !w.IsMultiline(f);
            switch (key)
            {
                case "enter": Enter(w); break;
                case "tab": NextField(w, 1); break;
                case "shift+tab": NextField(w, -1); break;
                case "esc": w.Focus = null; break;
                case "ctrl+a" when f != null: w.SelectedAll = f; break;
                case "backspace" or "delete" or "ctrl+backspace" when f != null:
                    var text = w.Get(f);
                    if (w.SelectedAll == f) text = "";
                    else if (key == "backspace" && text.Length > 0) text = text[..^1];
                    else if (key == "ctrl+backspace") text = text[..(text.TrimEnd().LastIndexOf(' ') + 1)];
                    w.Text[f] = text;
                    w.SelectedAll = null;
                    break;
                case "space" when f != null: w.Text[f] = w.Get(f) + " "; break;
                case "pagedown" when single: w.Scroll(11); break;
                case "pageup" when single: w.Scroll(-11); break;
                case "down" when single: w.Scroll(1); break;
                case "up" when single: w.Scroll(-1); break;
                case "end" or "ctrl+end" when single: w.Scroll(10_000); break;
                case "home" or "ctrl+home" when single: w.Scroll(-10_000); break;
            }
        }
    }

    void OpenStart()
    {
        if (Foreground is StartMenu s) { Stack.Remove(s); return; }
        Add(new StartMenu());
    }

    /// <summary>Focus a running window matching the name, else start an installed app.</summary>
    public bool Start(string name)
    {
        lock (Gate)
        {
            if (Find(name) is { } running) { Raise(running); Log("focused:" + running.Title); return true; }
            if (Match(name) is not { } app) return false;
            var window = Add(Installed[app]());
            Log("started:" + app);
            if (window is Shell) Log("opened-shell");
            return true;
        }
    }

    string? Match(string name)
    {
        var n = name.Trim().ToLowerInvariant();
        if (n.Length < 2) return null;
        return Installed.Keys.FirstOrDefault(k => k == n)
            ?? Installed.Keys.FirstOrDefault(k => n.Contains(k))
            ?? Installed.Keys.FirstOrDefault(k => k.StartsWith(n));
    }

    SimWindow? Find(string name)
    {
        var n = name.Trim().Trim('"');
        if (n.Length == 0) return null;
        return Stack.LastOrDefault(w => w.Title.Contains(n, StringComparison.OrdinalIgnoreCase))
            ?? Stack.LastOrDefault(w => w.Process.Equals(n, StringComparison.OrdinalIgnoreCase));
    }

    public bool Open(string name, out string result)
    {
        Acted?.Invoke();
        bool ok = Start(name);
        result = ok ? $"switched to {Foreground?.Title}" : $"no app named '{name}'";
        return ok;
    }

    public bool FocusWindow(string query, out string result)
    {
        lock (Gate)
        {
            Acted?.Invoke();
            var w = Find(query);
            if (w != null) { Raise(w); Log("focused:" + w.Title); }
            result = w != null ? $"focused {w.Title}" : $"no window matching '{query}'";
            return w != null;
        }
    }
}
