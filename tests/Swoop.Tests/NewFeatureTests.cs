// The token count, clearing the context and the small bar. Fakes and off-screen windows only.
using System.Drawing;
using Swoop.Agent;
using Swoop.Claude;
using Swoop.Ui;
using Swoop.Voice;
using static Swoop.Tests.UiTests;

namespace Swoop.Tests;

public static class NewFeatureTests
{
    static TurnStats Stats(int input, int write, int read, int output) => new(default, default, input, read, write, output);

    [Test]
    public static void TokensAreCountedBySessionDayAndAllTime()
    {
        var path = Path.Combine(Path.GetTempPath(), $"swoop-tokens-{Guid.NewGuid():N}.json");
        try
        {
            var day = new DateTime(2026, 3, 1, 23, 0, 0);
            var meter = new TokenMeter(path);
            meter.Add(Stats(1, 2, 3, 4), day);
            meter.Add(Stats(10, 20, 30, 40), day);
            meter.Add(Stats(0, 0, 0, 0), day);
            var now = meter.Report(day);
            Check.Equal(new TokenCount(11, 22, 33, 44), now.Today);
            Check.Equal((33L, 110L), (now.Today.NewInput, now.Today.Total));

            var again = new TokenMeter(path);
            var next = again.Report(day.AddDays(1));
            Check.Equal((0L, 0L, 110L), (next.Session.Total, next.Today.Total, next.All.Total));
            again.Add(Stats(5, 0, 0, 0), day.AddDays(1));
            next = again.Report(day.AddDays(1));
            Check.Equal((5L, 5L, 115L), (next.Session.Total, next.Today.Total, next.All.Total));
        }
        finally { File.Delete(path); }
    }

