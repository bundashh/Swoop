// How much of the Claude plan's limits is used. Claude Code answers a "get_usage" control request without
// any prompt being sent, so reading this costs none of the limit.
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Swoop.Claude;

public sealed record UsageWindow(string Name, double Percent, DateTimeOffset? Resets);

public sealed record UsageSnapshot(IReadOnlyList<UsageWindow> Windows)
{
    public UsageWindow? FiveHour => Windows.FirstOrDefault(w => w.Name == "5-hour");
    public UsageWindow? Weekly => Windows.FirstOrDefault(w => w.Name == "Weekly");

    /// <summary>The limit closest to running out.</summary>
    public UsageWindow? Tightest => Windows.MaxBy(w => w.Percent);

    /// <summary>One short line for the bar.</summary>
    public string Summary(DateTimeOffset now)
    {
        var parts = new List<string>();
        if (Weekly is { } week) parts.Add($"Week {week.Percent:0}% used{Reset(week, now, ", resets ")}");
        if (FiveHour is { } five) parts.Add($"5h {five.Percent:0}%{(five.Percent >= 75 ? Reset(five, now, ", resets ") : "")}");
        return string.Join("  ·  ", parts);
    }

    public static string Describe(UsageWindow w, DateTimeOffset now) => $"{w.Name} limit: {w.Percent:0}% used{Reset(w, now, ", resets ")}";

    static string Reset(UsageWindow w, DateTimeOffset now, string lead)
    {
        if (w.Resets is not { } at || at <= now) return "";
        var local = at.ToLocalTime();
        var time = local.ToString(local.Minute == 0 ? "h tt" : "h:mm tt", CultureInfo.InvariantCulture);
        return lead + (local.Date == now.ToLocalTime().Date ? time : local.ToString("ddd ", CultureInfo.InvariantCulture) + time);
    }
}

public static class UsageMeter
{
    static readonly (string Key, string Name)[] Known =
    [
        ("five_hour", "5-hour"), ("seven_day", "Weekly"), ("seven_day_opus", "Weekly Opus"), ("seven_day_sonnet", "Weekly Sonnet"),
    ];

    /// <summary>Null for any line that is not a usage answer with limits in it.</summary>
    public static UsageSnapshot? Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("type", out var type) || type.GetString() != "control_response") return null;
            if (!doc.RootElement.GetProperty("response").TryGetProperty("response", out var body)
                || !body.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object) return null;
            var windows = new List<UsageWindow>();
            foreach (var (key, name) in Known)
            {
                if (!limits.TryGetProperty(key, out var w) || w.ValueKind != JsonValueKind.Object
                    || !w.TryGetProperty("utilization", out var used) || used.ValueKind != JsonValueKind.Number) continue;
                DateTimeOffset? resets = w.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
                windows.Add(new UsageWindow(name, used.GetDouble(), resets));
            }
            return windows.Count > 0 ? new UsageSnapshot(windows) : null;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    public static async Task<UsageSnapshot?> ReadAsync(Settings settings, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), "swoop-usage");
        Directory.CreateDirectory(folder);
        var info = CliProcess.StartInfo(settings, folder);
        // The limits come from Anthropic's usage endpoint, which this setting would block.
        info.Environment.Remove("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC");
        info.Environment["DISABLE_AUTOUPDATER"] = "1";
        var process = new CliProcess(info);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await process.WriteAsync(Encoding.UTF8.GetBytes("""{"type":"control_request","request_id":"usage","request":{"subtype":"get_usage"}}""" + "\n"));
            await foreach (var line in process.Output.ReadAllAsync(limit.Token).ConfigureAwait(false))
                if (line.Contains("\"control_response\"", StringComparison.Ordinal)) return Parse(line);
            return null;
        }
        finally { process.Kill(); }
    }
}

/// <summary>Keeps the numbers fresh: on request (not more than every 20 s) and every 30 minutes, first 10 s after launch.</summary>
public sealed class UsageTracker : IDisposable
{
    readonly Settings _settings;
    readonly Action<UsageSnapshot> _update;
    readonly Action<string> _log;
    readonly CancellationTokenSource _stop = new();
    readonly System.Threading.Timer _timer;
    long _last = long.MinValue / 2;
    int _reading;

    public UsageTracker(Settings settings, Action<UsageSnapshot> update, Action<string> log)
    {
        (_settings, _update, _log) = (settings, update, log);
        _timer = new System.Threading.Timer(_ => Refresh(), null, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(30));
    }

    public void Refresh()
    {
        if (_stop.IsCancellationRequested || Environment.TickCount64 - Interlocked.Read(ref _last) < 20_000) return;
        if (Interlocked.Exchange(ref _reading, 1) == 1) return;
        Interlocked.Exchange(ref _last, Environment.TickCount64);
        _ = Task.Run(async () =>
        {
            try
            {
                if (await UsageMeter.ReadAsync(_settings, _stop.Token).ConfigureAwait(false) is { } usage) _update(usage);
                else _log("usage: Claude Code reported no limits");
            }
            catch (Exception e) when (e is not OperationCanceledException) { _log("usage: " + e.Message); }
            catch (OperationCanceledException) { }
            finally { Interlocked.Exchange(ref _reading, 0); }
        });
    }

    public void Dispose()
    {
        _stop.Cancel();
        _timer.Dispose();
    }
}
