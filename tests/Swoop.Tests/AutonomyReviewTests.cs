// Failures that only show when nobody is watching a run. Same fakes as AutonomyTests.
using System.Diagnostics;
using Swoop.Claude;

namespace Swoop.Tests;

public static partial class AgentRunnerTests
{
    [Test]
    public static async Task BlockedNotesDoNotCrowdOutWhatWasDone()
    {
        var rig = Unattended();
        rig.Model.Reply([.. Enumerable.Range(1, 15).Select(i => $"note blocked: {i} " + new string('x', 280)), "click 1"]);
        rig.Model.Reply("note done: invoice seven filed", "click 1").Reply("done cannot: enough");
        await rig.Auto();
        var late = rig.Model.Sent[2].Text;
        Check.True(late.Contains("done: invoice seven filed") && late.Contains("blocked: 15 "), late);
    }

    [Test]
    public static async Task ScrollingToCheckADoneDoesNotWithdrawIt()
    {
        var rig = Unattended();
        rig.Model.Reply("done Saved.").Reply("scroll down").Reply("done Saved.");
        var outcome = await rig.Auto();
        Check.True(outcome.Success, outcome.Answer);
        Check.Equal(3, outcome.ModelTurns);
    }

    [Test]
    public static async Task DoneWithMoreChangesEveryTimeEndsTheRun()
    {
        var rig = Unattended();
        for (int i = 0; i < 20; i++) rig.Model.Reply("click 1", "done Saved.");
        var outcome = await rig.Auto();
        Check.True(!outcome.Success && outcome.Answer.Contains("never checked"), outcome.Answer);
        Check.Equal(6, outcome.ModelTurns);
    }

    [Test]
    public static async Task ARefusedClickIsNotDoneByEnterOrByAScreenshotPoint()
    {
        var rig = Unattended(changing: false);
        var view = View();
        rig.Observer.Next = _ => view with
        {
            Elements = [view.Elements[0] with { Focused = true }, view.Elements[1] with { Focused = false }]
        };
        rig.Ui.Approve = _ => false;
        var alpha = view.Shot!;
        int x = (int)((150 - alpha.Bounds.X) * (double)alpha.ImageSize.Width / alpha.Bounds.Width);
        int y = (int)((125 - alpha.Bounds.Y) * (double)alpha.ImageSize.Height / alpha.Bounds.Height);
        rig.Model.Reply("confirm Deletes it.", "click 1").Reply("key enter").Reply($"click {x},{y}").Reply("done cannot: refused");
        await rig.Auto();
        Check.Equal(1, rig.Ui.Confirms.Count);
        Check.Equal(0, rig.Input.Calls.Count, string.Join(", ", rig.Input.Calls));
    }

    [Test]
    public static async Task EachRetryWaitsMuchLongerThanTheLast()
    {
        var rig = Unattended();
        rig.Runner.RetryDelay = TimeSpan.FromMilliseconds(20);
        for (int i = 0; i < 4; i++) rig.Model.Script.Enqueue((_, _) => Task.FromResult(Model.Result("", "overloaded")));
        var watch = Stopwatch.StartNew();
        await rig.Auto();
        Check.True(watch.ElapsedMilliseconds >= 380, $"20 + 80 + 320 ms expected, took {watch.ElapsedMilliseconds}");
    }

    [Test]
    public static async Task TheReportIsOnDiskBeforeTheRunEnds()
    {
        var folder = Directory.CreateTempSubdirectory("swoop-report-").FullName;
        try
        {
            var rig = Unattended();
            rig.Runner.ReportFolder = folder;
            string during = "";
            rig.Model.Reply("note done: first part", "click 1");
            rig.Model.Script.Enqueue((onLine, _) =>
            {
                during = File.ReadAllText(Directory.GetFiles(folder).Single());
                onLine("done cannot: enough");
                return Task.FromResult(Model.Result("done cannot: enough"));
            });
            await rig.Auto();
            Check.True(during.Contains("Not finished") && during.Contains("done: first part"), during);
            var after = File.ReadAllText(Directory.GetFiles(folder).Single());
            Check.True(!after.Contains("Not finished") && after.Contains("cannot be done"), after);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Test]
    public static async Task GoingRoundSixActionsOnOneScreenIsNoProgress()
    {
        var rig = Unattended(changing: false);
        for (int i = 0; i < 80; i++) rig.Model.Reply($"key f{i % 6 + 1}");
        var outcome = await rig.Auto();
        Check.True(outcome.Answer.Contains("No progress"), outcome.Answer);
        Check.True(outcome.ModelTurns <= 30, "turns: " + outcome.ModelTurns);
    }
}
