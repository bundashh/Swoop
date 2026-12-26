using System.Text.RegularExpressions;

namespace Swoop.Agent;

/// <summary>Which model a turn goes to when the owner picks "auto".</summary>
public static partial class ModelRouter
{
    public const string Auto = "auto", Haiku = "claude-haiku-5-5", Sonnet = "claude-sonnet-5-6", Opus = "claude-opus-5-6";

    /// <summary>A real model id for starting a process.</summary>
    public static string Concrete(string setting) => IsAuto(setting) || setting.Length == 0 ? Sonnet : setting;

    static bool IsAuto(string setting) => setting.Equals(Auto, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\W*(?:(?:please|can you|could you|swoop|hey)\W+)*(open|launch|start|click|close|scroll|press|type|switch to|focus|go to|play|pause|select|copy|paste|minimi[sz]e|maximi[sz]e)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OneStep();

    [GeneratedRegex(@"\b(and|then|after|if|unless|until|every|each|all|why|how)\b|[,;?]", RegexOptions.IgnoreCase)]
    private static partial Regex MoreToIt();

    [GeneratedRegex(@"\b(figure out|work out|analy[sz]e|compare|debug|troubleshoot|step[- ]by[- ]step|plan|research|summari[sz]e|explain why|think (hard|carefully)|write (me )?(an?|the) (\w+ )?(essay|report|email|letter|program|script|story))\b|\bthen\b.*\bthen\b", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Demanding();

    /// <param name="turn">1 for the first turn of a task.</param>
    /// <param name="failures">Actions that have failed in this task.</param>
    public static string Pick(string setting, string request, int turn, int failures)
    {
        if (!IsAuto(setting)) return Concrete(setting);
        if (failures >= 2 || request.Length > 240 || Demanding().IsMatch(request)) return Opus;
        // A task that needs a third turn was not a one-step one after all.
        bool simple = turn <= 2 && request.Length <= 60 && OneStep().IsMatch(request) && !MoreToIt().IsMatch(request);
        return simple ? Haiku : Sonnet;
    }
}
