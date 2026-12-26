// Drawing, the visible pointer, permission levels and the usage reading. Nothing here touches the desktop or Claude.
using System.Drawing;
using Swoop.Agent;
using Swoop.Claude;
using Swoop.Ui;

namespace Swoop.Tests;

public static class DrawingTests
{
    static readonly ScreenShot Shot = new([1], new Rectangle(0, 0, 2000, 1000), new Size(1000, 500));
    static readonly Observation View = new(1, "T", "app", Shot,
        [new UiElement(1, "button", "Save", null, new Rectangle(100, 100, 120, 40))], [], TimeSpan.Zero);

    [Test]
    public static void ParsesDrawLines()
    {
        static DrawAction D(string line) => ActionParser.Parse(line) as DrawAction ?? throw new Exception("not a draw: " + line);
        Check.Equal(ShapeKind.Circle, D("draw circle 12").Kind);
        var c = D("draw circle 640,300 40 green");
        Check.Equal(40, c.Radius ?? 0);
        Check.Equal("green", c.Color);
        Check.Equal(2, D("draw box 100,100 400, 250").Points.Count);
        Check.Equal(2, D("draw arrow 100,500 -> 12").Points.Count);
        Check.Equal(2, D("draw arrow from 3 to 4 yellow").Points.Count);
        Check.Equal(4, D("draw path 10,10 40,80 90,60 120,90").Points.Count);
        var text = D("draw text 300,200 \"Step 1: click here\" blue");
        Check.Equal("Step 1: click here", text.Text);
        Check.Equal("blue", text.Color);
        Check.True(ActionParser.Parse("erase") is EraseAction);
        Check.True(ActionParser.Parse("erase drawings") is EraseAction);
        foreach (var bad in new[] { "draw a circle around it", "draw circle", "draw arrow 1", "draw box 5,5", "draw text 4,4", "erase the file", "Draw your attention here" })
            Check.True(ActionParser.Parse(bad) is null, "should not parse: " + bad);
    }

    [Test]
    public static void ShapesLandOnTheScreen()
    {
        var ring = Drawing.ToShape(new DrawAction(ShapeKind.Circle, [Target.Id(1)]), View, out _)!;
        Check.True(ring.Points[0].X < 100 && ring.Points[1].X > 220 && ring.Points[0].Y < 100 && ring.Points[1].Y > 140, "ring clears the button");
        var round = Drawing.ToShape(new DrawAction(ShapeKind.Circle, [Target.At(500, 250)], 40), View, out _)!;
        Check.Equal(new Point(920, 420), round.Points[0]);
        var arrow = Drawing.ToShape(new DrawAction(ShapeKind.Arrow, [Target.At(400, 60), Target.Id(1)]), View, out _)!;
        Check.True(arrow.Points[1].X > 220, "arrow stops at the button's edge: " + arrow.Points[1]);
        var label = Drawing.ToShape(new DrawAction(ShapeKind.Text, [Target.Id(1)], null, "here"), View, out _)!;
        Check.True(label.Points[0].Y > 140, "label sits under the button");
        Check.True(Drawing.ToShape(new DrawAction(ShapeKind.Circle, [Target.Id(9)]), View, out var why) is null && why.Contains('9'));
    }

    [Test]
    public static void RendersEveryShape()
    {
        using var bitmap = new Bitmap(400, 300);
        using var g = Graphics.FromImage(bitmap);
        foreach (var kind in Enum.GetValues<ShapeKind>())
        {
            g.Clear(Color.Transparent);
            var shape = new Shape(kind, [new(60, 60), new(200, 160), new(300, 90)], Color.Red, "Label");
            if (kind is not (ShapeKind.Path)) shape = shape with { Points = [new(60, 60), new(200, 160)] };
            Painter.Render(g, shape, 1f, 1f);
            var painted = 0;
            for (var y = 0; y < 300; y += 2)
                for (var x = 0; x < 400; x += 2)
                    if (bitmap.GetPixel(x, y).A > 40) painted++;
            Check.True(painted > 20, $"{kind} painted {painted}");
            Check.True(Painter.Bounds(shape, 1f).Contains(shape.Points[0]));
        }
        using var pointer = Painter.PointerImage(1.5f);
        var inside = pointer.GetPixel((int)((Painter.TipOffset + 6) * 1.5f), (int)((Painter.TipOffset + 7) * 1.5f));
        Check.True(inside.A is > 120 and < 240 && inside.R < 40, $"a see-through black arrow is under its tip: {inside}");
        Check.True(Painter.GlideDuration(new(0, 0), new(4000, 2000)) <= 260 && Painter.GlideDuration(new(0, 0), new(1, 1)) >= 100);
    }

