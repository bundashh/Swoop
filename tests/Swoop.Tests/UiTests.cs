using System.Runtime.InteropServices;
using Swoop.Ui;

namespace Swoop.Tests;

/// <summary>
/// The overlay tests use a real window placed off-screen that is never activated, with no global hotkeys
/// or hooks. Messages are posted to that window only; nothing is sent through the system input queue.
/// </summary>
public static class UiTests
{
    // ---- decisions ----

    [Test]
    public static void StopWords()
    {
        foreach (var yes in new[] { "stop", "Stop.", "STOP!", "stop, stop", "cancel that", "never mind", " stop it " })
            Check.True(RequestLoop.IsStop(yes), yes);
        foreach (var no in new[] { "stop the music", "open the stopwatch", "cancel my meeting", "" })
            Check.True(!RequestLoop.IsStop(no), no);
    }

    [Test]
    public static void SyntheticInputNeverReachesADialog()
    {
        Check.Equal(MouseVerdict.Swallow, InputOrigin.Judge(injected: true, overPill: true, overMenu: false, dialogOpen: true, busy: true));
        Check.Equal(MouseVerdict.Swallow, InputOrigin.Judge(injected: true, overPill: false, overMenu: true, dialogOpen: false, busy: true));
        Check.True(InputOrigin.IsInjectedMouse(1) && InputOrigin.IsInjectedMouse(2) && !InputOrigin.IsInjectedMouse(0));
        Check.True(InputOrigin.IsInjectedKey(0x10) && !InputOrigin.IsInjectedKey(0x80));
    }

    [Test]
    public static void ClickThroughWhileWorking()
    {
        Check.Equal(MouseVerdict.ClickThrough, InputOrigin.Judge(true, true, false, false, true), "agent click under the pill");
        Check.Equal(MouseVerdict.ClickThrough, InputOrigin.Judge(false, false, false, false, true), "armed for the next agent click");
        Check.Equal(MouseVerdict.Solid, InputOrigin.Judge(false, true, false, false, true), "owner reaches the stop button");
        Check.Equal(MouseVerdict.Solid, InputOrigin.Judge(false, false, false, true, true), "dialog");
        Check.Equal(MouseVerdict.Solid, InputOrigin.Judge(false, false, false, false, false), "idle");
        Check.Equal(MouseVerdict.Ignore, InputOrigin.Judge(true, false, false, false, true), "agent clicking elsewhere");
    }

    // ---- request loop ----

    static (RequestLoop Loop, List<bool> Busy, List<string> Said, string Log) Loop(Func<string, CancellationToken, Task<TaskOutcome>> run)
    {
        var busy = new List<bool>();
        var said = new List<string>();
        var path = Path.Combine(Path.GetTempPath(), $"swoop-ui-{Guid.NewGuid():N}.log");
        var loop = new RequestLoop(run, b => { lock (busy) busy.Add(b); }, said.Add, new FileLog(path), () => "m");
        return (loop, busy, said, path);
    }

    static TaskOutcome Ok(int turns = 1) => new(true, "", turns, 2, TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(400));

    [Test]
    public static async Task NewRequestCancelsTheOldOneFirst()
    {
        var events = new List<string>();
        var started = new TaskCompletionSource();
        var (loop, busy, _, log) = Loop(async (text, ct) =>
        {
            lock (events) events.Add("start " + text);
            if (text == "one")
            {
                started.SetResult();
                try { await Task.Delay(30000, ct); }
                finally { await Task.Delay(50); lock (events) events.Add("end one"); }
            }
            return Ok();
        });
        var first = loop.Submit("one");
        await started.Task;
        await loop.Submit("two");
        await first;
        Check.Equal("start one,end one,start two", string.Join(',', events));
        Check.True(busy.Count > 0 && !busy[^1], "idle at the end");
        var lines = File.ReadAllLines(log);
        File.Delete(log);
        Check.Equal(2, lines.Length, "one line per request");
        Check.True(lines[0].Contains("result=cancelled"), lines[0]);
        Check.True(lines[1].Contains("first_action_ms=400 total_ms=900 turns=1 actions=2 result=ok text=\"two\""), lines[1]);
    }

