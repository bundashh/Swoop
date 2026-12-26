using System.Text.RegularExpressions;

namespace Swoop.Agent;

/// <summary>Whether the owner's yes is needed, given how often they want to be asked.</summary>
public static partial class Permissions
{
    // What "ask less" still asks about: losing things, money, passwords, commands.
    // It is matched against RiskGate's reasons and Claude's confirm lines.
    [GeneratedRegex(@"\b(?:delet\w*|remov\w*|empt(?:y|ies|ying)|eras\w*|format\w*|wip\w*|discard\w*|throws away|lose|lost|overwrit\w*|uninstall\w*|shut(?:s|ting)? ?down|pay\w*|buy\w*|purchas\w*|spend\w*|(?:place|submit|complete|confirm)\w* (?:an |the |your |my )?order|money|transfer\w*|password\w*|passcode|card number|commands?|terminal|Run box)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Serious();

    /// <param name="risk">What Swoop's own check found, if anything.</param>
    /// <param name="asked">Claude's "confirm" line, if one applies to this action.</param>
    /// <param name="reason">What to show the owner, when the answer is true.</param>
    public static bool NeedsYes(PermissionLevel level, string? risk, string? asked, out string? reason)
    {
        var both = asked is not null && risk is not null ? asked + "\n" + risk : asked ?? risk;
        reason = level switch
        {
            PermissionLevel.EveryAction or PermissionLevel.Normal => both,
            PermissionLevel.AskLess => both is not null && Serious().IsMatch(both) ? both : null,
            PermissionLevel.ClaudeDecides => asked,
            _ => null,
        };
        return level == PermissionLevel.EveryAction || reason is not null;
    }
}
