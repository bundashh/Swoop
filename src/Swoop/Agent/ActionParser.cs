using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;

namespace Swoop.Agent;

/// <summary>One line of the grammar in Prompt.cs to one action. Lenient about decoration, strict about targets.</summary>
public static partial class ActionParser
{
    const int MaxWaitMs = 10_000;

    [GeneratedRegex(@"^(?:(?:[-*•>]|\d{1,2}[.)])\s+)+")]
    private static partial Regex Bullet();

    [GeneratedRegex(@"^(left|right|double|middle)[ -]?click(?![a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex TwoWordClick();

    [GeneratedRegex(@"^[A-Za-z]+(?=$|[\s:.!,\[#""])")]
    private static partial Regex VerbWord();

    [GeneratedRegex(@"^(?:(?:on|at|element|point)\s+)*[\[(#@<]*\s*(\d{1,5})(?:\s*,\s*(\d{1,5}))?\s*[\])>]*", RegexOptions.IgnoreCase)]
    private static partial Regex TargetPattern();

    [GeneratedRegex(@"^(up|down|left|right)\b(?:\s+(\d{1,3})(?![\d,]))?(?:\s*(?:notches|notch|times|x)\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex ScrollPattern();

    [GeneratedRegex(@"^(\d{1,7}(?:\.\d+)?)\s*(ms|milliseconds?|s|secs?|seconds?)?[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex WaitPattern();

    /// <summary>True when the line opens with a grammar verb, whether or not the rest of it parses.</summary>
    public static bool StartsWithVerb(string line) => Split(line, out _, out _, out _);

    /// <summary>Null for blank lines, fences, prose and malformed actions.</summary>
    public static AgentAction? Parse(string line)
    {
        if (!Split(line, out var verb, out var asWritten, out var rest)) return null;
        switch (verb)
        {
            case "click": return Click(rest, MouseButton.Left, 1);
            case "rclick": return Click(rest, MouseButton.Right, 1);
            case "dclick": return Click(rest, MouseButton.Left, 2);
            case "mclick": return Click(rest, MouseButton.Middle, 1);
            case "hover": return TryTarget(rest, out var h) ? new HoverAction(h) : null;
            case "drag": return Drag(rest);
            case "scroll": return Scroll(rest);
            case "type": return Type(rest, asWritten == "type");
            case "key": return Key(rest);
            case "open":
                var app = Name(rest, out bool quotedApp);
                if (app.Length is 0 or > 60) return null;
                // "Open the File menu" is prose, not an app name.
                return !quotedApp && (app.StartsWith("the ", StringComparison.OrdinalIgnoreCase) || app.StartsWith("a ", StringComparison.OrdinalIgnoreCase))
                    ? null : new OpenAction(app);
            case "focus":
                var window = Name(rest, out _);
                return window.Length is 0 or > 120 ? null : new FocusAction(window);
            case "wait": return Wait(rest);
            case "look": return rest.Trim('.', '!', ' ').Length == 0 ? new LookAction() : null;
            case "say": return Unquote(rest) is { Length: > 0 } said ? new SayAction(said) : null;
            case "ask": return Unquote(rest) is { Length: > 0 } question ? new AskAction(question) : null;
            case "confirm": return new ConfirmAction(Unquote(rest));
            case "done": return new DoneAction(Unquote(rest));
            case "draw": return Draw(rest);
            case "note": return Unquote(rest) is { Length: > 0 } noted ? new NoteAction(noted) : null;
            case "remember": return Unquote(rest) is { Length: > 0 } fact ? new RememberAction(fact) : null;
            // The brief may go on over further lines, so none on this one is not yet a fault.
            case "handoff": return new HandoffAction(Unquote(rest));
            case "handback": return new HandBackAction(Unquote(rest));
            case "erase": return rest.Trim('.', '!', ' ').ToLowerInvariant() is "" or "all" or "drawing" or "drawings" or "everything" ? new EraseAction() : null;
            default: return null;
        }
    }

    static bool Split(string? line, out string verb, out string asWritten, out string rest)
    {
        verb = asWritten = rest = "";
        if (string.IsNullOrWhiteSpace(line)) return false;
        var s = Bullet().Replace(line.Trim(), "");
        if (s.StartsWith("```")) return false;
        if (s.Length > 1 && s[0] == '`' && s[^1] == '`') s = s[1..^1].Trim();
        s = TwoWordClick().Replace(s, m => char.ToLowerInvariant(m.Groups[1].Value[0]) switch { 'r' => "rclick", 'd' => "dclick", 'm' => "mclick", _ => "click" });
        var match = VerbWord().Match(s);
        if (!match.Success) return false;
        asWritten = match.Value;
        verb = asWritten.ToLowerInvariant() switch
        {
            "press" => "key",
            // Only as written in the grammar: "Note: ..." and "Remember to ..." are prose.
            "note" or "remember" when asWritten is "note" or "remember" => asWritten,
            "handoff" or "handback" when asWritten is "handoff" or "handback" => asWritten,
            var v and ("click" or "rclick" or "dclick" or "mclick" or "hover" or "drag" or "scroll" or "type" or "key"
                or "open" or "focus" or "wait" or "look" or "say" or "confirm" or "ask" or "done" or "draw" or "erase") => v,
            _ => ""
        };
        if (verb.Length == 0) return false;
        int i = match.Length;
        if (i < s.Length && s[i] is ':' or '.' or '!' or ',') i++;
        rest = s[i..].Trim();
        return true;
    }

    /// <summary>A target at the start of <paramref name="s"/>, followed by nothing but punctuation or a remark.</summary>
    static bool TryTarget(string s, out Target target)
    {
        target = default;
        var m = TargetPattern().Match(s);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out int a) || !IsRemark(s[m.Length..])) return false;
        target = m.Groups[2].Success ? Target.At(a, int.Parse(m.Groups[2].Value)) : Target.Id(a);
        return true;
    }

    static bool IsRemark(string tail)
    {
        tail = tail.Trim();
        return tail.Trim('.', ';', '!').Length == 0 || tail[0] is '(' or '"' or '#' or '—' or '–' || tail.StartsWith("//") || tail.StartsWith("- ");
    }

    static AgentAction? Click(string rest, MouseButton button, int count) =>
        TryTarget(rest, out var t) ? new ClickAction(t, button, count) : null;

    [GeneratedRegex(@"\s+(red|yellow|green|blue|white|orange|purple|pink|black)\s*[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingColor();

    [GeneratedRegex(@"^(\d{1,5}(?:\s*,\s*\d{1,5})?)\s+(.+)$")]
    private static partial Regex LabelPattern();

    static AgentAction? Draw(string rest)
    {
        string? color = null;
        if (TrailingColor().Match(rest) is { Success: true } c)
        {
            color = c.Groups[1].Value.ToLowerInvariant();
            rest = rest[..c.Index];
        }
        var words = rest.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2 || !Enum.TryParse<ShapeKind>(words[0], ignoreCase: true, out var kind) || !Enum.IsDefined(kind)) return null;
        var spec = words[1].Trim();

        if (kind == ShapeKind.Text)
        {
            var label = LabelPattern().Match(spec);
            if (!label.Success || !TryTarget(label.Groups[1].Value, out var where)) return null;
            var text = Unquote(label.Groups[2].Value);
            return text.Length is 0 or > 200 ? null : new DrawAction(kind, [where], null, text.Replace("\\n", "\n"), color);
        }

        spec = Regex.Replace(spec.TrimEnd('.', '!'), @"\s*,\s*", ",");
        spec = Regex.Replace(spec, @"->|→|=>|\bfrom\b|\bto\b|\band\b|;", " ", RegexOptions.IgnoreCase);
        var targets = new List<Target>();
        int? radius = null;
        foreach (var token in spec.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // A bare number after a circle's centre point is its radius.
            if (kind == ShapeKind.Circle && targets is [{ ImagePoint: not null }] && radius is null && int.TryParse(token, out var r)) { radius = r; continue; }
            if (!TryTarget(token, out var target) || targets.Count >= 80) return null;
            targets.Add(target);
        }
        bool enough = kind switch
        {
            ShapeKind.Circle => targets.Count is 1 or 2,
            ShapeKind.Box or ShapeKind.Highlight => targets.Count == 2 || targets is [{ ElementId: not null }],
            ShapeKind.Arrow or ShapeKind.Line => targets.Count == 2,
            _ => targets.Count >= 2,
        };
        return enough ? new DrawAction(kind, targets, radius, null, color) : null;
    }

    static AgentAction? Drag(string rest)
    {
        foreach (var arrow in (string[])["->", "→", "=>", " to "])
        {
            int at = rest.IndexOf(arrow, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            var left = rest[..at].Trim();
            if (left.StartsWith("from ", StringComparison.OrdinalIgnoreCase)) left = left[5..];
            return TryTarget(left, out var from) && TryTarget(rest[(at + arrow.Length)..].Trim(), out var to)
                ? new DragAction(from, to) : null;
        }
        return null;
    }

    static AgentAction? Scroll(string rest)
    {
        var m = ScrollPattern().Match(rest);
        if (!m.Success) return null;
        var direction = Enum.Parse<ScrollDirection>(m.Groups[1].Value, ignoreCase: true);
        int notches = m.Groups[2].Success ? Math.Clamp(int.Parse(m.Groups[2].Value), 1, 50) : 3;
        var tail = rest[m.Length..].Trim();
        if (IsRemark(tail)) return new ScrollAction(direction, notches);
        if (!(tail.StartsWith("at ", StringComparison.OrdinalIgnoreCase) || tail.StartsWith("on ", StringComparison.OrdinalIgnoreCase) || tail[0] == '@')) return null;
        return TryTarget(tail, out var at) ? new ScrollAction(direction, notches, at) : null;
    }

    static AgentAction? Type(string rest, bool lowerVerb)
    {
        if (rest.Length == 0) return null;
        string text;
        if (rest[0] is '"' or '“')
        {
            // Up to the last quote, so unescaped inner quotes survive.
            int last = rest.LastIndexOfAny(['"', '”']);
            text = last > 0 ? rest[1..last] : rest[1..];
        }
        else if (rest.Length > 1 && rest[0] is '\'' or '`' && rest[^1] == rest[0]) text = rest[1..^1];
        // Unquoted text is only trusted in the exact lower-case form, so that prose never gets typed.
        else if (lowerVerb) text = rest;
        else return null;
        text = Unescape(text);
        return text.Length == 0 ? null : new TypeAction(text);
    }

    // A Windows path written with single backslashes, where "\n" and "\t" are just the starts of names.
    [GeneratedRegex(@"^\\\\[\w.$-]+\\(?!\\)|^[A-Za-z]:\\(?!\\)|(?<![A-Za-z])[A-Za-z]:\\(?!\\)(?:[^\\]*\\(?!\\)|[^\\]*\.\w{1,5}\b)|%\w+%\\(?!\\)")]
    private static partial Regex RawPath();

    static string Unescape(string s)
    {
        if (!s.Contains('\\')) return s;
        if (RawPath().IsMatch(s))
        {
            // Only a final \n or \t is still meant as a key press.
            var tail = "";
            while (s.Length > 2 && s[^2] == '\\' && s[^1] is 'n' or 't') (s, tail) = (s[..^2], (s[^1] == 'n' ? "\n" : "\t") + tail);
            return s.Replace("\\\"", "\"") + tail;
        }
        var b = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c != '\\' || i + 1 == s.Length) { b.Append(c); continue; }
            switch (s[++i])
            {
                case 'n': b.Append('\n'); break;
                case 't': b.Append('\t'); break;
                case 'r': break;
                case '"': b.Append('"'); break;
                case '\'': b.Append('\''); break;
                case '\\': b.Append('\\'); break;
                default: b.Append('\\').Append(s[i]); break;
            }
        }
        return b.ToString();
    }

    static AgentAction? Key(string rest)
    {
        var k = rest.Trim().Trim('"', '\'', '`').ToLowerInvariant();
        if (k.Length > 1 && k[^1] == '.' && char.IsLetterOrDigit(k[^2])) k = k[..^1];
        k = Regex.Replace(k, @"(?<=\S)\s*\+\s*(?=\S)", "+");
        k = Regex.Replace(k, @"\bpage[ _-](up|down)\b", "page$1");
        k = Regex.Replace(k, @"\barrow[ _-]?(up|down|left|right)\b|\b(up|down|left|right)[ _-]?arrow\b", "$1$2");
        k = Regex.Replace(k, @"\breturn\b", "enter");
        return k.Length is 0 or > 40 || k.Any(char.IsWhiteSpace) ? null : new KeyAction(k);
    }

    static AgentAction? Wait(string rest)
    {
        if (rest.Length == 0) return new WaitAction(500);
        var m = WaitPattern().Match(rest);
        if (!m.Success) return null;
        double n = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var unit = m.Groups[2].Value.ToLowerInvariant();
        if (unit.StartsWith('s')) n *= 1000;
        return new WaitAction((int)Math.Min(n, MaxWaitMs));
    }

    static string Unquote(string s)
    {
        s = s.Trim();
        return s.Length > 1 && (s[0] == '"' && s[^1] == '"' || s[0] == '“' && s[^1] == '”' || s[0] == '\'' && s[^1] == '\'')
            ? s[1..^1].Trim() : s;
    }

    static string Name(string rest, out bool quoted)
    {
        var s = rest.Trim();
        if (s.EndsWith('.')) s = s[..^1];
        var bare = Unquote(s);
        quoted = bare.Length != s.Length;
        return bare;
    }
}
