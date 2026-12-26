// The spoken instruction queue, and further instructions to an Autonomy run. All fakes: no mic, desktop or Claude.
using System.Collections.Concurrent;
using Swoop.Ui;

namespace Swoop.Tests;

public static class QueueTests
{
    /// <summary>A loop whose requests run until the test ends them.</summary>
    sealed class Loop
    {
        public readonly ConcurrentQueue<string> Ran = new(), Waiting = new();
        public readonly ConcurrentDictionary<string, TaskCompletionSource> Ends = new();
        public readonly ConcurrentQueue<string> Cancelled = new();
        public long Now = 100_000;
        public readonly RequestLoop It;

        public Loop()
        {
            It = new RequestLoop(async (text, ct) =>
            {
                Ran.Enqueue(text);
                try { await End(text).Task.WaitAsync(ct); }
                catch (OperationCanceledException) { Cancelled.Enqueue(text); throw; }
                return new TaskOutcome(true, "", 1, 0, TimeSpan.Zero, null);
            }, _ => { }, _ => { }, new FileLog(Path.Combine(Path.GetTempPath(), "swoop-queue-test.log")), () => "m")
            { Ticks = () => Now };
            It.Queued += Waiting.Enqueue;
        }

        TaskCompletionSource End(string text) => Ends.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        public void Finish(string text) => End(text).TrySetResult();

        public async Task Until(Func<bool> met)
        {
            for (int i = 0; i < 500 && !met(); i++) await Task.Delay(10);
            Check.True(met(), "timed out; ran: " + string.Join(", ", Ran));
        }

        public Task Started(string text) => Until(() => Ran.Contains(text));
    }

    [Test]
    public static async Task SpokenInstructionsWaitTheirTurnAndRunInOrder()
    {
        var loop = new Loop();
        loop.It.SubmitSpoken("one");
        await loop.Started("one");
        loop.It.SubmitSpoken("two");
        loop.It.SubmitSpoken("three");
        Check.Equal("two, three", string.Join(", ", loop.Waiting));
        loop.Finish("one");
        await loop.Started("two");
        Check.True(loop.It.Busy && !loop.Ran.Contains("three"));
        loop.Finish("two");
        await loop.Started("three");
        loop.Finish("three");
        await loop.Until(() => !loop.It.Busy);
        Check.Equal("one, two, three", string.Join(", ", loop.Ran));
        Check.Equal(0, loop.Cancelled.Count);
    }

    [Test]
    public static async Task AtMostEightWaitAndAQuickRepeatIsIgnored()
    {
        var loop = new Loop();
        loop.It.SubmitSpoken("first");
        await loop.Started("first");
        loop.It.SubmitSpoken("First.");
        loop.It.SubmitSpoken("n1");
        loop.Now += 3000;
        loop.It.SubmitSpoken("n1");
        loop.Now += 5000;
        loop.It.SubmitSpoken("n1");   // said again much later: meant
        for (int i = 2; i <= 9; i++) loop.It.SubmitSpoken("n" + i);
        Check.Equal("n1, n1, n2, n3, n4, n5, n6, n7", string.Join(", ", loop.Waiting));
        await loop.It.Stop();
    }

    [Test]
    public static async Task ACorrectionReplacesTheRunningTaskButWaitIsNotAlwaysOne()
    {
        var loop = new Loop();
        loop.It.SubmitSpoken("open paint");
        await loop.Started("open paint");
        loop.It.SubmitSpoken("then draw");
        foreach (var plain in new[] { "wait for it to load", "wait 5 seconds", "notepad too", "no-reply mail, open it" })
            loop.It.SubmitSpoken(plain);
        Check.Equal(5, loop.Waiting.Count);
        Check.Equal(0, loop.Cancelled.Count);
        loop.It.SubmitSpoken("No, not that one");
        await loop.Started("No, not that one");
        Check.Equal("open paint", string.Join(", ", loop.Cancelled));
        loop.Finish("No, not that one");
        await loop.Started("then draw");   // the line survives a correction
        await loop.It.Stop();
    }

