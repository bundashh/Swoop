// Autonomy runs against the same fakes: nothing here touches the desktop or calls Claude.
using Swoop.Agent;
using Swoop.Claude;

namespace Swoop.Tests;

public static class AutonomyCommandTests
{
    [Test]
    public static void TheOwnersWordsStartIt()
    {
        foreach (var (said, goal) in new[]
        {
            ("autonomy: sort the photos", "sort the photos"), ("Autonomy sort the photos.", "sort the photos"),
            ("autonomy mode, sort the photos", "sort the photos"), ("autonomously sort the photos", "sort the photos"),
            ("please work on my essay until it's done", "work on my essay"), ("work on the list until it is finished.", "work on the list"),
            ("work on it until that’s all done", "work on it"),
        })
            Check.Equal(goal, Autonomy.Goal(said), said);
        foreach (var other in new[]
        {
            "autonomy", "autonomy:", "what does autonomy mean", "autonomy is a nice word", "autonomy settings", "work on my essay",
            "work on it until 5 pm", "open notepad", "auto", "click the autonomy button",
        })
            Check.True(Autonomy.Goal(other) is null, other);
    }
}

public static partial class AgentRunnerTests
{
    /// <summary>A rig whose screen changes every look, as it does while work is getting somewhere.</summary>
    static Rig Unattended(bool changing = true)
    {
        var rig = new Rig();
        if (changing) rig.Observer.Next = n => View() with { WindowTitle = "Page " + n };
        rig.Runner.RetryDelay = TimeSpan.FromMilliseconds(1);
        return rig;
    }

    static Task<TaskOutcome> Auto(this Rig rig, string goal = "file every invoice", CancellationToken ct = default) =>
        rig.Runner.RunAutonomyAsync(goal, ct);

    static string Report(Rig rig) => rig.Ui.Said.Last(s => s.StartsWith("Ended: "));

    [Test]
    public static async Task ARunGoesPastThirtyStepsAndKeepsGoalAndProgressInEveryTurn()
    {
        var rig = Unattended();
        rig.Model.Reply("note plan: go through them in order", "note left: 45 invoices", "click 1");
        for (int i = 2; i <= 45; i++) rig.Model.Reply($"note done: invoice {i} " + new string('x', 80), $"note left: {45 - i} invoices", "click 1");
        rig.Model.Reply("done All filed.").Reply("done All 45 filed.");
        var outcome = await rig.Auto();
        Check.True(outcome.Success, outcome.Answer);
        Check.Equal(47, outcome.ModelTurns);
        Check.True(outcome.Answer.Contains("All 45 filed."), outcome.Answer);
        foreach (var turn in rig.Model.Sent)
        {
            Check.True(turn.Text.Contains("Goal: \"file every invoice\""), turn.Text);
            Check.True(turn.Text.Length < 7000, "bounded: " + turn.Text.Length);
            Check.Equal(1, turn.Text.Split("Front: ").Length - 1, "only the current screen");
        }
        var late = rig.Model.Sent[44].Text;
        Check.True(late.Contains("note plan") && late.Contains("plan: go through them in order"), "the plan is kept: " + late);
        Check.True(late.Contains("left: 1 invoices") && !late.Contains("left: 2 invoices"), "only the newest left: " + late);
        Check.True(late.Contains("done: invoice 44 ") && late.Contains("some older notes were dropped"), late);
        Check.True(late.Contains("step 45 of at most 150"), late);
    }

    [Test]
    public static async Task DoneIsCheckedAgainstTheScreenBeforeItIsAccepted()
    {
        var rig = Unattended();
        rig.Model.Reply("click 1", "done Saved.").Reply("click 2").Reply("done Saved now.").Reply("done Saved, verified.");
        var outcome = await rig.Auto();
        Check.True(outcome.Success, outcome.Answer);
        Check.Equal(4, outcome.ModelTurns);
        Check.True(rig.Model.Sent[1].Text.Contains("You said the goal is done: \"Saved.\""), rig.Model.Sent[1].Text);
        Check.True(!rig.Model.Sent[2].Text.Contains("You said the goal is done"), "acting withdrew the claim");
        Check.True(rig.Model.Sent[3].Text.Contains("\"Saved now.\""), rig.Model.Sent[3].Text);
        Check.True(!rig.Ui.Said.Contains("Saved."), "an unchecked claim is not announced");
    }

