using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Swoop.Agent;
using Swoop.Desktop;

namespace Swoop.Tests;

/// <summary>The pauses of a step, and reading a window too big to be read whole.</summary>
public static class StepSpeedTests
{
    [Test]
    public static async Task AWaitCountsTowardsThePausesThatFollowIt()
    {
        var rig = new Rig();
        await rig.Run("click 1\nwait 500");
        var wait = rig.Screen.Waits.Single();
        Check.Equal(TimeSpan.Zero, wait.Min, "floor served during the wait");
        Check.True(wait.Start <= TimeSpan.FromMilliseconds(210), $"still waits {wait.Start.TotalMilliseconds} ms for a change");
    }

    [Test]
    public static async Task OnlyAClickThatMayRightlyShowNothingIsGivenUpOnSooner()
    {
        async Task<double> Start(string reply)
        {
            var rig = new Rig();
            await rig.Run(reply);
            return rig.Screen.Waits.Single().Start.TotalMilliseconds;
        }
        Check.True(await Start("click 1") > 600, "a button");
        Check.True(await Start("click 2") is > 0 and <= 450, "a text field");
        Check.True(await Start("click 3") is > 0 and <= 450, "the tab already selected");
        Check.True(await Start("click 4") > 600, "another tab");
        Check.True(await Start("dclick 2") > 600, "a double click");
        Check.True(await Start("key enter") > 600, "Enter");
        Check.True(await Start("click 200,62") > 600, "a point, even over a field");
    }

    [Test]
    public static void AWalkFindsWhatTheOneQueryFinds()
    {
        using var window = new Window(f =>
        {
            var panel = new Panel { Bounds = new(10, 10, 500, 120) };
            panel.Controls.Add(new Button { Text = "Inside", Bounds = new(10, 10, 120, 30) });
            panel.Controls.Add(new TextBox { Text = "hello", AccessibleName = "Subject", Bounds = new(10, 60, 200, 30) });
            f.Controls.Add(panel);
            f.Controls.Add(new CheckBox { Text = "Remember", Checked = true, Bounds = new(20, 150, 160, 30) });
            f.Controls.Add(new Button { Text = "Hidden one", Visible = false, Bounds = new(300, 150, 100, 30) });
        });
        static string Listed(List<UiTree.Raw> raw) =>
            string.Join("; ", raw.Select(r => $"{r.Type} {r.Name} {r.Value} {r.Bounds}").Order());
        var whole = UiTree.QueryWhole(window.Handle);
        Check.True(whole.Any(r => r.Name == "Inside"), "nothing to compare");
        Check.Equal(Listed(whole), Listed(UiTree.WalkWhole(window.Handle, TimeSpan.FromSeconds(10))));
        Check.Equal(0, UiTree.WalkWhole(window.Handle, TimeSpan.Zero).Count);
    }

    [Test]
    public static void AWindowTooBigForTheBudgetStillListsSomething()
    {
        using var window = new Window(f =>
        {
            for (int i = 0; i < 600; i++)
                f.Controls.Add(new Button { Text = $"Button {i}", Bounds = new(5 + i % 20 * 45, 5 + i / 20 * 18, 44, 17) });
        });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var found = new UiTree(wake: false).Read(window.Handle, window.Bounds, 120, TimeSpan.FromMilliseconds(350));
        var took = watch.ElapsedMilliseconds;
        Console.WriteLine($"uitree: 600 buttons, budget 350 ms: {found.Count} elements in {took} ms");
        Check.True(found.Count > 0, "nothing listed");
        Check.True(took < 700, $"took {took} ms");
    }

    // ---- fakes ----

    static readonly Rectangle Monitor = new(0, 0, 2000, 1000);

    sealed class Rig : IModel, IObserver, IInput, IApps, IAgentUi
    {
        public readonly Settling Screen = new();
        readonly Queue<string> _replies = new();

        public async Task Run(string reply)
        {
            _replies.Enqueue(reply);
            _replies.Enqueue("done ok");
            var runner = new AgentRunner(this, this, Screen, this, this, this, new Settings { Permission = PermissionLevel.Never })
            {
                Memory = null, Meter = null, Tokens = null,
            };
            var outcome = await runner.RunAsync("do it", default);
            Check.True(outcome.Success, outcome.Answer);
        }

