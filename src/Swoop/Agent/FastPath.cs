using System.Text.RegularExpressions;

namespace Swoop.Agent;

/// <summary>Unmistakable commands handled locally, without the model. Anything doubtful returns null.</summary>
public static class FastPath
{
    const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    static readonly Regex LeadingFiller = new(
        @"^(?:(?:hey|hi|yo|ok|okay|alright|all right|um+|uh+|so|now|and|swoop|please|just|quickly|kindly|actually|go ahead and|" +
        @"(?:can|could|would|will) you|i(?: want|'d like| would like| need) you to)\b[\s,.!:;\-]*)+", Opt);
    static readonly Regex TrailingFiller = new(
        @"(?:[\s,.!?]+(?:please|thanks|thank you|for me|right now|now|swoop|real quick|quickly))+$", Opt);
    static readonly Regex Scroll = new(
        @"^scroll(?<way> way)?(?: (?<pre>a bit|a little(?: bit)?|a lot))? (?<dir>up|down)(?: (?<amount>a bit|a little(?: bit)?|slightly|a tiny bit|a lot|a bunch|way more|more|some more|a bit more|again|the page))?$", Opt);
    static readonly Regex Press = new(@"^(?:press|hit|tap)(?<the> the)? (?<keys>.+?)(?<suffix> key| button)?$", Opt);
    static readonly Regex Type = new(@"^(?<verb>type(?: out)?|write(?: out)?)(?:\s*[:,]\s*|\s+)(?<text>.+)$", Opt | RegexOptions.Singleline);
    static readonly Regex Open = new(@"^(?<verb>open(?: up)?|launch|fire up|switch(?: over| back)? to)(?<the> the)? (?<name>.+?)(?<app> app| application)?$", Opt);

    // Phrase -> (key chord, repeat, what to say).
    static readonly Dictionary<string, (string Key, int Times, string Done)> Phrases = Build(
        ("ctrl+w", 1, "Closed the tab.", "close tab|close this tab|close the tab|close that tab|close current tab|close the current tab"),
        ("ctrl+t", 1, "New tab.", "new tab|open new tab|open a new tab|open another tab"),
        ("ctrl+shift+t", 1, "Reopened the tab.", "reopen tab|reopen the tab|reopen that tab|reopen closed tab|reopen the closed tab|reopen last tab|reopen the last tab|reopen last closed tab|reopen the last closed tab|restore tab"),
        ("ctrl+tab", 1, "Next tab.", "next tab|go to the next tab|switch to the next tab|go to next tab|switch to next tab"),
        ("ctrl+shift+tab", 1, "Previous tab.", "previous tab|prev tab|go to the previous tab|switch to the previous tab|go to previous tab|switch to previous tab"),
        ("alt+left", 1, "Went back.", "go back|go back a page|go back one page"),
        ("alt+right", 1, "Went forward.", "go forward|go forward a page|go forward one page"),
        ("f5", 1, "Refreshed.", "refresh|refresh the page|refresh this page|refresh page|reload|reload the page|reload this page|reload page"),
        ("ctrl+c", 1, "Copied.", "copy|copy that|copy this|copy the selection"),
        ("ctrl+v", 1, "Pasted.", "paste|paste that|paste it|paste here|paste it here|paste that here"),
        ("ctrl+z", 1, "Undone.", "undo|undo that"),
        ("ctrl+y", 1, "Redone.", "redo|redo that"),
        ("ctrl+a", 1, "Selected all.", "select all|select everything"),
        ("ctrl+s", 1, "Saved.", "save|save this|save it|save the file|save this file|save the document|save this document"),
        ("minimize", 1, "Minimized.", "minimize|minimise|minimize this|minimize window|minimize this window|minimize the window|minimise this window|minimise the window"),
        ("win+d", 1, "Desktop.", "show desktop|show the desktop|show my desktop|go to desktop|go to the desktop|minimize everything|minimize all windows|minimize all"),
        ("volumeup", 3, "Louder.", "volume up|turn the volume up|turn up the volume|turn volume up|louder"),
        ("volumedown", 3, "Quieter.", "volume down|turn the volume down|turn down the volume|turn volume down|quieter"),
        ("volumemute", 1, "Toggled mute.", "mute|unmute|volume mute|mute the volume|mute volume|mute the sound|unmute the sound|mute the computer"),
        ("playpause", 1, "Play/pause.", "play|pause|play pause|play/pause|pause the music|pause the video"),
        ("ctrl+plus", 1, "Zoomed in.", "zoom in"),
        ("ctrl+minus", 1, "Zoomed out.", "zoom out"),
        ("ctrl+0", 1, "Zoom reset.", "reset zoom|reset the zoom"));

    static Dictionary<string, (string, int, string)> Build(params (string Key, int Times, string Done, string Says)[] rows) =>
        rows.SelectMany(r => r.Says.Split('|').Select(s => (s, r))).ToDictionary(x => x.s, x => (x.r.Key, x.r.Times, x.r.Done));