    [Test]
    public static async Task AnUnansweredOrRefusedConfirmationIsSkippedAndNeverAskedAgain()
    {
        var rig = Unattended();
        rig.Ui.Approve = _ => false;
        rig.Model.Reply("confirm Deletes the draft.", "click 1").Reply("click 1").Reply("click 2", "done ok").Reply("done ok");
        var outcome = await rig.Auto();
        Check.True(outcome.Success, outcome.Answer);
        Check.Equal(1, rig.Ui.Confirms.Count);
        Check.Equal(1, rig.Input.Calls.Count);      // only click 2
        Check.True(rig.Model.Sent[1].Text.Contains("do not retry it, carry on"), rig.Model.Sent[1].Text);
        Check.True(rig.Model.Sent[2].Text.Contains("it was not approved before"), rig.Model.Sent[2].Text);
        Check.True(rig.Model.Sent[2].Text.Contains("Skipped; never try or ask these again:\n- not approved: click 1"), rig.Model.Sent[2].Text);
        Check.True(Report(rig).Contains("Skipped 1: not approved: click 1"), Report(rig));
    }

    [Test]
    public static async Task AnUnansweredQuestionDoesNotEndTheRun()
    {
        var rig = Unattended();
        rig.Ui.Answer = null;
        rig.Model.Reply("ask Which folder?").Reply("ask Which folder?").Reply("click 1", "done ok").Reply("done ok");
        var outcome = await rig.Auto();
        Check.True(outcome.Success, outcome.Answer);
        Check.Equal(1, rig.Ui.Questions.Count);
        Check.True(rig.Model.Sent[1].Text.Contains("Nobody answered. Do not ask this again"), rig.Model.Sent[1].Text);
        Check.True(Report(rig).Contains("question nobody answered: Which folder?"), Report(rig));

        var answered = Unattended();
        answered.Model.Reply("ask Which folder?").Reply("done ok").Reply("done ok");
        await answered.Auto();
        Check.True(answered.Model.Sent[2].Text.Contains("owner answered \"Which folder?\": the blue one"), answered.Model.Sent[2].Text);
    }

    [Test]
    public static async Task ItStopsAtItsOwnStepAndTimeLimits()
    {
        var rig = Unattended();
        (rig.Settings.MaxSteps, rig.Settings.AutonomyMaxSteps) = (2, 5);
        for (int i = 0; i < 5; i++) rig.Model.Reply("click 1");
        var outcome = await rig.Auto();
        Check.True(!outcome.Success);
        Check.Equal(5, outcome.ModelTurns);
        Check.True(outcome.Answer.Contains("limit of 5 steps"), outcome.Answer);

        var slow = Unattended();
        slow.Input.After = _ => slow.Now += TimeSpan.FromMinutes(25);
        for (int i = 0; i < 9; i++) slow.Model.Reply("click 1");
        outcome = await slow.Auto();
        Check.Equal(3, outcome.ModelTurns);
        Check.True(outcome.Answer.Contains("time limit of 60 minutes"), outcome.Answer);
    }

    [Test]
    public static async Task ItStopsWhenClaudeSaysItCannotBeDone()
    {
        var rig = Unattended();
        rig.Model.Reply("done cannot: the file is not there.");
        var outcome = await rig.Auto();
        Check.True(!outcome.Success);
        Check.Equal("Claude says it cannot be done: the file is not there.", outcome.Answer);
        Check.Equal(1, outcome.ModelTurns);
    }

    [Test]
    public static async Task ItWarnsOnceThenStopsWhenNothingChanges()
    {
        var rig = Unattended(changing: false);
        for (int i = 0; i < 20; i++) rig.Model.Reply("click 1");
        var outcome = await rig.Auto();
        Check.True(outcome.Answer.StartsWith("No progress"), outcome.Answer);
        Check.Equal(5, outcome.ModelTurns);
        Check.Equal(1, rig.Model.Sent.Count(t => t.Text.Contains("Warning: you keep doing the same thing")));

        // Going back and forth is no progress either.
        var circles = Unattended(changing: false);
        circles.Observer.Next = n => View() with { WindowTitle = n % 2 == 0 ? "A" : "B" };
        for (int i = 0; i < 20; i++) circles.Model.Reply(i % 2 == 0 ? "click 1" : "key esc");
        outcome = await circles.Auto();
        Check.True(outcome.Answer.StartsWith("No progress") && outcome.ModelTurns < 12, outcome.Answer + " " + outcome.ModelTurns);
    }

    [Test]
    public static async Task ItStopsAtThePlanLimit()
    {
        var rig = Unattended();
        double used = 95;
        rig.Runner.Usage = _ => Task.FromResult<UsageSnapshot?>(new([new("5-hour", 10, null), new("Weekly", used, null)]));
        rig.Input.After = _ => used += 1;
        for (int i = 0; i < 9; i++) rig.Model.Reply("click 1");
        var outcome = await rig.Auto();
        Check.Equal(5, outcome.ModelTurns);     // read every five steps
        Check.True(outcome.Answer.Contains("Weekly limit is 100% used"), outcome.Answer);

        var full = Unattended();
        full.Runner.Usage = _ => Task.FromResult<UsageSnapshot?>(new([new("Weekly", 99, null)]));
        outcome = await full.Auto();
        Check.Equal(0, full.Model.Sent.Count, "not started");
        Check.True(outcome.Answer.Contains("99%"), outcome.Answer);

        var hit = Unattended();
        hit.Model.Script.Enqueue((_, _) => Task.FromResult(Model.Result("", "Claude usage limit reached, resets Fri 09:00.")));
        outcome = await hit.Auto();
        Check.Equal(1, outcome.ModelTurns);
        Check.True(outcome.Answer.Contains("usage limit reached"), outcome.Answer);
    }

