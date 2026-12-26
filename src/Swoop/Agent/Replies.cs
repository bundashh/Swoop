using System.Text.RegularExpressions;

namespace Swoop.Agent;

// What may be read out loud: short final answers and questions, never anything typed or secret.
public sealed partial class AgentRunner
{
    const int AloudMax = 300, TypedKept = 40;

    /// <summary>A final answer or a question that is safe to read out. On a thread-pool thread.</summary>
    public event Action<string>? Aloud;
    /// <summary>What is being read out is no longer wanted.</summary>
    public event Action? Hush;

    /// <summary>What Swoop has typed lately, which no reply read out may repeat.</summary>
    readonly List<string> _typed = [];

    void KeepTyped(string text)
    {
        lock (_typed)
        {
            _typed.AddRange(text.Split(['\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(Squash).Where(t => t.Length >= 3));
            if (_typed.Count > TypedKept) _typed.RemoveRange(0, _typed.Count - TypedKept);
        }
    }

    void ReadOut(Job job, string text)
    {
        if (Aloud is not { } aloud || text.Length is 0 or > AloudMax) return;
        if (Agent.Memory.IsSecret(text) || Agent.Memory.IsSecret(job.OwnerWords)) return;
        var said = " " + Squash(text) + " ";
        var words = said.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        lock (_typed)
            foreach (var typed in _typed)
            {
                var padded = " " + typed + " ";
                if (said.Contains(padded, StringComparison.Ordinal)) return;
                // A part of something long that was typed, quoted back.
                for (var i = 0; i + 4 <= words.Length; i++)
                    if (padded.Contains(" " + string.Join(' ', words, i, 4) + " ", StringComparison.Ordinal)) return;
            }
        aloud(text);
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Between();

    static string Squash(string text) => Between().Replace(text, " ").Trim().ToLowerInvariant();
}
