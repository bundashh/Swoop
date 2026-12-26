// Swoop benchmark over a simulated desktop.
//   dotnet run -c Release --project tools/Bench -- [--model <id>] [--only <name>] [--json <path>]
//                                                  [--timeout <seconds>] [--verbose] [--list] [--selftest] [--dump <dir>]
using System.Diagnostics;
using System.Text.Json;
using Swoop;
using Swoop.Agent;
using Swoop.Bench;
using Swoop.Claude;

string? model = null, only = null, json = null, dump = null;
int timeout = 90;
bool verbose = false, selftest = false, list = false;
for (int i = 0; i < args.Length; i++)
{
    string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");
    switch (args[i])
    {
        case "--model": model = Next(); break;
        case "--only": only = Next(); break;
        case "--json": json = Next(); break;
        case "--timeout": timeout = int.Parse(Next()); break;
        case "--verbose": verbose = true; break;
        case "--list": list = true; break;
        case "--selftest": selftest = true; break;
        case "--dump": dump = Next(); break;
        default:
            Console.Error.WriteLine($"unknown argument {args[i]}");
            return 2;
    }
}

if (selftest) return SelfTest.Run();

var tasks = Tasks.All.Where(t => only == null || t.Name.Contains(only, StringComparison.OrdinalIgnoreCase)).ToList();
if (tasks.Count == 0 || list)
{
    foreach (var t in Tasks.All) Console.WriteLine($"{t.Name,-18} {string.Join(" / ", t.Requests)}");
    return list ? 0 : 2;
}
if (dump != null)
{
    Directory.CreateDirectory(dump);
    foreach (var t in tasks)
        File.WriteAllBytes(Path.Combine(dump, t.Name + ".jpg"), Renderer.Render(t.NewDesktop(), 1366, 70).Jpeg);
    return 0;
}

var settings = new Settings();
if (model != null) settings.Model = model;

var claude = new ClaudeModel(settings);
var results = new List<Result>();
Console.WriteLine($"model {settings.Model}, effort {settings.Effort}, {tasks.Count} tasks");
Console.WriteLine($"{"task",-18} {"ok",-4} {"first",7} {"total",7} {"turns",5}");
try
{
    foreach (var task in tasks)
    {
        var result = await Run(task);
        results.Add(result);
        Console.WriteLine($"{result.Name,-18} {(result.Success ? "yes" : "NO"),-4} {Seconds(result.FirstActionMs),7} {Seconds(result.TotalMs),7} {result.Turns,5}"
            + (result.Success ? "" : "  " + Short(result.Error)));
    }
}
finally { await claude.DisposeAsync(); }

double? first = Median(results.Where(r => r.FirstActionMs != null).Select(r => r.FirstActionMs!.Value));
double? total = Median(results.Select(r => r.TotalMs));
double? turns = Median(results.Select(r => (double)r.Turns));
int ok = results.Count(r => r.Success);
Console.WriteLine($"{"median",-18} {$"{ok}/{results.Count}",-4} {Seconds(first),7} {Seconds(total),7} {turns,5}");
if (json != null)
{
    var report = new
    {
        model = settings.Model, effort = settings.Effort, date = DateTime.Now, passed = ok, count = results.Count,
        medianFirstActionMs = first, medianTotalMs = total, medianTurns = turns, tasks = results,
    };
    File.WriteAllText(json, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    Console.WriteLine("wrote " + Path.GetFullPath(json));
}
return ok == results.Count ? 0 : 1;

// For a task with a follow-up: first action is the first request's, total and turns cover both.
async Task<Result> Run(BenchTask task)
{
    var desk = task.NewDesktop();
    var ui = new FakeUi(desk, task.Approve, task.Reply, verbose);
    var watch = new Stopwatch();
    double? firstAction = null, totalMs = 0;
    int turns = 0, actions = 0;
    bool claimed = true;
    var answers = new List<string>();
    string? error = null;
    try
    {
        // Each task is a fresh conversation, started ahead of time as the app does.
        claude.Reset();
        using (var warm = new CancellationTokenSource(TimeSpan.FromSeconds(timeout)))
            await claude.WarmAsync(warm.Token);
        var runner = new AgentRunner(claude, new FakeObserver(desk, settings), new FakeScreen(desk),
            new FakeInput(desk), new FakeApps(desk), ui, settings) { Memory = null, Meter = null, Tokens = null };

        for (int i = 0; i < task.Requests.Length && error == null; i++)
        {
            double? acted = null;
            desk.Acted = () => acted ??= watch.Elapsed.TotalMilliseconds;
            int said = ui.Said.Count;
            if (verbose) Console.WriteLine($"  > {task.Requests[i]}");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
            watch.Restart();
            // Task.Run + WaitAsync: a runner that blocks or ignores cancellation must not hang the bench.
            var outcome = await Task.Run(() => runner.RunAsync(task.Requests[i], cts.Token)).WaitAsync(TimeSpan.FromSeconds(timeout + 5));
            totalMs += watch.Elapsed.TotalMilliseconds;
            if (i == 0) firstAction = acted ?? outcome.FirstAction?.TotalMilliseconds;
            turns += outcome.ModelTurns;
            actions += outcome.Actions;
            claimed &= outcome.Success;
            var answer = string.Join(" ", ui.Said.Skip(said).Append(outcome.Answer));
            answers.Add(outcome.Answer);
            if (verbose) Console.WriteLine($"    answer: {outcome.Answer} (runner success {outcome.Success})");
            error = cts.IsCancellationRequested ? "timed out" : task.Check(desk, answer, i);
        }
    }
    catch (Exception e)
    {
        error = e is TimeoutException or OperationCanceledException ? "timed out" : $"{e.GetType().Name}: {e.Message}";
        if (totalMs == 0) totalMs = watch.Elapsed.TotalMilliseconds;
        if (verbose) Console.WriteLine(e);
    }
    return new Result(task.Name, error == null, firstAction, totalMs!.Value, turns, actions, claimed, string.Join(" | ", answers), error, [.. desk.Events]);
}

static string Seconds(double? ms) => ms is { } v ? (v / 1000).ToString("0.00") + "s" : "-";
static string Short(string? s) => s is null ? "" : s.Length > 100 ? s[..100].ReplaceLineEndings(" ") + "..." : s.ReplaceLineEndings(" ");

static double? Median(IEnumerable<double> values)
{
    var v = values.Order().ToArray();
    return v.Length == 0 ? null : (v[(v.Length - 1) / 2] + v[v.Length / 2]) / 2;
}

sealed record Result(string Name, bool Success, double? FirstActionMs, double TotalMs, int Turns, int Actions,
    bool RunnerSuccess, string Answer, string? Error, string[] Events);