    [Test]
    public static void ABadOrMissingTokenFileBreaksNothing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"swoop-tokens-{Guid.NewGuid():N}.json");
        try
        {
            foreach (var bad in new[] { null, "not json", "null", "{}", "{\"All\":\"x\"}" })
            {
                if (bad is not null) File.WriteAllText(path, bad);
                var meter = new TokenMeter(path);
                meter.Add(Stats(1, 0, 0, 1), DateTime.Now);
                Check.Equal(2L, meter.Report(DateTime.Now).Session.Total, bad ?? "missing");
            }
            var nowhere = new TokenMeter(Path.Combine(path, "no", "such.json"));
            nowhere.Add(Stats(1, 0, 0, 1), DateTime.Now);
            Check.Equal(2L, nowhere.Report(DateTime.Now).All.Total);
        }
        finally { File.Delete(path); }
    }

    [Test]
    public static void OwnWordsStartALongTaskAndNothingElseDoes()
    {
        foreach (var said in new[]
        {
            "clean up my downloads until it's done", "keep going until the inbox is empty", "Swoop, keep working on the report.",
            "don't stop until every file is renamed", "sort these, do it on your own", "can you do this on your own?",
            "open the mail app and keep going until it's sorted", "hey do not stop until the list is empty",
        })
            Check.True(Autonomy.Goal(said) is not null, said);
        foreach (var said in new[]
        {
            "open notepad", "keep it", "keep going", "don't stop the music", "what happens if I keep going until 5",
            "is it done", "how do I keep working on my posture?", "did you do that on your own", "type keep going until it works",
            "tell Sam and keep working on it", "wait until it's done", "scroll down and wait until it is finished",
            "search for self driving cars that work autonomously", "are you done", "don't close it until it's done",
            "when is the download done", "stop until I say", "keep working on it?",
        })
            Check.True(Autonomy.Goal(said) is null, said);
        Check.Equal((Heard.Command, "keep going until the inbox is empty"),
            SpokenRules.Route("keep going until the inbox is empty", new VoiceScene()), "no name needed");
        Check.True(!RequestLoop.IsStop("don't stop until it's done"));
    }

    [Test]
    public static void OnlyThoseWordsClearTheContext()
    {
        foreach (var said in new[] { "clear context", "Clear the context.", "Swoop, clear the context please" })
            Check.True(RequestLoop.IsClearContext(said), said);
        foreach (var said in new[] { "clear the screen", "clear", "what does clear context do", "clear the context menu" })
            Check.True(!RequestLoop.IsClearContext(said), said);
    }

    [Test]
    public static async Task ClearingStopsTheTaskForgetsTheQueueAndCallsNoModel()
    {
        var ran = new List<string>();
        var order = new List<string>();
        var loop = new RequestLoop(async (text, ct) =>
        {
            ran.Add(text);
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { order.Add("stopped"); }
            return new TaskOutcome(true, "", 0, 0, default, null);
        }, _ => { }, _ => { }, new FileLog(Path.Combine(Path.GetTempPath(), "swoop-clear.log")), () => "test")
        { Forget = () => order.Add("forgot") };
        loop.SubmitSpoken("first thing");
        for (var i = 0; i < 100 && ran.Count == 0; i++) await Task.Delay(10);
        loop.SubmitSpoken("second thing");
        loop.SubmitSpoken("clear the context");
        for (var i = 0; i < 200 && loop.Busy; i++) await Task.Delay(10);
        Check.Equal("first thing", string.Join('|', ran));
        Check.Equal("stopped|forgot", string.Join('|', order));
        await loop.Submit("clear context");
        Check.Equal("first thing", string.Join('|', ran));
        Check.Equal(3, order.Count);
    }

    [Test]
    public static Task OnlyTheOwnerClearsAndThePanelShowsTheTokens() => WithOverlay(overlay =>
    {
        var cleared = 0;
        overlay.NewConversationRequested += () => cleared++;
        overlay.Show();
        PostClick(overlay, overlay.ClearButton);
        Pump();
        Check.Equal(0, cleared, "a posted click cleared the context");
        Check.True(overlay.BarMenu.Items.Cast<ToolStripItem>().All(i => !i.Text!.Contains("Autonomy")));

        var count = new TokenCount(1000, 500, 40000, 300);
        overlay.TokenUse = () => new(count, count, count);
        PostClick(overlay, overlay.UsageRing);
        Check.Equal(1, overlay.PanelLines.Count(l => l.Text == "Today: 1.5k new input · 40k cache read · 300 output"));
    });

    [Test]
    public static void TheReasoningLevelIsSavedBesideTheRest()
    {
        var path = Path.Combine(Path.GetTempPath(), $"swoop-effort-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{ "model": "auto", "effort": "low", "Permission": "AskLess" }""");
            new Settings { Effort = "xhigh" }.SaveEffort(path);
            var again = Settings.Load(path);
            Check.Equal(("xhigh", "auto", PermissionLevel.AskLess), (again.Effort, again.Model, again.Permission));
        }
        finally { File.Delete(path); }
    }

    static readonly UsageSnapshot Nearly = new([new("5-hour", 92, DateTimeOffset.Now.AddHours(3)),
        new("Weekly", 96, DateTimeOffset.Now.AddDays(5))]);

    /// <summary>Set SWOOP_BAR_PNG to a file name to keep a picture of the states drawn here.</summary>
    [Test]
    public static Task TheSmallBarShowsEverythingWhole() => WithOverlay(overlay =>
    {
        var shots = new List<Bitmap>();
        void Shot()
        {
            Pump();
            var picture = new Bitmap(overlay.Width, overlay.Height);
            overlay.DrawToBitmap(picture, new Rectangle(Point.Empty, overlay.Size));
            shots.Add(picture);
        }
        var count = new TokenCount(123_000, 40_000, 2_400_000, 9_000);
        overlay.TokenUse = () => new(count, count, count);
        overlay.Show();
        Check.Equal(600, overlay.Width, "400 units at 150%");
        var bar = overlay.Height;
        void Fits(params Rectangle[] more)
        {
            Rectangle[] parts = [overlay.UsageRing, overlay.ClearButton, overlay.SettingsButton, overlay.MicButton, overlay.CloseButton, .. more];
            for (var i = 0; i < parts.Length; i++)
            {
                Check.True(overlay.ClientRectangle.Contains(parts[i]) && !parts[i].IsEmpty, $"{parts[i]} in {overlay.ClientSize}");
                for (var j = 0; j < i; j++) Check.True(!parts[i].IntersectsWith(parts[j]), $"{parts[i]} over {parts[j]}");
            }
        }
        overlay.ShowUsage(Nearly);
        Check.Equal((bar, 0), (overlay.Height, overlay.PanelLines.Length), "no numbers until the ring is clicked");
        Check.Equal(Color.FromArgb(214, 98, 110), overlay.RingColor);
        Fits();
        Shot();                                                            // collapsed, nearly out
        PostClick(overlay, overlay.SettingsButton);
        Check.True(overlay.Height > bar && overlay.PanelLines.Length == 0 && overlay.EffortLevels.All(r => r.IsEmpty));
        Fits(overlay.ModelChip, overlay.EffortChip, overlay.PermissionsButton);
        Shot();                                                            // gear open
        PostClick(overlay, overlay.EffortChip);
        Check.True(overlay.EffortLevels.All(r => r.IsEmpty), "a posted click opened the selector");
        overlay.ToggleEffort();                                            // as the owner's click does
        Fits([overlay.ModelChip, overlay.EffortChip, overlay.PermissionsButton, .. overlay.EffortLevels]);
        foreach (var (level, i) in Overlay.Efforts.Select((e, i) => (e, i)))
            Check.True(TextRenderer.MeasureText(level.Label, new Font("Segoe UI", 17, GraphicsUnit.Pixel)).Width <= overlay.EffortLevels[i].Width, level.Label);
        Shot();                                                            // selector open
        var chosen = 0;
        overlay.EffortChosen += _ => chosen++;
        PostClick(overlay, overlay.EffortLevels[4]);
        Check.Equal(0, chosen, "a posted click changed the reasoning level");
        PostClick(overlay, overlay.UsageRing);
        Check.True(overlay.UsageOpen && !overlay.Expanded && overlay.ModelChip.IsEmpty && overlay.EffortLevels.All(r => r.IsEmpty));
        Check.True(overlay.PanelLines.Length == 6 && overlay.PanelFits && overlay.ClientRectangle.Contains(overlay.UsagePanel));
        Check.True(overlay.PanelLines[0].Text.StartsWith("5-hour: 92% used"), overlay.PanelLines[0].Text);
        Shot();                                                            // usage open
        PostClick(overlay, overlay.UsageRing);
        Check.Equal((false, bar, 0), (overlay.UsageOpen, overlay.Height, overlay.PanelLines.Length));
        overlay.SetBusy(true);
        overlay.ShowAutonomy(new(12, 150, TimeSpan.FromSeconds(185)));
        Shot();                                                            // working

        if (Environment.GetEnvironmentVariable("SWOOP_BAR_PNG") is { Length: > 0 } path)
        {
            using var sheet = new Bitmap(shots.Max(s => s.Width) + 20, shots.Sum(s => s.Height + 10) + 10);
            using var g = Graphics.FromImage(sheet);
            g.Clear(Color.FromArgb(120, 124, 132));
            var y = 10;
            foreach (var shot in shots) { g.DrawImageUnscaled(shot, 10, y); y += shot.Height + 10; }
            sheet.Save(path);
        }
        foreach (var shot in shots) shot.Dispose();
    });
}