    [Test]
    public static async Task PassingErrorsAreRetriedAndSeveralInARowStopIt()
    {
        var rig = Unattended();
        for (int i = 0; i < 2; i++) rig.Model.Script.Enqueue((_, _) => Task.FromResult(Model.Result("", "overloaded")));
        rig.Model.Script.Enqueue((_, _) => throw new IOException("pipe broke"));
        rig.Model.Reply("click 1", "done ok").Reply("done ok");
        var outcome = await rig.Auto();
        Check.True(outcome.Success, outcome.Answer);
        Check.Equal(5, outcome.ModelTurns);

        var broken = Unattended();
        for (int i = 0; i < 6; i++) broken.Model.Script.Enqueue((_, _) => Task.FromResult(Model.Result("", "overloaded")));
        outcome = await broken.Auto();
        Check.Equal(4, outcome.ModelTurns);
        Check.True(outcome.Answer.Contains("4 errors in a row: overloaded"), outcome.Answer);

        var locked = Unattended();
        locked.Observer.Next = _ => throw new InvalidOperationException("desktop is locked");
        outcome = await locked.Auto();
        Check.True(outcome.Answer.Contains("screen could not be read"), outcome.Answer);
        Check.Equal(4, locked.Observer.Calls.Count);
    }

    [Test]
    public static async Task TheOwnersStopEndsItAndIsReported()
    {
        var rig = Unattended();
        using var stop = new CancellationTokenSource();
        rig.Input.After = _ => stop.Cancel();
        rig.Model.Reply("click 1", "click 2");
        var outcome = await rig.Auto(ct: stop.Token);
        Check.True(!outcome.Success);
        Check.Equal("Stopped by you.", outcome.Answer);
        Check.Equal(1, rig.Input.Calls.Count);
        Check.True(Report(rig).Contains("Stopped by you."), Report(rig));

        var corner = Unattended();
        corner.Input.After = _ => corner.Input.CursorPosition = new(0, 0);
        corner.Model.Reply("click 1", "click 2");
        outcome = await corner.Auto();
        Check.True(outcome.Answer.Contains("top-left corner"), outcome.Answer);
        Check.Equal(1, corner.Input.Calls.Count);
    }

    sealed class Awake(List<string> calls) : IDisposable
    {
        public void Dispose() => calls.Add("released");
    }

    [Test]
    public static async Task TheRunKeepsThePcAwakeAndWritesAReportWithoutPasswords()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"swoop-auto-{Guid.NewGuid():N}");
        try
        {
            var rig = Unattended();
            var awake = new List<string>();
            var states = new List<AutonomyState?>();
            rig.Runner.KeepAwake = () => { awake.Add("held"); return new Awake(awake); };
            rig.Runner.AutonomyChanged += states.Add;
            rig.Runner.ReportFolder = folder;
            rig.Observer.Next = n => View() with
            {
                WindowTitle = "Page " + n,
                Elements = [new UiElement(1, "edit", "Password", null, new(100, 100, 100, 50), Focused: true, IsPassword: true)],
            };
            rig.Model.Reply("type \"hunter2horse\"", "note done: typed hunter2horse into the box").Reply("done Signed in.").Reply("done Signed in.");
            await rig.Auto("sign in to the test page");
            Check.Equal("held|released", string.Join('|', awake));
            Check.True(states[0] is { Step: 0 } && states[1] is { Step: 1, MaxSteps: 150 } && states[^1] is null, "bar states");
            var text = File.ReadAllText(Directory.GetFiles(folder, "task-*.md").Single());
            Check.True(text.Contains("Goal: sign in to the test page") && text.Contains("Goal complete") && text.Contains("Steps: 3")
                && text.Contains("## Progress notes") && text.Contains("## Skipped"), text);
            Check.True(!text.Contains("hunter2horse"), text);
            Check.True(Report(rig).Contains("Report: logs\\task-"), Report(rig));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Test]
    public static async Task ClaudeCannotPressSwoopsOwnShortcuts()
    {
        var rig = Unattended();
        rig.Model.Reply("key ctrl+alt+s", "type \"autonomy: x\\n\"").Reply("key Ctrl+Alt+Space").Reply("done ok").Reply("done ok");
        await rig.Auto();
        Check.Equal(0, rig.Input.Calls.Count);
    }
}