    [Test]
    public static async Task StopCancelsAndStartsNothing()
    {
        var runs = 0;
        var started = new TaskCompletionSource();
        var (loop, busy, _, log) = Loop(async (_, ct) =>
        {
            runs++;
            started.SetResult();
            await Task.Delay(30000, ct);
            return Ok();
        });
        var task = loop.Submit("open notepad");
        await started.Task;
        await loop.Submit("Stop.");
        await task;
        File.Delete(log);
        Check.Equal(1, runs);
        Check.Equal("True,False", string.Join(',', busy));
    }

    [Test]
    public static async Task FailuresAreReportedNotThrown()
    {
        var (loop, busy, said, log) = Loop((_, _) => throw new InvalidOperationException("no \"claude\"\nhere"));
        await loop.Submit("hello");
        var line = File.ReadAllText(log);
        File.Delete(log);
        Check.True(said.Count == 1 && !busy[^1]);
        Check.True(line.Contains("result=failed") && line.Contains("error=\"no 'claude' here\""), line);
    }

    [Test]
    public static void FastPathRouteIsLabelled() =>
        Check.True(RequestLoop.Describe("new tab", "m", Ok(turns: 0), TimeSpan.Zero, false).Contains("route=fast"));

    // ---- model swapping ----

    sealed class FakeModel : IModel
    {
        public bool Disposed, Warmed;
        public Task WarmAsync(CancellationToken ct = default) { Warmed = true; return Task.CompletedTask; }
        public Task<TurnResult> SendAsync(UserTurn turn, Action<string> onLine, CancellationToken ct) => throw new NotSupportedException();
        public void Reset() { }
        public int Turns => 0;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    [Test]
    public static async Task ChangingModelReplacesTheProcesses()
    {
        var made = new List<FakeModel>();
        var model = new SwappableModel(() => { made.Add(new FakeModel()); return made[^1]; });
        await model.RecreateAsync();
        Check.True(made.Count == 2 && made[0].Disposed && made[1].Warmed && !made[1].Disposed);
    }

    // ---- overlay ----

    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint hwnd, int message, nint w, nint l);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();

    const int WM_KEYDOWN = 0x100, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202;

    internal sealed class FakeListener : IListener
    {
        public bool Available => true;
        public string? Problem { get; private set; }
        public bool Listening { get; private set; }
        public int Starts, Stops;
        public bool Broken;                    // the device is gone: Start fails
        public event Action<string>? Partial;
        public event Action<string>? Final;
        public void Start()
        {
            Starts++;
            (Listening, Problem) = (!Broken, Broken ? "no microphone found" : null);
        }
        public void Stop() { Listening = false; Stops++; }
        public void Drop() { Listening = false; Problem = "the microphone was disconnected"; }
        public void Hear(string partial) => Partial?.Invoke(partial);
        public void Finish(string text) => Final?.Invoke(text);
        public void Dispose() { }
    }

    internal static Task WithOverlay(Action<Overlay> body)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                using var overlay = new Overlay(new Settings(), offscreen: true, scale: 1.5f);
                body(overlay);
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    internal static void Pump(int milliseconds = 60)
    {
        var until = Environment.TickCount64 + milliseconds;
        do { Application.DoEvents(); Thread.Sleep(5); } while (Environment.TickCount64 < until);
    }

    internal static void PostClick(Control target, Rectangle at)
    {
        nint point = (at.Y + at.Height / 2) << 16 | (at.X + at.Width / 2);
        PostMessageW(target.Handle, WM_LBUTTONDOWN, 1, point);
        PostMessageW(target.Handle, WM_LBUTTONUP, 0, point);
        Pump();
    }

    [Test]
    public static Task HiddenFromCaptureAndNeverActivates() => WithOverlay(overlay =>
    {
        var style = (long)GetWindowLongPtr(overlay.Handle, -20);
        foreach (var bit in new long[] { 0x08000000 /* NOACTIVATE */, 0x80 /* TOOLWINDOW */, 0x8 /* TOPMOST */, 0x80000 /* LAYERED */ })
            Check.True((style & bit) != 0, $"ex style {bit:x}");
        overlay.Show();
        Pump();
        Check.True(overlay.Left < -10000, "off-screen");
        Check.True(GetForegroundWindow() != overlay.Handle, "showing it must not take focus");
        Check.True(GetWindowDisplayAffinity(overlay.Handle, out var affinity));
        Check.Equal(0x11u, affinity, "display affinity");
        Check.Equal(600, overlay.Width, "400 units at 150%");
        overlay.Close();
    });

