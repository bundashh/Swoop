using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Swoop.Claude;

namespace Swoop.Tests;

public static class ClaudeTests
{
    // ---- fake CLI ----

    private sealed class Fake : ICliProcess
    {
        private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
        public readonly List<string> Written = [];
        public Action<Fake, string>? OnWrite;
        public bool Killed;
        public bool HasExited { get; private set; }
        public string ErrorTail { get; set; } = "";
        public ChannelReader<string> Output => _output.Reader;

        public Task WriteAsync(ReadOnlyMemory<byte> line)
        {
            if (HasExited) throw new IOException("pipe closed");
            var text = Encoding.UTF8.GetString(line.Span);
            lock (Written) Written.Add(text);
            OnWrite?.Invoke(this, text);
            return Task.CompletedTask;
        }

        public void Say(params string[] lines) { foreach (var l in lines) _output.Writer.TryWrite(l); }
        public void Exit() { HasExited = true; _output.Writer.TryComplete(); }
        public void Kill() { Killed = true; Exit(); }
        public int Count(string needle) { lock (Written) return Written.Count(w => w.Contains(needle)); }
    }

    private static string Delta(string text) => JsonSerializer.Serialize(new
    {
        type = "stream_event",
        @event = new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } },
    });
    private const string Stop = """{"type":"stream_event","event":{"type":"content_block_stop","index":0}}""";
    private const string Ok = """{"type":"result","subtype":"success","is_error":false,"result":"x","usage":{"input_tokens":3,"cache_read_input_tokens":5,"cache_creation_input_tokens":7,"output_tokens":11}}""";
    private const string Aborted = """{"type":"result","subtype":"error_during_execution","is_error":true,"errors":["aborted"]}""";

    private static void Answer(Fake f, string written)
    {
        if (written.Contains("\"type\":\"user\"")) f.Say(Delta("done ok"), Stop, Ok);
    }

    private static (ClaudeModel Model, List<Fake> Fakes) Make(Action<Fake, string>? onWrite = null)
    {
        var fakes = new List<Fake>();
        var model = new ClaudeModel(() =>
        {
            var fake = new Fake { OnWrite = onWrite ?? Answer };
            lock (fakes) fakes.Add(fake);
            return fake;
        });
        return (model, fakes);
    }

    private static Task<TurnResult> Send(ClaudeModel m, List<string>? lines = null, CancellationToken ct = default) =>
        m.SendAsync(new UserTurn("hi", null), l => lines?.Add(l), ct);

    // ---- settings the CLI takes only at start ----

    static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
        Check.True(done(), "timed out");
    }

    [Test]
    public static async Task RelaunchReplacesEveryWarmProcess()
    {
        var (model, fakes) = Make();
        await model.WarmAsync();
        model.Relaunch();
        await Until(() => { lock (fakes) return fakes.Count == 4 && fakes[0].Killed && fakes[1].Killed; });
        await Send(model);
        Check.Equal(0, fakes[0].Count("\"type\":\"user\"") + fakes[1].Count("\"type\":\"user\""));
        await model.DisposeAsync();
    }

    [Test]
    public static async Task RelaunchLetsTheTurnInHandFinishThenUsesNewProcesses()
    {
        var (model, fakes) = Make();
        await model.WarmAsync();
        await Send(model);
        model.Relaunch();
        await Until(() => { lock (fakes) return fakes.Count == 3 && fakes[1].Killed; });
        Check.True(!fakes[0].Killed, "the process of the turn");
        model.Reset();
        await Send(model);
        Check.Equal(1, fakes[2].Count("\"type\":\"user\""));
        await model.DisposeAsync();
    }

    // ---- switching models ----

    [Test]
    public static async Task ATurnCanNameItsModelAndTheSpareIsSwitchedAhead()
    {
        var (model, fakes) = Make();
        await model.WarmAsync();
        await model.SendAsync(new UserTurn("hi", null, "claude-haiku-5-5"), _ => { }, default);
        Check.True(fakes[0].Written[0].Contains("set_model") && fakes[0].Written[0].Contains("claude-haiku-5-5"), "switch before the turn");
        Check.True(fakes[0].Written[1].Contains("\"type\":\"user\""));
        model.Reset();
        for (int i = 0; i < 100 && (fakes.Count < 3 || fakes[2].Count("set_model") == 0); i++) await Task.Delay(10);
        Check.Equal(1, fakes[1].Count("set_model"));
        Check.Equal(1, fakes[2].Count("set_model"));
        await model.SendAsync(new UserTurn("hi", null, "claude-haiku-5-5"), _ => { }, default);
        Check.Equal(1, fakes[1].Count("set_model"));
        await model.SendAsync(new UserTurn("hi", null, "claude-opus-5-6"), _ => { }, default);
        Check.Equal(2, fakes[1].Count("set_model"));
        await model.DisposeAsync();
    }

    // ---- parsing ----

    [Test]
    public static void LinesArriveAsSoonAsTheyComplete()
    {
        var lines = new List<string>();
        var r = new TurnReader(lines.Add, default);
        r.Feed(Delta("open note"));
        Check.Equal(0, lines.Count);
        r.Feed(Delta("pad\r\ntype \"a\"\ndone"));
        Check.Equal("open notepad|type \"a\"", string.Join('|', lines));
        r.Feed(Delta(" ok"));
        r.Feed(Stop);
        Check.Equal("done ok", lines[^1]);
        r.Feed(Ok);
        Check.Equal(3, lines.Count);
        var result = r.ToResult(false);
        Check.Equal("open notepad\r\ntype \"a\"\ndone ok", result.Text);
        Check.Equal(3, result.Stats.InputTokens);
        Check.Equal(5, result.Stats.CacheReadTokens);
        Check.Equal(7, result.Stats.CacheWriteTokens);
        Check.Equal(11, result.Stats.OutputTokens);
        Check.True(result.Error == null && !result.Cancelled);
    }

    [Test]
    public static void ThinkingAndNoiseAreNotText()
    {
        var lines = new List<string>();
        var r = new TurnReader(lines.Add, default);
        r.Feed("not json");
        r.Feed("""{"type":"stream_event","event":{"type":"content_block_start","content_block":{"type":"thinking"}}}""");
        r.Feed("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"secret\n"}}}""");
        r.Feed("""{"type":"system","subtype":"init"}""");
        r.Feed("""{"type":"control_response","response":{"subtype":"success"}}""");
        Check.Equal(0, lines.Count);
        Check.True(r.Thought);
        Check.True(!r.Done);
    }

    [Test]
    public static void AnswerWithoutDeltasStillArrives()
    {
        var lines = new List<string>();
        var r = new TurnReader(lines.Add, default);
        r.Feed("""{"type":"result","subtype":"success","is_error":false,"result":"key esc\ndone"}""");
        Check.Equal("key esc|done", string.Join('|', lines));
    }

    [Test]
    public static void AHalfReceivedLineIsNeverRun()
    {
        const string Failed = """{"type":"result","subtype":"success","is_error":true,"result":"API Error: 529 Overloaded"}""";
        var lines = new List<string>();
        var r = new TurnReader(lines.Add, default);
        r.Feed(Delta("key esc\nclick 64"));
        r.Feed(Failed);
        Check.Equal("key esc", string.Join('|', lines));

        lines.Clear();   // the CLI starts its answer again
        r = new TurnReader(lines.Add, default);
        r.Feed(Delta("click 64"));
        r.Feed("""{"type":"stream_event","event":{"type":"message_start","message":{}}}""");
        r.Feed(Delta("click 640,88\n"));
        Check.Equal("click 640,88", string.Join('|', lines));

        // An unclosed line is completed from the full answer when that shows how it ends, else dropped.
        foreach (var (full, expected) in new[] { ("click 640,88", "click 640,88"), ("done other", "") })
        {
            lines.Clear();
            r = new TurnReader(lines.Add, default);
            r.Feed(Delta("click 64"));
            r.Feed(JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result = full }));
            Check.Equal(expected, string.Join('|', lines), full);
        }
    }

    [Test]
    public static void ErrorsAreReadable()
    {
        static TurnReader Run(params string[] json)
        {
            var r = new TurnReader(_ => { }, default);
            foreach (var j in json) r.Feed(j);
            return r;
        }
        var login = Run("""{"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login"}""");
        Check.True(login.AuthFailed && login.Error!.Contains("not logged in"), login.Error!);

        var limit = Run("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1798617600}}""",
            """{"type":"assistant","error":"rate_limit","message":{}}""",
            """{"type":"result","subtype":"success","is_error":true,"result":"You've hit your limit"}""");
        Check.True(limit.Error!.StartsWith("Claude usage limit reached, resets"), limit.Error);

        var api = Run("""{"type":"result","subtype":"success","is_error":true,"result":"API Error: 529 Overloaded"}""");
        Check.Equal("Claude error: API Error: 529 Overloaded", api.Error!);
        var bare = Run("""{"type":"result","subtype":"error_max_turns","errors":[]}""");
        Check.Equal("Claude error: error_max_turns", bare.Error!);
    }

    [Test]
    public static void UserMessageShapeAndNoBom()
    {
        var bytes = CliInput.User(new UserTurn("say \"hi\"\n", [1, 2, 3])).ToArray();
        Check.Equal((byte)'{', bytes[0]);
        Check.Equal((byte)'\n', bytes[^1]);
        Check.Equal(1, bytes.Count(b => b == '\n'));
        using var doc = JsonDocument.Parse(bytes);
        var content = doc.RootElement.GetProperty("message").GetProperty("content");
        Check.Equal("say \"hi\"\n", content[0].GetProperty("text").GetString()!);
        var source = content[1].GetProperty("source");
        Check.Equal("image/jpeg", source.GetProperty("media_type").GetString()!);
        Check.Equal("AQID", source.GetProperty("data").GetString()!);
    }

    [Test]
    public static void EnvironmentIsCleaned()
    {
        var env = new Dictionary<string, string?>
        {
            ["ANTHROPIC_BASE_URL"] = "x", ["claude_code_use_bedrock"] = "1", ["CLAUDECODE"] = "1", ["MCP_TIMEOUT"] = "1", ["PATH"] = "p",
        };
        CliProcess.CleanEnvironment(env);
        Check.Equal("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC,CLAUDE_CODE_MAX_RETRIES,MAX_THINKING_TOKENS,PATH",
            string.Join(',', env.Keys.Order(StringComparer.Ordinal)));
        Check.Equal("0", env["MAX_THINKING_TOKENS"]!);
    }

    // ---- process handling ----

    [Test]
    public static async Task WarmKeepsASpareAndResetUsesIt()
    {
        var (model, fakes) = Make();
        await model.WarmAsync();
        await model.WarmAsync();
        Check.Equal(2, fakes.Count, "processes");
        model.Reset();  // nothing used yet: keep both
        Check.True(!fakes[0].Killed && !fakes[1].Killed);
        Check.Equal("done ok", (await Send(model)).Text);
        Check.Equal(1, model.Turns);
        model.Reset();
        Check.Equal(0, model.Turns);
        await Send(model);
        Check.Equal(1, fakes[1].Count("\"user\""), "spare took over");
        for (int i = 0; i < 100 && (!fakes[0].Killed || fakes.Count < 3); i++) await Task.Delay(10);
        Check.True(fakes[0].Killed, "old killed");
        Check.Equal(3, fakes.Count, "new spare");
        await model.DisposeAsync();
        Check.True(fakes.All(f => f.HasExited), "all gone");
    }

    [Test]
    public static async Task DeathBetweenTurnsRestarts()
    {
        var (model, fakes) = Make();
        await Send(model);
        await Send(model);
        Check.Equal(2, model.Turns);
        fakes[0].Exit();
        var r = await Send(model);
        Check.True(r.Error == null, r.Error ?? "");
        Check.Equal(1, model.Turns, "new conversation");
        await model.DisposeAsync();
    }

    [Test]
    public static async Task SilentDeathIsRetriedOnceThenReported()
    {
        int sends = 0;
        var (model, _) = Make((f, _) => { sends++; f.ErrorTail = "boom"; f.Exit(); });
        var r = await Send(model);
        Check.Equal(2, sends);
        Check.True(r.Error!.Contains("stopped unexpectedly") && r.Error.Contains("boom"), r.Error);
        await model.DisposeAsync();
    }

    [Test]
    public static async Task DeathAfterOutputIsNotReplayed()
    {
        int sends = 0;
        var (model, _) = Make((f, _) => { sends++; f.Say(Delta("click 1\n")); f.Exit(); });
        var lines = new List<string>();
        var r = await Send(model, lines);
        Check.Equal(1, sends);
        Check.Equal("click 1", lines.Single());
        Check.True(r.Error != null);
        await model.DisposeAsync();
    }

    [Test]
    public static async Task CancelRepeatsTheInterruptUntilTheTurnEnds()
    {
        using var cts = new CancellationTokenSource();
        int interrupts = 0;
        var (model, fakes) = Make((f, w) =>
        {
            if (w.Contains("\"user\"")) f.Say(Delta("one\ntw"));
            else if (++interrupts == 2) f.Say(Delta("o\nthree\n"), Stop, Aborted);
        });
        var lines = new List<string>();
        var r = await model.SendAsync(new UserTurn("hi", null), l => { lines.Add(l); cts.Cancel(); }, cts.Token);
        Check.True(r.Cancelled && r.Error == null, r.Error ?? "not cancelled");
        Check.Equal("one", string.Join('|', lines), "nothing runs after cancel");
        Check.Equal(2, interrupts);
        Check.True(!fakes[0].Killed, "process kept");
        Check.Equal(1, model.Turns);
        fakes[0].OnWrite = Answer;
        await Send(model);
        await Send(model);
        Check.Equal(1, fakes[0].Count("Do not carry it out"), "only the turn after the cancel is marked");
        await model.DisposeAsync();
    }

    [Test]
    public static async Task DeafProcessIsKilledOnCancel()
    {
        var (model, fakes) = Make((_, _) => { });
        model.InterruptTimeout = TimeSpan.FromMilliseconds(200);
        using var cts = new CancellationTokenSource(50);
        var r = await Send(model, ct: cts.Token);
        Check.True(r.Cancelled);
        Check.True(fakes[0].Killed && fakes[0].Count("interrupt") > 1);
        Check.Equal(0, model.Turns);
        await model.DisposeAsync();
    }

    [Test]
    public static async Task AlreadyCancelledSendsNothing()
    {
        var (model, fakes) = Make();
        var r = await Send(model, ct: new CancellationToken(true));
        Check.True(r.Cancelled);
        Check.Equal(0, fakes.Count);
        await model.DisposeAsync();
    }

    [Test]
    public static async Task SilenceTimesOut()
    {
        var (model, fakes) = Make((_, _) => { });
        model.SilenceTimeout = TimeSpan.FromMilliseconds(100);
        var r = await Send(model);
        Check.True(r.Error!.Contains("did not respond") && fakes[0].Killed, r.Error);
        await model.DisposeAsync();
    }

    [Test]
    public static async Task ResetDuringATurnCancelsIt()
    {
        var (model, _) = Make((_, _) => { });
        var turn = Send(model);
        await Task.Delay(50);
        model.Reset();
        var r = await turn;
        Check.True(r.Cancelled && r.Error == null, r.Error ?? "not cancelled");
        Check.Equal(0, model.Turns);
        await model.DisposeAsync();
    }

    [Test]
    public static async Task FailingHandlerStopsLaterLines()
    {
        var (model, _) = Make((f, w) => f.Say(Delta("a\nb\n"), Stop, Ok));
        int calls = 0;
        var r = await model.SendAsync(new UserTurn("hi", null), _ => { calls++; throw new Exception("nope"); }, default);
        Check.Equal(1, calls);
        Check.Equal("Action handler failed: nope", r.Error!);
        await model.DisposeAsync();
    }

    [Test]
    public static async Task LaunchFailureIsAResult()
    {
        var model = new ClaudeModel(() => throw new FileNotFoundException("claude.exe was not found"));
        await model.WarmAsync();
        var r = await Send(model);
        Check.True(r.Error!.Contains("claude.exe was not found"), r.Error);
        await model.DisposeAsync();
    }
}
