using System.Drawing;
using System.Text.Json;

namespace Swoop.Agent;

/// <summary>
/// Running totals since the file began. Sent is what was really sent; Kept estimates a conversation that keeps
/// everything. The Cost pair weights the same tokens by price (cache read 0.1, cache write 1.25).
/// </summary>
public sealed record SavingsReport(int Turns, long Sent, long Kept, long SentCost, long KeptCost)
{
    /// <summary>Negative when the summary cost more than the history it replaced.</summary>
    public int TokenPercent => Percent(Sent, Kept);
    public int CostPercent => Percent(SentCost, KeptCost);

    static int Percent(long now, long before) => before <= 0 ? 0 : (int)Math.Round(100.0 * (before - now) / before);
    static string Count(long n) => n >= 1_000_000 ? $"{n / 1_000_000.0:0.0}M" : n >= 1000 ? $"{n / 1000.0:0}k" : n.ToString();

    public string Summary()
    {
        if (Turns == 0) return "Light context: nothing measured yet.";
        if (Kept <= Sent) return $"Light context: no saving yet ({Turns} turns, estimate).";
        var price = CostPercent > 0 ? $"about {CostPercent}% by price" : "nothing by price";
        return $"Estimated saving: {TokenPercent}% fewer input tokens ({Count(Sent)} sent, about {Count(Kept)} if everything were kept), " +
            $"{price}, since kept history would mostly be cached. {Turns} turns.";
    }
}

/// <summary>Counts each turn's input and estimates what keeping the whole conversation would have sent instead.</summary>
public sealed class SavingsMeter
{
    const int OldTurnLimit = 30;
    static readonly TimeSpan OldIdleLimit = TimeSpan.FromMinutes(10);

    readonly object _gate = new();
    readonly string? _path;
    /// <summary>Tokens a kept conversation would be carrying by now, and its age in turns.</summary>
    long _carried;
    int _carriedTurns;
    DateTime _last;

    public SavingsReport Total { get; private set; } = new(0, 0, 0, 0, 0);

    public static string DefaultPath => Path.Combine(Memory.Folder, "savings.json");

    public SavingsMeter(string? path)
    {
        _path = path;
        try
        {
            if (path is not null && File.Exists(path)) Total = JsonSerializer.Deserialize<SavingsReport>(File.ReadAllText(path)) ?? Total;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public void NewConversation()
    {
        lock (_gate) (_carried, _carriedTurns) = (0, 0);
    }

    /// <param name="extraChars">Summary and preferences, which a kept conversation would not need.</param>
    /// <param name="turnChars">The rest of the turn's text, which it would keep along with the picture and the reply.</param>
    /// <returns>Null when the turn reported no usage.</returns>
    public SavingsReport? Add(TurnStats s, int extraChars, int turnChars, Size? picture, DateTime now)
    {
        long sent = (long)s.InputTokens + s.CacheReadTokens + s.CacheWriteTokens;
        if (sent <= 0) return null;
        // About four characters to a token, and 750 pixels to a token.
        long extra = extraChars / 4;
        long adds = turnChars / 4 + (picture is { } p ? (long)p.Width * p.Height / 750 : 0) + s.OutputTokens;
        lock (_gate)
        {
            if (_carriedTurns >= OldTurnLimit || now - _last >= OldIdleLimit) (_carried, _carriedTurns) = (0, 0);
            double cost = s.InputTokens + 0.1 * s.CacheReadTokens + 1.25 * s.CacheWriteTokens;
            Total = new(Total.Turns + 1, Total.Sent + sent, Total.Kept + Math.Max(0, sent - extra) + _carried,
                Total.SentCost + (long)cost, Total.KeptCost + (long)(Math.Max(0, cost - 1.25 * extra) + 0.1 * _carried));
            _carried += adds;
            _carriedTurns++;
            _last = now;
            try
            {
                if (_path is not null) File.WriteAllText(_path, JsonSerializer.Serialize(Total));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return Total;
        }
    }
}
