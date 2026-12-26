using System.Text.RegularExpressions;

namespace Swoop.Voice;

/// <summary>
/// Sits between the recogniser and everything that acts on what it hears, and keeps Swoop's own voice out. While Swoop
/// speaks, and for sentences begun then, nothing gets through but a stop the owner says that differs from the speech,
/// and that only as the bare stop words, never with the rest of what was picked up.
/// </summary>
public sealed partial class EchoGuard : IListener
{
    const int TailMs = 900, ShortEchoMs = 1500, LongEchoMs = 3000;

    readonly IListener _inner;
    readonly Speaker _speaker;
    // Of the sentence being heard. Events arrive one at a time.
    bool _open, _own, _stopped;

    public event Action<string>? Partial;
    public event Action<string>? Final;

    public EchoGuard(IListener inner, Speaker speaker)
    {
        (_inner, _speaker) = (inner, speaker);
        inner.Partial += OnPartial;
        inner.Final += OnFinal;
    }

    public bool Available => _inner.Available;
    public string? Problem => _inner.Problem;
    public bool Listening => _inner.Listening;
    public void Start() => _inner.Start();
    public void Stop() => _inner.Stop();
    public void Dispose() => _inner.Dispose();

    void OnPartial(string text)
    {
        var (spoken, speaking, ended) = _speaker.Heard;
        var now = Environment.TickCount64;
        if (!_open)
        {
            (_open, _stopped) = (true, false);
            _own = speaking || now - ended < TailMs;
        }
        else _own |= speaking;

        if (!_own)
        {
            if (!Echoes(text, spoken, now - ended)) Partial?.Invoke(text);
            return;
        }
        if (_stopped || !OwnersStop(text, spoken)) return;
        _stopped = true;
        _speaker.Silence();
        Partial?.Invoke("Stop.");
    }

    void OnFinal(string text)
    {
        var (spoken, speaking, ended) = _speaker.Heard;
        var since = Environment.TickCount64 - ended;
        var own = _open ? _own || speaking : speaking || since < TailMs;
        var stopped = _open && _stopped;
        _open = false;

        if (!own) { Final?.Invoke(Echoes(text, spoken, since) ? "" : text); return; }
        // An empty Final still says that the sentence is over.
        if (!stopped && !OwnersStop(text, spoken)) { Final?.Invoke(""); return; }
        _speaker.Silence();
        Final?.Invoke(SpokenRules.VoiceSwitch(Tail(text, "stop talking")) == false ? "stop talking"
            : SpokenRules.IsMute(Tail(text, "stop listening")) ? "stop listening" : "Stop.");
    }

    static string Tail(string text, string phrase) =>
        text.TrimEnd(' ', '.', '!', '?', ',', '…').EndsWith(phrase, StringComparison.OrdinalIgnoreCase) ? phrase : "";

    [GeneratedRegex(@"\b(?:(stop)|(halt)|(abort)|(cancel)|(never ?mind))\b", RegexOptions.IgnoreCase)]
    private static partial Regex Stops();

    [GeneratedRegex(@"\b(?:(stop)\w*|(halt)\w*|(abort)\w*|(cancel)\w*|(never ?mind))\b", RegexOptions.IgnoreCase)]
    private static partial Regex StopsSpoken();

    /// <summary>More of some stop word than Swoop itself is saying.</summary>
    static bool OwnersStop(string heard, string spoken)
    {
        var said = StopsSpoken().Matches(spoken);
        var got = Stops().Matches(heard);
        for (var word = 1; word <= 5; word++)
            if (got.Count(m => m.Groups[word].Success) > said.Count(m => m.Groups[word].Success)) return true;
        return false;
    }

    [GeneratedRegex(@"[\p{L}\p{N}']+")]
    private static partial Regex Word();

    /// <summary>Just after speaking: words that are mostly the ones just said.</summary>
    static bool Echoes(string heard, string spoken, long since)
    {
        if (spoken.Length == 0 || since >= LongEchoMs) return false;
        var words = Word().Matches(heard).Select(m => m.Value.ToLowerInvariant()).ToList();
        if (words.Count == 0 || words.Count <= 2 && since >= ShortEchoMs) return false;
        var said = Word().Matches(spoken).Select(m => m.Value.ToLowerInvariant()).ToHashSet();
        var hits = words.Count(said.Contains);
        return words.Count <= 2 ? hits == words.Count : hits * 10 >= words.Count * 6;
    }
}