        public Observation Observe(ObserveOptions? options = null) => new(100, "Test", "app",
            new ScreenShot([1], Monitor, new Size(1000, 500)),
            [new UiElement(1, "button", "Alpha", null, new Rectangle(100, 100, 100, 50)),
             new UiElement(2, "edit", "Field", null, new Rectangle(300, 100, 200, 50)),
             new UiElement(3, "tab", "Here", "selected", new Rectangle(600, 100, 100, 50)),
             new UiElement(4, "tab", "There", null, new Rectangle(700, 100, 100, 50))],
            [new WindowInfo(100, "Test", "app", true, false)], TimeSpan.Zero);

        public Task<TurnResult> SendAsync(UserTurn turn, Action<string> onLine, CancellationToken ct)
        {
            var reply = _replies.Dequeue();
            foreach (var line in reply.Split('\n')) onLine(line);
            return Task.FromResult(new TurnResult(reply, new TurnStats(default, default, 0, 0, 0, 0)));
        }
        public Task WarmAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Reset() { }
        public int Turns => 0;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Point CursorPosition => new(500, 500);
        public void Move(Point screen) { }
        public void Click(Point screen, MouseButton button, int count) { }
        public void Drag(Point from, Point to) { }
        public void Scroll(Point at, ScrollDirection direction, int notches) { }
        public void TypeText(string text, CancellationToken ct) { }
        public void Key(string combo) { }

        public IReadOnlyList<WindowInfo> Windows() => [new(100, "Test", "app", true, false)];
        public nint ForegroundWindow => 100;
        public bool Open(string name, out string result) { result = ""; return false; }
        public bool Focus(string titleOrApp, out string result) { result = ""; return false; }

        public void Status(string text) { }
        public void Say(string text) { }
        public void Log(string line) { }
        public Task<bool> ConfirmAsync(string what, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> AskAsync(string question, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    sealed class Settling : IScreen, ISettle
    {
        public readonly List<(TimeSpan Min, TimeSpan Start)> Waits = [];
        public ScreenShot Capture(nint window, int maxEdge, int jpegQuality) => throw new NotSupportedException();
        public Rectangle MonitorBounds(nint window) => Monitor;
        public object Mark(nint window, object? since) => new();
        public Task WaitForStableAsync(nint window, TimeSpan min, TimeSpan max, CancellationToken ct)
        {
            Waits.Add((min, TimeSpan.Zero));
            return Task.CompletedTask;
        }
        public Task WaitAsync(object mark, TimeSpan min, TimeSpan max, TimeSpan start, Point? pointer, CancellationToken ct)
        {
            Waits.Add((min, start));
            return Task.CompletedTask;
        }
    }

    /// <summary>A window of our own that is never seen and never takes the focus.</summary>
    sealed class Window : IDisposable
    {
        readonly Form _form;
        readonly Thread _thread;
        public readonly nint Handle;
        public readonly Rectangle Bounds;

        public Window(Action<Form> fill)
        {
            SetProcessDpiAwarenessContext(-4);
            Form? form = null;
            nint handle = 0;
            var bounds = Rectangle.Empty;
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                form = new Unseen
                {
                    StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(0, 0, 940, 600), Opacity = 0,
                    ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, Text = "swoop-step-test",
                };
                fill(form);
                form.Shown += (_, _) => { handle = form.Handle; bounds = form.Bounds; ready.Set(); };
                Application.Run(form);
            }) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            Check.True(ready.Wait(10000), "no test window");
            (_form, Handle, Bounds) = (form!, handle, bounds);
        }

        public void Dispose()
        {
            _form.BeginInvoke(_form.Close);
            _thread.Join(5000);
        }

        sealed class Unseen : Form
        {
            protected override bool ShowWithoutActivation => true;
            protected override CreateParams CreateParams
            {
                get
                {
                    var p = base.CreateParams;
                    p.ExStyle |= 0x08000000 | 0x80 | 0x20 | 0x80000;   // no activate, tool window, click-through, layered
                    return p;
                }
            }
        }

        [DllImport("user32")] static extern bool SetProcessDpiAwarenessContext(nint context);
    }
}
