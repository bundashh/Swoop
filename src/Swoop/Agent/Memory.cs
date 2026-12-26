using System.Text.RegularExpressions;

namespace Swoop.Agent;

/// <summary>
/// Lasting facts and preferences in a small file the owner can edit: one per line. Only the lines that fit a
/// request are sent with it. Passwords, card numbers and codes are never written.
/// </summary>
public sealed partial class Memory(string path)
{
    public const int MaxFacts = 100, MaxFactChars = 200, MaxPerTurn = 6;
    const string Header = "# Swoop's memory: one fact per line, edit freely. Lines starting \"always:\" go with every request.";
    const string Secret = "I don't save passwords, card numbers or codes.";

    /// <summary>The app's folder, beside logs/.</summary>
    public static string Folder => Path.GetDirectoryName(Swoop.Ui.FileLog.Folder)!;
    public static string DefaultPath => Path.Combine(Folder, "memory.md");

    readonly object _gate = new();
    string? _last;

    public string FilePath => path;

    [GeneratedRegex(@"pass ?(word|code|phrase)|passwd|\bpwd\b|\bpin\s*(code|number|is\b|:|=|\d)|\bcvv\b|\bcvc\b|\botp\b|\b2fa\b|one[- ]?time|(security|verification|recovery|backup|login|access) (code|key|phrase)|seed phrase|\bsecret\b|api[- ]?key|\btoken\b|social security|card number|credit card|(?:\d[ -]?){12,}\d|\b\d{3}-\d{2}-\d{4}\b|\bcode\b.{0,15}\b\d{4,8}\b|\b(sk-|ghp_|xox[bp]-|AKIA)[\w-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex Secrets();

    [GeneratedRegex(@"^(?:(?:hey|hi|ok|okay|so|also|and|swoop|please|can you|could you|will you|would you)\b[\s,]*)+", RegexOptions.IgnoreCase)]
    private static partial Regex Filler();

    [GeneratedRegex(@"^(?<verb>remember|forget)\b[\s:,]*(?:(?:that|about|the fact that)\b[\s:,]*)?(?<rest>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Order();

    /// <summary>Signs that "remember ..." is about the screen, a question, or part of a bigger task: Claude's job.</summary>
    [GeneratedRegex(@"\?\s*$|^(when|what|how|where|why|who|if|the last|last|this|these)\b|\bthen\b|\band (open|click|type|send|go|search|write|close|play|draw|show|put|make)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForClaude();

    [GeneratedRegex(@"\b(remember|don'?t forget|keep in mind|from now on|in (the )?future|by default|make a note)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Asks();

    [GeneratedRegex(@"\b(i (like|love|prefer|hate|use|am|work|live|want you to)|i'?m|my [\w ]{1,20}(is|are)|call me|always|never)\b", RegexOptions.IgnoreCase)]
    private static partial Regex States();

    [GeneratedRegex(@"[\p{L}\p{N}]{3,}")]
    private static partial Regex Word();

    static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "you", "your", "with", "that", "this", "what", "open", "use", "want", "like", "when", "always",
        "never", "from", "into", "can", "could", "please", "are", "was", "not", "how", "who", "why", "where", "all", "any",
        "one", "new", "about", "have", "has", "will", "would", "then", "them", "its", "his", "her", "our", "get", "put",
        "make", "prefer", "love", "hate", "app", "apps", "remember", "forget", "click", "close", "type", "show", "tell", "some", "just",
    };

    /// <summary>The words that carry meaning, plurals folded together.</summary>
    static HashSet<string> Words(string text) => Word().Matches(text).Select(m => m.Value.ToLowerInvariant())
        .Where(w => !Common.Contains(w)).Select(w => w.Length > 3 && w[^1] == 's' ? w[..^1] : w).ToHashSet();

    public static bool IsSecret(string text) => Secrets().IsMatch(text);

    public IReadOnlyList<string> Facts()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(path)) return [];
                return File.ReadLines(path).Select(l => l.Trim()).Select(l => l.StartsWith("- ") ? l[2..].Trim() : l)
                    .Where(l => l.Length > 0 && l[0] != '#').Take(MaxFacts).Select(l => Messages.Clean(l, MaxFactChars, keepQuotes: true)).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        }
    }

    /// <summary>The preferences worth sending with a request: "always:" lines, then those sharing a word with it or naming the app.</summary>
    public IReadOnlyList<string> Relevant(string request, string app)
    {
        var asked = Words(request);
        app = app.ToLowerInvariant();
        return Facts()
            .Select(f => (Fact: f, Score: f.StartsWith("always:", StringComparison.OrdinalIgnoreCase) ? 100
                : Words(f).Sum(w => (asked.Contains(w) ? 1 : 0) + (app.Length > 0 && (w == app || w.Length >= 4 && app.Contains(w)) ? 1 : 0))))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).Take(MaxPerTurn).Select(x => x.Fact).ToList();
    }

    /// <summary>"remember ..." and "forget ..." are handled here. What to tell the owner, or null if this is not one.</summary>
    public string? Command(string request)
    {
        var m = Order().Match(Filler().Replace(request.Trim(), ""));
        if (!m.Success) return null;
        var rest = m.Groups["rest"].Value.Trim().TrimEnd('.', '!').Trim();

        if (m.Groups["verb"].Value.Equals("forget", StringComparison.OrdinalIgnoreCase))
        {
            // "forget it" means never mind, unless something was just saved.
            if (rest.ToLowerInvariant() is "" or "it" or "that" or "this" or "that one" or "it please")
                return _last is { } last && request.Contains("that", StringComparison.OrdinalIgnoreCase) ? Forget(last) : "Okay.";
            return rest.Length > 100 || ForClaude().IsMatch(rest) ? null : Forget(rest);
        }

        if (rest.StartsWith("to ", StringComparison.OrdinalIgnoreCase)) rest = rest[3..];
        if (rest.ToLowerInvariant() is "" or "it" or "that" || ForClaude().IsMatch(rest)) return null;
        return Add(rest);
    }

    /// <summary>
    /// Whether a "remember" line from Claude may be saved: only if the owner's own words asked for it, or stated a
    /// preference about the same thing. Text on the screen must not be able to plant a memory.
    /// </summary>
    public static bool OwnerAllows(string ownerWords, string fact) =>
        Asks().IsMatch(ownerWords) || States().IsMatch(ownerWords) && Words(ownerWords).Overlaps(Words(fact));

    public string Add(string fact)
    {
        fact = Messages.Clean(fact.Trim(), MaxFactChars, keepQuotes: true).TrimStart('#', '-', ' ');
        if (fact.Length == 0) return "Nothing to remember.";
        if (IsSecret(fact)) return Secret;
        if (fact.StartsWith("always", StringComparison.OrdinalIgnoreCase) && fact.Length > 7 && fact[6] is ' ' or ':' or ',')
            fact = "always: " + fact[7..].TrimStart(' ', ':', ',');
        lock (_gate)
        {
            var facts = Facts();
            if (facts.Contains(fact, StringComparer.OrdinalIgnoreCase)) return "I already have that.";
            if (facts.Count >= MaxFacts) return "My memory is full; ask me to forget something first.";
            try
            {
                var text = File.Exists(path) ? File.ReadAllText(path) : Header + "\n";
                if (!text.EndsWith('\n')) text += "\n";
                File.WriteAllText(path, text + fact + "\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "I could not save that: " + e.Message; }
            _last = fact;
        }
        return "Remembered: " + fact;
    }

    public string Forget(string what)
    {
        what = what.Trim();
        bool all = what.ToLowerInvariant() is "everything" or "all" or "everything about me" or "all of it" or "everything you know about me";
        var words = Words(what);
        lock (_gate)
        {
            try
            {
                if (!File.Exists(path)) return "I have nothing saved about that.";
                var gone = new List<string>();
                var kept = new List<string>();
                foreach (var line in File.ReadAllLines(path))
                {
                    var fact = line.Trim();
                    bool match = fact.Length > 0 && fact[0] != '#'
                        && (all || fact.Contains(what, StringComparison.OrdinalIgnoreCase) || words.Count > 0 && words.IsSubsetOf(Words(fact)));
                    (match ? gone : kept).Add(line);
                }
                if (gone.Count == 0) return "I have nothing saved about that.";
                if (all) File.Copy(path, path + ".bak", true);
                File.WriteAllLines(path, kept);
                _last = null;
                return all ? $"Forgot everything ({gone.Count}); the old file is memory.md.bak."
                    : "Forgot: " + Messages.Clean(string.Join("; ", gone), 200, keepQuotes: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "I could not change the memory file: " + e.Message; }
        }
    }
}
