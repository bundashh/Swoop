using System.Diagnostics;
using System.Drawing;
using System.Text;

namespace Swoop.Agent;

/// <summary>Which window may come to the front because of what we just did.</summary>
internal enum WindowChange { None, SameApp, Anywhere }

/// <summary>What happened to the action lines of one model reply.</summary>
internal sealed class Batch(Observation view, nint foreground)
{
    /// <summary>The observation the model is answering; ids and image points refer to it.</summary>
    public readonly Observation View = view;
    /// <summary>The foreground window just before that observation.</summary>
    public readonly nint Foreground = foreground;

    public readonly List<string> Ran = [], NotRun = [];
    public string? Failed, Answer, Question, Said, Reply;
    /// <summary>Team mode: whether this reply was offered the helper, the brief it wrote, and why the helper stopped.</summary>
    public bool CanHandOff;
    public string? Brief, HandBack;
    /// <summary>No further line of this reply may run.</summary>
    public bool Stopped;
    public int Actions;
    /// <summary>An open or focus ran, so the view no longer describes what is in front.</summary>
    public bool Switched;

    /// <summary>An app was opened or focused and its window may not be in front yet.</summary>
    public (nint Before, string Name, string Result)? PendingApp;
    /// <summary>Pause owed to the previous action before the next one is sent.</summary>
    public (int Min, int Max, bool ExpectChange)? Gap;

    /// <summary>The window keystrokes are meant for; it moves only when something we did could have moved it.</summary>
    public nint Expected = view.Window != 0 ? view.Window : foreground;
    public bool Adopted;
    public WindowChange MayChange;
    /// <summary>The screen just before the last click or Enter, and whether that should visibly change it.</summary>
    public object? Mark;
    public bool ExpectChange;
    /// <summary>How long a screen that has not changed yet is waited for, when it is expected to.</summary>
    public int ChangeStart;
    /// <summary>Running since the last input was sent; the pauses before the next view count from there.</summary>
    public Stopwatch? Since;
    /// <summary>How long to let the screen settle before the next view.</summary>
    public int SettleMin, SettleMax;

    public void Settle(int min, int max)
    {
        SettleMin = Math.Max(SettleMin, min);
        SettleMax = Math.Max(SettleMax, max);
    }

    public void Fail(string what, string why)
    {
        if (Stopped) { NotRun.Add(what); return; }
        Failed = $"{what} ({why})";
        Stopped = true;
    }
}

/// <summary>Everything sent to the model or shown in a confirmation. Every token costs time, so it stays terse.</summary>
internal static class Messages
{
    const int NameLength = 70, ValueLength = 60, TitleLength = 80, MaxWindows = 10;

    public static string Screen(Observation o)
    {
        var b = new StringBuilder();
        b.Append("Front: \"").Append(Clean(o.WindowTitle, TitleLength)).Append('"');
        if (o.ProcessName.Length > 0) b.Append(" (").Append(o.ProcessName).Append(')');
        b.Append('\n');

        int n = 0;
        foreach (var w in o.Windows)
        {
            if (w.Handle == o.Window || w.Title.Length == 0) continue;
            if (n == MaxWindows) break;
            b.Append(n++ == 0 ? "Also open: " : "; ").Append('"').Append(Clean(w.Title, 50)).Append("\" ").Append(w.ProcessName);
        }
        if (n > 0) b.Append('\n');

        foreach (var e in o.Elements)
        {
            b.Append(e.Id).Append(' ').Append(e.Role);
            if (e.Name.Length > 0) b.Append(" \"").Append(Clean(e.Name, NameLength)).Append('"');
            if (!e.IsPassword && !string.IsNullOrEmpty(e.Value) && e.Value != e.Name) b.Append(" =").Append(Clean(e.Value, ValueLength));
            if (o.Shot is { } shot && shot.Bounds.Contains(e.Center))
            {
                var p = shot.ToImage(e.Center);
                b.Append(" @").Append(p.X).Append(',').Append(p.Y);
            }
            if (e.Focused) b.Append(" focused");
            if (!e.Enabled) b.Append(" disabled");
            if (e.IsPassword) b.Append(" password");
            b.Append('\n');
        }
        if (o.Shot is null) b.Append("(no screenshot)\n");
        return b.ToString().TrimEnd('\n');
    }

    public static string Results(Batch batch, bool dryRun)
    {
        var b = new StringBuilder("Results:");
        if (batch.Ran.Count > 0) b.Append("\nran: ").AppendJoin("; ", batch.Ran);
        if (batch.Failed is not null) b.Append("\nfailed: ").Append(batch.Failed);
        if (batch.NotRun.Count > 0) b.Append("\nnot run: ").AppendJoin("; ", batch.NotRun);
        if (batch.Ran.Count == 0 && batch.Failed is null && batch.NotRun.Count == 0) b.Append(" no actions ran");
        // The next turn is a fresh session: it has not seen these.
        if (batch.Said is not null) b.Append("\nyou said: ").Append(Clean(batch.Said, 300, keepQuotes: true));
        if (batch.Question is not null) b.Append("\nyou asked: ").Append(Clean(batch.Question, 300, keepQuotes: true));
        if (dryRun) b.Append("\n(dry run: nothing is really performed, the screen will not change)");
        return b.ToString();
    }

