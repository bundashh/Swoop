// What a sentence heard by the open microphone is allowed to do. Pure rules, so they can be tested without sound.
using System.Text.RegularExpressions;
using Swoop.Agent;

namespace Swoop.Voice;

public enum Heard { Ignore, Stop, Mute, Refuse, Answer, Command }

/// <param name="Busy">A task is running.</param>
/// <param name="NameOnly">The owner chose "only act when I say Swoop first".</param>
public readonly record struct VoiceScene(bool Busy = false, bool Autonomy = false, bool Confirm = false, bool Ask = false,
    bool Typing = false, bool NameOnly = false)
{
    public bool Running => Busy || Autonomy || Confirm || Ask;
}

public static partial class SpokenRules
{
    // "Swoop" and what the recogniser may make of it.
    const string Name = @"(?:s?woops?|swooped|swoope|swoup|swoob|swupe|swup|swop|swoo|swoon|soup|sweep)";
    const string StopWord = @"(?:stop|halt|abort|cancel|never ?mind)";
    const string LeadIn = @"(?:(?:no|wait|hey|hi|yo|okay|ok|oh|um+|uh+|and|now|please|just|yeah|" + Name + @")\b[\s,.!?:;\-]*)*";

    // A stop word where a command starts: at the front, or opening a new sentence.
    [GeneratedRegex(@"(?:^|[.!?…])\s*" + LeadIn + StopWord + @"\b", RegexOptions.IgnoreCase)]
    private static partial Regex StopOpens();

    // Said on purpose, so it counts in the middle of other talk too.
    [GeneratedRegex(@"\b(?:swoop[\s,.!]+(?:please[\s,]+)?" + StopWord + @"|(stop|halt|abort|cancel)[\s,.!]+\1|no[\s,.!]+no[\s,.!]+stop)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StopOnPurpose();

    [GeneratedRegex(@"^\s*" + LeadIn + StopWord + @"(?:[\s,.!?]+(?:stop|halt|abort|cancel|it|that|this|now|please|everything|" + Name + @"))*[\s,.!?…]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Bare();

    // A bare "mute" is left alone: it is the volume command.
    [GeneratedRegex(@"^\s*" + LeadIn + @"(?:stop listening|mute (?:yourself|your (?:mic|microphone)))(?:[\s,.!]+(?:now|please|thanks|" + Name + @"))*[\s,.!…]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Mute();

    [GeneratedRegex(@"^\s*" + LeadIn + @"(?:(?:can|could|will) you\s+)?(?:(?<on>talk to me)|stop talking)(?:[\s,.!]+(?:now|please|thanks|" + Name + @"))*[\s,.!?…]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Voice();

    /// <summary>"talk to me" is true, "stop talking" false, anything else null.</summary>
    public static bool? VoiceSwitch(string text) => Voice().Match(text) is { Success: true } m ? m.Groups["on"].Success : null;

    [GeneratedRegex(@"^\s*(?:(?:hey|hi|yo|okay|ok|oh|um+|uh+|no|wait)\b[\s,.!]*)*" + Name + @"\b[\s,.!?:;\-]*", RegexOptions.IgnoreCase)]
    private static partial Regex Called();

    [GeneratedRegex(@"^\W*(?:(?:hey|okay|ok)\W+)?swoop\b", RegexOptions.IgnoreCase)]
    private static partial Regex ByName();

    // Hesitations and the odd words a recogniser makes of coughs, chairs and a television in the next room.
    [GeneratedRegex(@"^(?:(?:uh+|um+|mm+|hm+|mhm|huh|ah+|oh|eh|er+|yeah|yep|yup|yes|no|wait|actually|instead|hold on|okay|ok|right|so|well|alright|all right|wow|cool|nice|" +
        @"thanks|thank you|bye|hey|hi|you|the|a|an|and|i|it|" + Name + @")\b[\s.,!?…\-]*)+$", RegexOptions.IgnoreCase)]
    private static partial Regex Filler();

    /// <summary>Anything that asks for a stop. Used on unfinished sentences too, but only while something is running.</summary>
    public static bool HasStop(string text) => StopOpens().IsMatch(text) || StopOnPurpose().IsMatch(text);

    /// <summary>A stop word and nothing to do besides, such as "stop it" or "no no stop".</summary>
    public static bool IsBareStop(string text) => Bare().IsMatch(text);

    /// <summary>Asking Swoop to close its microphone.</summary>
    public static bool IsMute(string text) => Mute().IsMatch(text);

    public static bool IsNoise(string text) => !text.Any(char.IsLetterOrDigit) || text.Count(char.IsLetterOrDigit) < 2 || Filler().IsMatch(text.Trim());

    /// <summary>What follows "Swoop" when the sentence starts with it, else null.</summary>
    public static string? AfterName(string text) => Called().Match(text) is { Success: true } m ? text[m.Length..].Trim() : null;

    public static (Heard Kind, string Text) Route(string text, VoiceScene scene)
    {
        text = text.Trim();
        if (IsMute(text)) return (Heard.Mute, "");
        if (scene.Running && HasStop(text)) return (Heard.Stop, "");
        // A stop word is never a command for Claude, running or not.
        if (IsBareStop(text) || scene.Typing) return (Heard.Ignore, "");

        var called = AfterName(text);
        if (scene.NameOnly)
        {
            if (called is null) return (Heard.Ignore, "");
            text = called;
        }
        // "Swoop, no, the other one" has to read as a correction. Only the name itself: "sweep the floor" stays whole.
        else if (called is { Length: > 0 } && ByName().IsMatch(text)) text = called;
        if (scene.Confirm)   // audio can come from the speakers, so a voice may refuse but never approve
            return ((called ?? text).TrimEnd('.', '!', ' ').ToLowerInvariant() is "no" or "no no" ? Heard.Refuse : Heard.Ignore, "");
        if (scene.Ask)
            return text.TrimEnd('.', '!', ' ').ToLowerInvariant() is "yes" or "no" || !IsNoise(text) ? (Heard.Answer, text) : (Heard.Ignore, "");
        if (IsNoise(text)) return (Heard.Ignore, "");
        return (Heard.Command, text);
    }
}
