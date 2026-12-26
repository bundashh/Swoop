using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Swoop.Claude;

/// <summary>The stream-json lines written to the CLI.</summary>
internal static class CliInput
{
    public static ReadOnlyMemory<byte> User(UserTurn turn) => Line(w =>
    {
        w.WriteString("type", "user");
        w.WriteStartObject("message");
        w.WriteString("role", "user");
        w.WriteStartArray("content");
        if (turn.Text.Length > 0 || turn.Jpeg == null)
        {
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", turn.Text);
            w.WriteEndObject();
        }
        if (turn.Jpeg != null)
        {
            w.WriteStartObject();
            w.WriteString("type", "image");
            w.WriteStartObject("source");
            w.WriteString("type", "base64");
            w.WriteString("media_type", "image/jpeg");
            w.WriteBase64String("data", turn.Jpeg);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    });

    public static ReadOnlyMemory<byte> Interrupt(int id) => Line(w =>
    {
        w.WriteString("type", "control_request");
        w.WriteString("request_id", $"int_{id}");
        w.WriteStartObject("request");
        w.WriteString("subtype", "interrupt");
        w.WriteEndObject();
    });

    public static ReadOnlyMemory<byte> SetModel(int id, string model) => Line(w =>
    {
        w.WriteString("type", "control_request");
        w.WriteString("request_id", $"model_{id}");
        w.WriteStartObject("request");
        w.WriteString("subtype", "set_model");
        w.WriteString("model", model);
        w.WriteEndObject();
    });

    private static ReadOnlyMemory<byte> Line(Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }
        buffer.Write("\n"u8);
        return buffer.WrittenMemory;
    }
}

/// <summary>Consumes the CLI's output for one turn: streams complete lines out, then collects usage and errors.</summary>
internal sealed class TurnReader(Action<string> onLine, CancellationToken ct)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly StringBuilder _all = new(), _line = new();
    private TimeSpan? _first, _total;
    private string? _apiError, _callbackError, _model;
    private long? _limitResetsAt;
    private int _input, _cacheRead, _cacheWrite, _output;

    public bool Done => _total != null;
    /// <summary>The model has produced something, so the turn must not be replayed.</summary>
    public bool Started { get; private set; }
    public bool Thought { get; private set; }
    public bool AuthFailed { get; private set; }
    public string? Error { get; private set; }

    public void Feed(string json)
    {
        if (json.Length == 0 || json[0] != '{') return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            switch (Str(root, "type"))
            {
                case "stream_event": Event(root.GetProperty("event")); break;
                case "assistant": _apiError = Str(root, "error") ?? _apiError; break;
                case "rate_limit_event":
                    if (root.TryGetProperty("rate_limit_info", out var info) && Str(info, "status") == "rejected")
                        _limitResetsAt = info.TryGetProperty("resetsAt", out var at) && at.TryGetInt64(out var s) ? s : 0;
                    break;
                case "result": Result(root); break;
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
    }

    private void Event(JsonElement e)
    {
        switch (Str(e, "type"))
        {
            case "message_start":
                _line.Clear();   // the CLI is answering again; a half line of the lost answer must not run
                if (e.TryGetProperty("message", out var message)) _model = Str(message, "model") ?? _model;
                break;
            case "content_block_start":
                if (Str(e.GetProperty("content_block"), "type")?.Contains("thinking") == true) Thought = Started = true;
                break;
            case "content_block_delta":
                var delta = e.GetProperty("delta");
                if (Str(delta, "type") == "text_delta") Text(Str(delta, "text") ?? "");
                break;
            case "content_block_stop":
                Flush();
                break;
        }
    }

    private void Text(string text)
    {
        if (text.Length == 0) return;
        _first ??= _clock.Elapsed;
        Started = true;
        _all.Append(text);
        int from = 0, newline;
        while ((newline = text.IndexOf('\n', from)) >= 0)
        {
            _line.Append(text, from, newline - from);
            Emit();
            from = newline + 1;
        }
        _line.Append(text, from, text.Length - from);
    }

    /// <summary>Delivers a trailing line that had no newline.</summary>
    private void Flush()
    {
        if (_line.Length > 0) Emit();
    }

    private void Emit()
    {
        var line = _line.ToString().TrimEnd('\r');
        _line.Clear();
        // After a cancel or a failed action nothing further may run.
        if (ct.IsCancellationRequested || _callbackError != null) return;
        try { onLine(line); }
        catch (Exception e) { _callbackError = e.Message; }
    }

    private void Result(JsonElement r)
    {
        if (r.TryGetProperty("usage", out var usage))
        {
            _input = Int(usage, "input_tokens");
            _cacheRead = Int(usage, "cache_read_input_tokens");
            _cacheWrite = Int(usage, "cache_creation_input_tokens");
            _output = Int(usage, "output_tokens");
        }
        var text = Str(r, "result");
        bool failed = r.TryGetProperty("is_error", out var flag) && flag.ValueKind == JsonValueKind.True
            || Str(r, "subtype") is { } subtype && subtype != "success";
        if (failed)
        {
            if (string.IsNullOrWhiteSpace(text) && r.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                text = string.Join("; ", errors.EnumerateArray().Select(x => x.ToString()));
            Error = Describe(string.IsNullOrWhiteSpace(text) ? Str(r, "subtype") ?? "unknown error" : text);
            // A truncated action often parses as a different one ("click 64" of "click 640,88").
            _line.Clear();
        }
        // The CLI can fall back to a non-streaming request; then the answer only arrives here.
        else if (_all.Length == 0 && !string.IsNullOrEmpty(text)) Text(text);
        // A line its block never closed is only run if the full answer shows how it ends.
        else if (_line.Length > 0)
        {
            if (text != null && text.StartsWith(_all.ToString(), StringComparison.Ordinal)) Text(text[_all.Length..]);
            else _line.Clear();
        }
        Flush();
        _total = _clock.Elapsed;
    }

    private string Describe(string detail)
    {
        if (_apiError == "authentication_failed" || detail.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) || detail.Contains("/login"))
        {
            AuthFailed = true;
            return $"Claude Code is not logged in. Run 'claude' in a terminal and use /login. ({detail})";
        }
        if (_apiError == "rate_limit" || _limitResetsAt != null)
        {
            var resets = _limitResetsAt is > 0 ? $", resets {DateTimeOffset.FromUnixTimeSeconds(_limitResetsAt.Value).LocalDateTime:ddd HH:mm}" : "";
            return $"Claude usage limit reached{resets}. ({detail})";
        }
        return $"Claude error: {detail}";
    }

    public TurnResult ToResult(bool cancelled, string? error = null)
    {
        var total = _total ?? _clock.Elapsed;
        var stats = new TurnStats(_first ?? total, total, _input, _cacheRead, _cacheWrite, _output);
        // An interrupted turn ends with an error result; that is not a failure.
        error = cancelled ? null : error ?? Error ?? (_callbackError == null ? null : $"Action handler failed: {_callbackError}");
        return new TurnResult(_all.ToString(), stats, cancelled, error, _model);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}