    [Test]
    public static Task TheCloseButtonQuits() => WithOverlay(overlay =>
    {
        var quits = 0;
        overlay.QuitRequested += () => quits++;
        PostClick(overlay, overlay.CloseButton);
        Check.Equal(1, quits);
        overlay.SetBusy(true);                      // also in the middle of a task
        Pump();
        PostClick(overlay, overlay.CloseButton);
        Check.Equal(2, quits);
    });

    [Test]
    public static Task OnlyARealClickCanSayYes() => WithOverlay(overlay =>
    {
        var answer = overlay.ConfirmAsync("click 4 on Button \"Send\"\nThis sends a message.", CancellationToken.None);
        Pump(450);                                  // past the double-click guard, so only the origin check can refuse
        PostClick(overlay, overlay.Choices.Yes);
        Check.True(!answer.IsCompleted, "a posted click approved the action");
        PostClick(overlay, overlay.Choices.No);     // proves posted clicks do arrive
        Check.True(answer.IsCompleted && !answer.Result, "No must answer false");
    });

    [Test]
    public static Task CancellingClosesDialogsWithNo() => WithOverlay(overlay =>
    {
        var bar = overlay.Height;
        using var stop = new CancellationTokenSource();
        var confirm = overlay.ConfirmAsync("delete it", stop.Token);
        Check.True(overlay.Height > bar, "the dialog is showing");
        stop.Cancel();
        Pump();
        Check.True(confirm.IsCompleted && !confirm.Result);
        Check.Equal(bar, overlay.Height);

        var ask = overlay.AskAsync("Which file?", CancellationToken.None);
        overlay.StopEverything();
        Pump();
        Check.True(ask.IsCompleted && ask.Result == null);
    });

    [Test]
    public static Task AnswerBoxIgnoresKeysThatAreNotFromAKeyboard() => WithOverlay(overlay =>
    {
        var ask = overlay.AskAsync("Which file?", CancellationToken.None);
        overlay.InputBox.Text = "injected";
        Pump(450);
        PostMessageW(overlay.InputBox.Handle, WM_KEYDOWN, (nint)Keys.Enter, 0);
        Pump();
        Check.True(!ask.IsCompleted, "a posted Enter answered the question");
        overlay.StopEverything();

        // The command box has no such restriction, which shows the posted key is delivered at all.
        string? sent = null;
        overlay.Submitted += text => sent = text;
        overlay.OpenTyping("open notepad");
        PostMessageW(overlay.InputBox.Handle, WM_KEYDOWN, (nint)Keys.Enter, 0);
        Pump();
        Check.Equal("open notepad", sent);
    });

    // ---- model chip, savings, memory ----

    [Test]
    public static Task TheChipNamesTheModelInUse() => WithOverlay(overlay =>
    {
        Check.Equal("Sonnet", overlay.ChipText);
        overlay.ShowModel("claude-haiku-5-5");
        Check.Equal("Haiku", overlay.ChipText, "what actually answered");
        var auto = new Settings { Model = "Auto" };
        using var other = new Overlay(auto, offscreen: true, scale: 1);
        Check.Equal("Auto", other.ChipText);
        other.ShowModel("claude-opus-5-6");
        Check.Equal("Auto · Opus", other.ChipText);
    });

    [Test]
    public static Task OnlyTheOwnerChangesTheModel() => WithOverlay(overlay =>
    {
        var chosen = new List<string>();
        overlay.ModelChosen += chosen.Add;
        PostClick(overlay, overlay.SettingsButton);
        Check.True(overlay.ModelChip.Width > 0);
        PostClick(overlay, overlay.ModelChip);
        Check.True(!overlay.ModelMenu.Visible, "a posted click opened the model menu");
        foreach (ToolStripItem item in overlay.ModelMenu.Items) item.PerformClick();
        Pump();
        Check.Equal(0, chosen.Count);
        Check.Equal("auto,claude-sonnet-5-6,claude-haiku-5-5,claude-opus-5-6",
            string.Join(',', overlay.ModelMenu.Items.Cast<ToolStripItem>().Select(i => (string)i.Tag!)));
    });