    [Test]
    public static void ClearingIsALocalCommand()
    {
        Check.True(FastPath.TryParse("clear the drawings") is [EraseAction, DoneAction]);
        Check.True(FastPath.TryParse("hey Swoop, erase your marks") is [EraseAction, DoneAction]);
        Check.True(FastPath.TryParse("clear the screen") is [EraseAction, DoneAction]);
        Check.True(FastPath.TryParse("erase everything") is null);
        Check.True(FastPath.TryParse("clear my history") is null);
    }
}

public static class PermissionTests
{
    static Observation With(string button) => new(1, "Mail", "outlook", new ScreenShot([1], new Rectangle(0, 0, 100, 100), new Size(100, 100)),
        [new UiElement(1, "button", button, null, new Rectangle(0, 0, 50, 20))], [], TimeSpan.Zero);

    static bool Asks(PermissionLevel level, string button, string? claude = null)
    {
        var view = With(button);
        var risk = RiskGate.Reason(new ClickAction(Target.Id(1)), view.Element(1), view);
        return Permissions.NeedsYes(level, risk, claude, out _);
    }

    [Test]
    public static void EachLevel()
    {
        Check.True(Asks(PermissionLevel.EveryAction, "Bold"));
        Check.True(Asks(PermissionLevel.Normal, "Send") && !Asks(PermissionLevel.Normal, "Bold"));
        foreach (var serious in new[] { "Delete all", "Buy now", "Uninstall", "Discard", "Shut down", "Transfer", "Empty Recycle Bin" })
            Check.True(Asks(PermissionLevel.AskLess, serious), "ask less still asks: " + serious);
        foreach (var lesser in new[] { "Send", "Submit", "Post", "Publish", "Sign out" })
            Check.True(!Asks(PermissionLevel.AskLess, lesser), "ask less lets through: " + lesser);
        Check.True(Asks(PermissionLevel.AskLess, "OK", "This permanently deletes your photos."));
        Check.True(!Asks(PermissionLevel.ClaudeDecides, "Delete all"));
        Check.True(Asks(PermissionLevel.ClaudeDecides, "Bold", "Are you happy with this?"));
        Check.True(!Asks(PermissionLevel.Never, "Delete all", "Deletes everything."));
    }

    [Test]
    public static void SavedChoiceComesBackAndKeepsOtherSettings()
    {
        var path = Path.Combine(Path.GetTempPath(), $"swoop-perm-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ \"Model\": \"claude-haiku-5-5\", // mine\n \"ConfirmEverything\": true }");
            var settings = Settings.Load(path);
            Check.Equal(PermissionLevel.EveryAction, settings.Permission);
            settings.Permission = PermissionLevel.AskLess;
            settings.SavePermission(path);
            var again = Settings.Load(path);
            Check.Equal(PermissionLevel.AskLess, again.Permission);
            Check.Equal("claude-haiku-5-5", again.Model);
        }
        finally { File.Delete(path); }
    }
}

public static class UsageTests
{
    const string Answer = """{"type":"control_response","response":{"subtype":"success","request_id":"usage","response":{"rate_limits":{"five_hour":{"utilization":12,"resets_at":"2026-12-26T01:40:00+00:00"},"seven_day":{"utilization":95,"resets_at":"2026-12-30T08:00:00+00:00"},"seven_day_opus":null,"other":{"utilization":3}}}}}""";

