using System.Globalization;
using System.Text.Json;

namespace Swoop.Agent;

/// <summary>Tokens of Swoop's own model turns. Input is uncached; cache writes are new input too.</summary>
public sealed record TokenCount(long Input = 0, long CacheWrite = 0, long CacheRead = 0, long Output = 0)
{
    public long NewInput => Input + CacheWrite;
    public long Total => NewInput + CacheRead + Output;

    public TokenCount Plus(TokenCount o) =>
        new(Input + o.Input, CacheWrite + o.CacheWrite, CacheRead + o.CacheRead, Output + o.Output);

    public static string Short(long n) => string.Create(CultureInfo.InvariantCulture,
        $"{(n >= 1_000_000 ? $"{n / 1_000_000.0:0.0}M" : n >= 10_000 ? $"{n / 1000.0:0}k" : n >= 1000 ? $"{n / 1000.0:0.0}k" : $"{n}")}");

    public override string ToString() => $"{Short(NewInput)} new input · {Short(CacheRead)} cache read · {Short(Output)} output";
}

public sealed record TokenReport(TokenCount Session, TokenCount Today, TokenCount All);

/// <summary>Counts what Swoop's turns use: since launch or the last clear, today and since the file began. A bad file never breaks a turn.</summary>
public sealed class TokenMeter
{
    sealed record Stored(string? Day = null, TokenCount? Today = null, TokenCount? All = null);

    readonly object _gate = new();
    readonly string? _path;
    Stored _stored;
    TokenCount _session = new();

    public static string DefaultPath => Path.Combine(Memory.Folder, "tokens.json");

    public TokenMeter(string? path)
    {
        _path = path;
        _stored = Read() ?? new();
    }

    Stored? Read()
    {
        try { return _path is not null && File.Exists(_path) ? JsonSerializer.Deserialize<Stored>(File.ReadAllText(_path)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static string Day(DateTime now) => now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <param name="now">Local time; "today" is the owner's day.</param>
    public void Add(TurnStats s, DateTime now)
    {
        var turn = new TokenCount(s.InputTokens, s.CacheWriteTokens, s.CacheReadTokens, s.OutputTokens);
        if (turn.Total <= 0) return;
        lock (_gate)
        {
            _session = _session.Plus(turn);
            // Read again, so a second copy of Swoop does not overwrite this one's count.
            var was = Read() ?? _stored;
            var today = was.Day == Day(now) ? was.Today ?? new() : new();
            _stored = new(Day(now), today.Plus(turn), (was.All ?? new()).Plus(turn));
            try
            {
                if (_path is not null) File.WriteAllText(_path, JsonSerializer.Serialize(_stored));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The owner cleared the context: the session starts again at zero. Today and total are kept.</summary>
    public void ResetSession()
    {
        lock (_gate) _session = new();
    }

    public TokenReport Report(DateTime now)
    {
        lock (_gate) return new(_session, _stored.Day == Day(now) ? _stored.Today ?? new() : new(), _stored.All ?? new());
    }
}