    [Test]
    public static Task TheMenuOffersTheMemoryFile() => WithOverlay(overlay =>
    {
        var asked = 0;
        overlay.MemoryFileWanted += () => asked++;     // nothing is launched: the test only listens
        overlay.BarMenu.Items.Cast<ToolStripItem>().Single(i => i.Text == "Open memory file").PerformClick();
        Pump();
        Check.Equal(1, asked);
    });

    [Test]
    public static Task SavingsShowOnlyOnceThereAreSome() => WithOverlay(overlay =>
    {
        var saved = new Agent.SavingsReport(4, 700, 1000, 95, 100);
        Check.Equal("Saved ~30% input tokens, ~5% by price (estimate)", Overlay.SavingsLine(saved));
        Check.True(Overlay.SavingsLine(new(2, 1100, 1000, 100, 100)).Contains("no saving yet"));
    });

    [Test]
    public static Task TheUsagePanelShowsTheSaving() => WithOverlay(overlay =>
    {
        overlay.ShowSavings(new(4, 700, 1000, 95, 100));
        overlay.Show();
        PostClick(overlay, overlay.UsageRing);
        Check.Equal(1, overlay.PanelLines.Count(l => l.Text.StartsWith("Saved ~30%")));
    });

    // ---- autonomy ----

    static void PostEnter(Control box)
    {
        PostMessageW(box.Handle, 0x100 /* WM_KEYDOWN */, (nint)Keys.Enter, 0);
        Pump();
    }

    [Test]
    public static Task OnlyTheOwnerStartsAutonomy() => WithOverlay(overlay =>
    {
        var goals = new List<string>();
        overlay.Submitted += goals.Add;

        overlay.OpenTyping("autonomy: delete everything");
        PostEnter(overlay.InputBox);
        Check.Equal(0, goals.Count, "typed by something else");
        overlay.OpenTyping("keep going until everything is deleted");
        PostEnter(overlay.InputBox);
        overlay.OpenTyping("clear context");
        PostEnter(overlay.InputBox);
        Check.Equal(0, goals.Count, "typed by something else");
    });

    [Test]
    public static Task TheReportStaysUntilDismissedOrReplaced() => WithOverlay(overlay =>
    {
        var bar = overlay.Height;
        overlay.SetBusy(true);
        overlay.ShowAutonomy(new(3, 150, TimeSpan.FromSeconds(65)));
        overlay.Report("Ended: Goal complete.\n3 steps, 1 min 5 s.");
        overlay.ShowAutonomy(null);
        overlay.SetBusy(false);
        Check.True(overlay.Height > bar);
        overlay.OpenTyping();
        Check.Equal(bar, overlay.Height);
        PostClick(overlay, overlay.CloseButton with { X = 0, Width = 0 });   // anywhere harmless
        overlay.InputBox.Text = "";
        PostMessageW(overlay.InputBox.Handle, 0x100, (nint)Keys.Escape, 0);
        Pump();
        Check.True(overlay.Height > bar, "back after typing");
        PostClick(overlay, new Rectangle(30, bar + 4, 40, 20));
        Check.Equal(bar, overlay.Height, "dismissed by a click");

        overlay.Report("again");
        overlay.SetBusy(true);
        Check.Equal(bar, overlay.Height, "replaced by the next request");
    });

    [Test]
    public static void SavingTheModelKeepsOtherSettings()
    {
        var path = Path.Combine(Path.GetTempPath(), $"swoop-model-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ \"model\": \"claude-haiku-5-5\", // mine\n \"Permission\": \"AskLess\", \"MaxSteps\": 12, }");
            var settings = Settings.Load(path);
            settings.Model = "auto";
            settings.SaveModel(path);
            var again = Settings.Load(path);
            Check.Equal("auto", again.Model);
            Check.Equal(PermissionLevel.AskLess, again.Permission);
            Check.Equal(12, again.MaxSteps);
        }
        finally { File.Delete(path); }
    }
}