    [Test]
    public static void ReadsTheLimits()
    {
        var usage = UsageMeter.Parse(Answer) ?? throw new Exception("not parsed");
        Check.Equal(2, usage.Windows.Count);
        Check.Equal(95.0, usage.Weekly!.Percent);
        Check.Equal("Weekly", usage.Tightest!.Name);
        var line = usage.Summary(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        Check.True(line.StartsWith("Week 95% used") && line.Contains("resets") && line.Contains("5h 12%"), line);
        Check.True(UsageMeter.Parse("""{"type":"control_response","response":{"response":{"rate_limits":null}}}""") is null);
        Check.True(UsageMeter.Parse("not json") is null);
    }
}

public static partial class AgentRunnerTests
{
    sealed class Painting(List<string> log) : IPainter
    {
        public readonly List<Shape> Shapes = [];
        public Action? OnGlide;
        public bool HasDrawings => Shapes.Count > 0;
        public Task GlideAsync(Point to, CancellationToken ct)
        {
            log.Add($"glide {to.X},{to.Y}");
            OnGlide?.Invoke();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        public void Pulse(Point at) => log.Add("pulse");
        public void Draw(Shape shape) { Shapes.Add(shape); log.Add("draw " + shape.Kind); }
        public void Erase() { if (Shapes.Count > 0) log.Add("erase"); Shapes.Clear(); }
        public void HidePointer() { }
        public void Dispose() { }
    }

    [Test]
    public static async Task DrawingTouchesNothing()
    {
        var rig = new Rig();
        var painter = new Painting(rig.Input.Calls);
        rig.Runner.Painter = painter;
        rig.Model.Reply("draw circle 1", "draw text 2 \"Name goes here\"", "done Marked.");
        var outcome = await rig.Run("show me where to click");
        Check.True(outcome.Success, outcome.Answer);
        Check.Equal(2, painter.Shapes.Count);
        Check.Equal("draw Circle|draw Text", string.Join('|', rig.Input.Calls));
        Check.Equal(0, rig.Ui.Confirms.Count);
    }

    [Test]
    public static async Task PointerGlidesThereBeforeTheClickAndClearsOldDrawings()
    {
        var rig = new Rig();
        var painter = new Painting(rig.Input.Calls);
        rig.Runner.Painter = painter;
        painter.Shapes.Add(new Shape(ShapeKind.Box, [new(0, 0), new(5, 5)], Color.Red));
        rig.Model.Reply("click 1", "done");
        await rig.Run();
        Check.Equal("glide 150,125|erase|click 150,125 Left 1|pulse", string.Join('|', rig.Input.Calls));
    }

    [Test]
    public static async Task StoppingWhileThePointerTravelsMeansNoClick()
    {
        var rig = new Rig();
        using var stop = new CancellationTokenSource();
        rig.Runner.Painter = new Painting(rig.Input.Calls) { OnGlide = stop.Cancel };
        rig.Model.Reply("click 1", "done");
        var outcome = await rig.Run(ct: stop.Token);
        Check.True(!outcome.Success);
        Check.True(rig.Input.Calls.All(c => !c.StartsWith("click")), string.Join('|', rig.Input.Calls));
    }

    [Test]
    public static async Task PermissionLevelsChangeWhatIsAsked()
    {
        async Task<int> Asked(PermissionLevel level, params string[] reply)
        {
            var rig = new Rig();
            rig.Settings.Permission = level;
            var view = View();
            rig.Observer.Next = _ => view with { Elements = [new UiElement(1, "button", "Delete", null, new Rectangle(100, 100, 100, 50))] };
            rig.Model.Reply(reply);
            await rig.Run();
            Check.True(rig.Input.Calls.Count > 0, $"{level} clicked");
            return rig.Ui.Confirms.Count;
        }
        Check.Equal(1, await Asked(PermissionLevel.Normal, "click 1", "done"));
        Check.Equal(1, await Asked(PermissionLevel.AskLess, "click 1", "done"));
        Check.Equal(0, await Asked(PermissionLevel.ClaudeDecides, "click 1", "done"));
        Check.Equal(1, await Asked(PermissionLevel.ClaudeDecides, "confirm Deletes it.", "click 1", "done"));
        Check.Equal(0, await Asked(PermissionLevel.Never, "confirm Deletes it.", "click 1", "done"));
    }
}

public static class EffortLabelTests
{
    [Test]
    public static void TheBarNamesTheReasoningLevel()
    {
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                var settings = new Settings();
                using var bar = new Overlay(settings, offscreen: true, scale: 1);
                Check.Equal("low reasoning", bar.EffortText);
                settings.Effort = "xhigh";
                Check.Equal("extra high reasoning", bar.EffortText);
            }
            catch (Exception e) { failed = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failed != null) throw failed;
    }
}