    /// <summary>A sentence to add when the new view looks like the old one, else null.</summary>
    public static string? Unchanged(Observation before, Observation after)
    {
        if (before.Window != after.Window || before.WindowTitle != after.WindowTitle || !before.Elements.SequenceEqual(after.Elements)) return null;
        bool samePicture = before.Shot is { } a && after.Shot is { } b
            ? a.Jpeg.AsSpan().SequenceEqual(b.Jpeg)
            : before.Shot is null && after.Shot is null;
        if (samePicture) return "Nothing visibly changed.";
        return before.Elements.Count > 0 ? "Title and elements are the same as before." : null;
    }

    public static string Describe(AgentAction action, int textLength = 40) => action switch
    {
        ClickAction c => $"{(c.Button == MouseButton.Right ? "rclick" : c.Button == MouseButton.Middle ? "mclick" : c.Count == 2 ? "dclick" : "click")} {c.Target}",
        HoverAction h => $"hover {h.Target}",
        DragAction d => $"drag {d.From} -> {d.To}",
        ScrollAction s => $"scroll {s.Direction.ToString().ToLowerInvariant()} {s.Notches}{(s.At is { } at ? $" at {at}" : "")}",
        TypeAction t => $"type \"{Clean(t.Text.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\t", "\\t"), textLength, keepQuotes: true)}\"",
        KeyAction k => $"key {k.Combo}",
        OpenAction o => $"open {o.App}",
        FocusAction f => $"focus \"{f.Window}\"",
        WaitAction w => $"wait {w.Milliseconds}",
        LookAction => "look",
        DrawAction d => $"draw {d.Kind.ToString().ToLowerInvariant()} {string.Join(' ', d.Points.Take(4))}{(d.Text is null ? "" : " \"" + Clean(d.Text, textLength) + "\"")}",
        EraseAction => "erase",
        NoteAction n => $"note {Clean(n.Text, textLength)}",
        RememberAction r => $"remember {Clean(r.Fact, textLength)}",
        SayAction s => $"say {Clean(s.Text, textLength)}",
        ConfirmAction c => $"confirm {Clean(c.Reason, textLength)}",
        AskAction a => $"ask {Clean(a.Question, textLength)}",
        DoneAction d => $"done {Clean(d.Answer, textLength)}".TrimEnd(),
        HandoffAction => "handoff",
        HandBackAction h => $"handback {Clean(h.Why, textLength)}".TrimEnd(),
        _ => action.GetType().Name
    };

    /// <summary>
    /// What the owner is asked to approve. The dialog has room for only a few lines, so the reason and the target come
    /// first, and long text is shown by its start and end with its length.
    /// </summary>
    public static string Confirmation(AgentAction action, UiElement? element, string? reason)
    {
        var b = new StringBuilder();
        foreach (var line in (reason ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            b.Append(Clean(line, 140, keepQuotes: true)).Append('\n');
        var type = action as TypeAction;
        b.Append(type is null ? Describe(action) : "type");
        if (element is not null)
        {
            b.Append(type is null ? " on " : " into ").Append(element.Role);
            if (element.Name.Length > 0) b.Append(" \"").Append(Clean(element.Name, 40)).Append('"');
        }
        if (type is not null) b.Append(":\n").Append(Preview(type.Text));
        return b.ToString();
    }

    static string Preview(string text)
    {
        const int Head = 70, Tail = 50;
        var s = Clean(text.Replace("\n", "\\n").Replace("\t", "\\t"), int.MaxValue, keepQuotes: true);
        return s.Length <= Head + Tail + 10 ? $"\"{s}\"" : $"\"{s[..Head]} … {s[^Tail..]}\" ({text.Length} characters)";
    }

    /// <summary>One line, bounded length: screen text must not be able to fake lines of a message.</summary>
    public static string Clean(string s, int max, bool keepQuotes = false)
    {
        bool dirty = s.Length > max;
        for (int i = 0; !dirty && i < s.Length; i++)
            dirty = char.IsControl(s[i]) || s[i] is '\u2028' or '\u2029' || s[i] == '"' && !keepQuotes;
        if (!dirty) return s;
        var b = new StringBuilder(Math.Min(s.Length, max + 1));
        foreach (char c in s)
        {
            if (b.Length == max) { b.Append('…'); break; }
            b.Append(char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c == '"' && !keepQuotes ? '\'' : c);
        }
        return b.ToString();
    }
}