    [Test]
    public static async Task StopClearsTheLineAndASteeredInstructionIsNeitherQueuedNorReplaces()
    {
        var loop = new Loop();
        var steered = new List<string>();
        loop.It.Steer = text => { if (!text.Contains("steer")) return false; steered.Add(text); return true; };
        loop.It.SubmitSpoken("steer nothing, idle");
        await loop.Started("steer nothing, idle");
        Check.Equal(0, steered.Count);
        loop.It.SubmitSpoken("actually steer left");
        loop.It.SubmitSpoken("later");
        Check.Equal("actually steer left", string.Join(", ", steered));
        Check.Equal("later", string.Join(", ", loop.Waiting));
        Check.Equal(0, loop.Cancelled.Count);
        loop.It.SubmitSpoken("stop");
        await loop.Until(() => !loop.It.Busy);
        Check.Equal(1, loop.Ran.Count);

        // "stop" while the words are still being offered to the run wins over them.
        loop.It.SubmitSpoken("again");
        await loop.Started("again");
        loop.It.Steer = _ => { loop.It.Stop(); return false; };
        loop.It.SubmitSpoken("too late");
        await loop.Until(() => !loop.It.Busy);
        Check.True(!loop.Ran.Contains("too late") && !loop.Waiting.Contains("too late"));
    }
}

public static partial class AgentRunnerTests
{
    [Test]
    public static async Task QueueAnInstructionReachesEveryLaterTurnAndTheCheckOfDone()
    {
        var rig = Unattended();
        Check.True(!rig.Runner.AddInstruction("too early"), "no run yet");
        rig.Model.Script.Enqueue((onLine, _) =>
        {
            // Said while this turn is in flight: its "done" has not heard it.
            Check.True(rig.Runner.AddInstruction("also print them"));
            onLine("done Filed.");
            return Task.FromResult(Model.Result("done Filed."));
        });
        rig.Model.Reply("click 1").Reply("done Printed.").Reply("done Filed and printed.");
        var outcome = await rig.Auto();
        Check.True(outcome.Success, outcome.Answer);
        Check.Equal(4, outcome.ModelTurns);
        Check.True(!rig.Model.Sent[0].Text.Contains("also print them"), rig.Model.Sent[0].Text);
        Check.True(!rig.Model.Sent[1].Text.Contains("You said the goal is done"), rig.Model.Sent[1].Text);
        foreach (var turn in rig.Model.Sent.Skip(1)) Check.True(turn.Text.Contains("- also print them"), turn.Text);
        Check.True(rig.Model.Sent[3].Text.Contains("further instructions is met"), rig.Model.Sent[3].Text);
        Check.True(!rig.Runner.AddInstruction("too late"), "the run is over");
    }

    [Test]
    public static async Task QueueInstructionsAreBoundedAndRefusedOnceStopped()
    {
        var rig = Unattended();
        using var stop = new CancellationTokenSource();
        rig.Model.Script.Enqueue((onLine, _) =>
        {
            for (int i = 0; i < 30; i++) Check.True(rig.Runner.AddInstruction($"extra {i:00} " + new string('x', 2000)));
            onLine("click 1");
            return Task.FromResult(Model.Result("click 1"));
        });
        rig.Model.Script.Enqueue((_, _) =>
        {
            stop.Cancel();
            Check.True(!rig.Runner.AddInstruction("after stop"), "stopped");
            return Task.FromResult(Model.Result(""));
        });
        var outcome = await rig.Auto(ct: stop.Token);
        Check.True(!outcome.Success);
        var told = rig.Model.Sent[1].Text;
        Check.True(told.Contains("extra 29") && told.Contains("extra 10") && !told.Contains("extra 09"), "newest kept");
        Check.True(told.Contains("older ones were dropped") && told.Length < 16000, "bounded: " + told.Length);
    }
}