    /// <summary>
    /// A command that nothing more is likely to be added to, so listening can end a little sooner. Single words are
    /// left out except those that do not start longer requests.
    /// </summary>
    public static bool IsClosed(string utterance)
    {
        var text = LeadingFiller.Replace(utterance.Trim(), "").TrimEnd(' ', '.', '!', '?', ',', ';', '…').ToLowerInvariant();
        text = Regex.Replace(TrailingFiller.Replace(text, ""), @"\s+", " ");
        return Phrases.ContainsKey(text) && (text.Contains(' ') || text is "refresh" or "reload" or "undo" or "redo" or "mute" or "unmute")
            || Scroll.IsMatch(text);
    }

    public static IReadOnlyList<AgentAction>? TryParse(string utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance) || utterance.Length > 300) return null;
        var text = utterance.Trim().Replace('’', '\'').Replace('“', '"').Replace('”', '"');
        text = LeadingFiller.Replace(text, "");

        // Typed text keeps its case and punctuation, so it is handled before trailing cleanup.
        if (Type.Match(text) is { Success: true } t) return TypeText(t.Groups["verb"].Value, t.Groups["text"].Value);

        text = text.TrimEnd(' ', '.', '!', '?', ',', ';', '…');
        text = TrailingFiller.Replace(text, "").TrimEnd(' ', '.', '!', '?', ',', ';', '…');
        text = Regex.Replace(text, @"\s+", " ");
        if (text.Length == 0) return null;

        var phrase = text.Replace(",", "").ToLowerInvariant();
        if (Regex.IsMatch(phrase, @"^(?:(?:clear|erase|remove|hide) (?:the |your |my |all (?:the )?)?(?:drawing|drawings|marks|annotations|doodles)|clear (?:the )?screen)$"))
            return [new EraseAction(), new DoneAction("Cleared.")];
        if (Phrases.TryGetValue(phrase, out var p))
            return [.. Enumerable.Repeat<AgentAction>(new KeyAction(p.Key), p.Times), new DoneAction(p.Done)];

        if (Scroll.Match(phrase) is { Success: true } s) return ScrollBy(s);
        if (Press.Match(text) is { Success: true } k) return PressKey(k);
        if (Open.Match(text) is { Success: true } o) return OpenApp(o);
        return null;
    }

    static IReadOnlyList<AgentAction> ScrollBy(Match m)
    {
        var amount = $"{m.Groups["pre"].Value} {m.Groups["amount"].Value}";
        int notches = m.Groups["way"].Success || Regex.IsMatch(amount, "a lot|a bunch|way more") ? 10
            : Regex.IsMatch(amount, "bit|little|slightly") ? 2 : 3;
        var down = m.Groups["dir"].Value == "down";
        return [new ScrollAction(down ? ScrollDirection.Down : ScrollDirection.Up, notches),
                new DoneAction(down ? "Scrolled down." : "Scrolled up.")];
    }

    static IReadOnlyList<AgentAction>? PressKey(Match m)
    {
        var spoken = m.Groups["keys"].Value.ToLowerInvariant();
        spoken = Regex.Replace(spoken, @"\b(page|back|space) (up|down|space|bar)\b", x => x.Value switch
        {
            "page up" => "pageup", "page down" => "pagedown", "back space" => "backspace", "space bar" => "space", _ => x.Value,
        });
        spoken = Regex.Replace(spoken, @"\b(?:(up|down|left|right) arrow|arrow (up|down|left|right))\b", "$1$2");

        var tokens = spoken.Split([' ', '+', '-'], StringSplitOptions.RemoveEmptyEntries);
        var combo = new List<string>();
        string? key = null;
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token is "plus" or "and" && i > 0 && i < tokens.Length - 1) continue;
            if (key != null) return null;   // only modifiers may precede the key
            var mod = token switch { "ctrl" or "control" => "ctrl", "shift" => "shift", "alt" => "alt", "win" or "windows" => "win", _ => null };
            if (mod != null) { combo.Add(mod); continue; }
            key = token switch
            {
                "enter" or "return" => "enter",
                "esc" or "escape" => "esc",
                "del" or "delete" => "delete",
                "tab" or "space" or "backspace" or "insert" or "home" or "end" or "pageup" or "pagedown"
                    or "up" or "down" or "left" or "right" or "plus" or "minus" => token,
                "spacebar" => "space",
                _ when token.Length == 1 && char.IsAsciiLetterOrDigit(token[0]) => token,
                _ when Regex.IsMatch(token, "^f([1-9]|1[0-2])$") => token,
                _ => null,
            };
            if (key == null) return null;
        }
        if (key != null) combo.Add(key);
        else if (combo is not ["win"]) return null;
        var chord = string.Join('+', combo);

        // "press the delete button" means something on screen, not the keyboard.
        if (m.Groups["suffix"].Value.Equals(" button", StringComparison.OrdinalIgnoreCase) && chord is not ("enter" or "win")) return null;
        return [new KeyAction(chord), new DoneAction($"Pressed {chord}.")];
    }

    // First words that make "type X" / "write X" a request to compose or a reference, not literal text.
    static readonly Regex NotLiteral = new(
        @"^(?:a|an|the|my|your|his|her|their|our|this|that|these|those|it|them|me|him|us|something|some|anything|everything|whatever|what|same|another|" +
        @"up|down|back|in|into|to|about|over|code|email|message|reply|response|letter|story|poem|essay|note|summary|post|tweet|function|script)\b", Opt);
    static readonly Regex Compound = new(
        @"\b(?:and|then|into|after that|followed by|instead|for me|(?:press|hit) (?:enter|return|tab)|send it|(?:in|on|to) (?:the|my|this|that)|in (?:notepad|word|chrome|edge|excel|outlook|discord|slack))\b", Opt);
    static readonly Regex Composing = new(@"\b(?:a|an|about|email|message|code|letter|poem|story|essay|reply)\b", Opt);

    static IReadOnlyList<AgentAction>? TypeText(string verb, string text)
    {
        text = Regex.Replace(text.Trim(), @"\s*,\s*(?:please|thanks|thank you|swoop|for me)[.!?]*$", "", RegexOptions.IgnoreCase);
        if (text.Length > 2 && text[^1] is '.' or ',' && text[^2] is '"') text = text[..^1];   // speech period after a quote
        if (text.Length >= 2 && (text[0] == '"' && text[^1] == '"' || text[0] == '\'' && text[^1] == '\''))
        {
            var inner = text[1..^1];
            if (inner.Length == 0 || inner.Contains(text[0]) && text[0] == '"') return null;
            return Typed(inner);
        }
        if (text.EndsWith('.') && !text.EndsWith("..")) text = text[..^1].TrimEnd();
        if (text.Length == 0 || text.Contains('\n') || text.Contains('"')) return null;
        if (NotLiteral.IsMatch(text) || Compound.IsMatch(text)) return null;
        if (verb.StartsWith("write", StringComparison.OrdinalIgnoreCase) && Composing.IsMatch(text)) return null;
        return Typed(text);

        static IReadOnlyList<AgentAction> Typed(string s) => [new TypeAction(s), new DoneAction("Typed it.")];
    }

    // Multi-word (or otherwise rejected-looking) names that really are apps.
    static readonly HashSet<string> KnownApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "calculator", "notepad", "paint", "chrome", "google chrome", "edge", "microsoft edge", "firefox", "spotify", "discord", "steam",
        "slack", "teams", "microsoft teams", "outlook", "word", "excel", "powerpoint", "onenote", "settings", "terminal", "windows terminal",
        "command prompt", "powershell", "file explorer", "explorer", "task manager", "control panel", "snipping tool", "camera", "photos",
        "clock", "microsoft store", "visual studio", "visual studio code", "vs code", "vscode", "blender", "roblox", "roblox studio",
        "claude", "obs", "vlc", "zoom",
    };

    // Words that point at something on screen, a website, or a folder rather than naming an app.
    static readonly HashSet<string> NotAppWords = new(
        ("it its that this these those them one ones a an my your his her their our and then or but about from with in on for to of at by " +
         "first second third fourth fifth last next previous latest newest oldest recent new other another same all top bottom left right middle " +
         "up down here there more email emails mail message messages file files folder folders link links tab tabs window windows document documents " +
         "doc page pages site website url menu button box bar panel sidebar dialog dropdown list search result results attachment picture pictures " +
         "image photo video song chat conversation article story post comment channel server playlist project inbox reply compose profile cart home " +
         "help details history bookmarks downloads desktop pdf spreadsheet mode dark light theme view screen browser private browsing fullscreen full " +
         "youtube google gmail reddit twitter x facebook amazon github wikipedia instagram linkedin tiktok").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    static IReadOnlyList<AgentAction>? OpenApp(Match m)
    {
        var name = m.Groups["name"].Value;
        var switching = m.Groups["verb"].Value.StartsWith("switch", StringComparison.OrdinalIgnoreCase);
        if (!KnownApps.Contains(name))
        {
            var words = name.Split(' ');
            if (words.Length > 3 || words.Any(w => NotAppWords.Contains(w) || !Regex.IsMatch(w, @"^[\p{L}\p{Nd}][\p{L}\p{Nd}+#'&\-]*$")))
                return null;
            // "open the invoice" is probably on screen; "the" is only trusted for well-known apps or "... app".
            if (!switching && m.Groups["the"].Success && !m.Groups["app"].Success) return null;
        }
        return switching
            ? [new FocusAction(name), new DoneAction($"Switched to {name}.")]
            : [new OpenAction(name), new DoneAction($"Opened {name}.")];
    }
}
