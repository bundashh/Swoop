using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Swoop.Desktop;
using Event = Swoop.Desktop.InputDriver.InputEvent;

namespace Swoop.Tests;

/// <summary>
/// Clicking without the owner's cursor. No mouse or keyboard input is sent: the driver gets a sink, and the only real
/// UI Automation calls are on a window of our own, off every screen, that does not take focus.
/// </summary>
public static class PointerTests
{
    const int Button = 50000, CheckBox = 50002, Edit = 50004, ListItem = 50007, Radio = 50013, Text = 50020,
        Group = 50026, Pane = 50033, Image = 50006;
    static readonly Point Here = new(50, 50);

    sealed class Fake(int type) : IElement
    {
        public int Type => type;
        public Rectangle Bounds { get; set; } = new(0, 0, 100, 100);
        public bool Enabled { get; set; } = true;
        public bool InPopup { get; set; }
        public IElement? Parent { get; set; }
        public bool CanInvoke { get; set; }
        public Action OnInvoke = () => { };
        public readonly List<string> Calls = [];
        public void Invoke() { Calls.Add("invoke"); OnInvoke(); }
        public int? Toggled { get; set; }
        public bool Sticks;
        public void Toggle() { Calls.Add("toggle"); if (!Sticks) Toggled = 1 - Toggled; }
        public bool? Selected { get; set; }
        public void Select() { Calls.Add("select"); Selected = true; }
        public int? Expanded { get; set; }
        public void Expand(bool open) { Calls.Add(open ? "expand" : "collapse"); Expanded = open ? 1 : 0; }
        public string? Value { get; set; }
        public bool Focused { get; set; }
        public void Focus() { Calls.Add("focus"); Focused = true; }
        public (double Percent, double View)? Scroller;
        public (double Percent, double View)? Scrolled(bool vertical) => Scroller;
        public void ScrollTo(bool vertical, double percent) { Calls.Add($"scroll {percent:0}"); Scroller = (percent, Scroller!.Value.View); }
        public void Dispose() { }
    }

    static Pointerless Over(IElement? element) => new(_ => element, () => 1) { LookMs = 2000, ActMs = 300, EffectMs = 100 };

    static string Unsure(Action act)
    {
        try { act(); }
        catch (InvalidOperationException e) { return e.Message; }
        return "";
    }

    [Test] public static void OnlyWhatTheClickWouldHaveDoneIsDoneByPattern()
    {
        (string, Fake, string)[] cases =
        [
            ("button", new(Button) { CanInvoke = true }, "invoke"),
            ("disabled button", new(Button) { CanInvoke = true, Enabled = false }, ""),
            ("button elsewhere", new(Button) { CanInvoke = true, Bounds = new(200, 200, 10, 10) }, ""),
            ("checkbox", new(CheckBox) { Toggled = 0 }, "toggle"),
            ("radio", new(Radio) { Selected = false }, "select"),
            ("radio already on", new(Radio) { Selected = true, CanInvoke = true }, ""),
            ("list item", new(ListItem) { Selected = false, CanInvoke = true }, "select,focus"),
            ("list item in a drop-down", new(ListItem) { Selected = false, InPopup = true }, ""),
            ("list item with only invoke", new(ListItem) { CanInvoke = true }, ""),
            ("empty field", new(Edit) { Value = "" }, "focus"),
            ("filled field", new(Edit) { Value = "abc" }, ""),
            ("password or read-only field", new(Edit), ""),
            ("canvas", new(Pane) { CanInvoke = true }, ""),
            ("picture", new(Image) { CanInvoke = true, Bounds = new(0, 0, 900, 600) }, ""),
            ("large clickable block", new(Group) { CanInvoke = true, Bounds = new(0, 0, 900, 600) }, ""),
            ("small clickable block", new(Group) { CanInvoke = true, Bounds = new(0, 0, 80, 60) }, "invoke"),
        ];
        var wrong = new List<string>();
        foreach (var (name, element, expected) in cases)
        {
            bool done = Over(element).Click(Here);
            var did = string.Join(",", element.Calls);
            if (did != expected || done != (expected != "")) wrong.Add($"{name}: '{did}' {done}");
        }
        Check.Equal("", string.Join("; ", wrong));
    }

    [Test] public static void WordsPassTheClickToTheirControlButContainersDoNot()
    {
        var button = new Fake(Button) { CanInvoke = true };
        Check.True(Over(new Fake(Text) { Parent = button }).Click(Here));
        Check.Equal("invoke", string.Join(",", button.Calls));

        var around = new Fake(Button) { CanInvoke = true };
        Check.True(!Over(new Fake(Pane) { Parent = around }).Click(Here));
        Check.Equal(0, around.Calls.Count);
    }

    [Test] public static void APatternWithNoEffectIsAFailureAndOnlyTheNextTryUsesTheMouse()
    {
        var box = new Fake(CheckBox) { Toggled = 0, Sticks = true };
        var pointer = Over(box);
        Check.True(Unsure(() => pointer.Click(Here)).Contains("no effect"));
        Check.True(!pointer.Click(Here), "second try should be left to the mouse");
        Check.Equal("toggle", string.Join(",", box.Calls));

        var broken = new Fake(Button) { CanInvoke = true, OnInvoke = () => throw new COMException("nope") };
        Check.True(Unsure(() => Over(broken).Click(Here)).Contains("may or may not"));
    }

    [Test] public static void AnInvokeThatDoesNotReturnIsNotWaitedForForever()
    {
        using var release = new ManualResetEventSlim();
        var button = new Fake(Button) { CanInvoke = true, OnInvoke = () => release.Wait(5000) };
        var watch = Stopwatch.StartNew();
        Check.True(Unsure(() => Over(button).Click(Here)).Contains("did not answer"));
        Check.True(watch.ElapsedMilliseconds < 4000, $"took {watch.ElapsedMilliseconds} ms");

        // A dialog coming to the front is the answer.
        int looks = 0;
        var opening = new Pointerless(_ => button, () => looks++) { LookMs = 100, ActMs = 100 };
        Check.True(opening.Click(Here));
        release.Set();
    }

    [Test] public static void ALookThatComesTooLateNeverActs()
    {
        var button = new Fake(Button) { CanInvoke = true };
        using var release = new ManualResetEventSlim();
        using var looked = new ManualResetEventSlim();
        var pointer = new Pointerless(_ => { release.Wait(5000); looked.Set(); return button; }, () => 1) { LookMs = 50 };
        Check.True(!pointer.Click(Here));
        release.Set();
        Check.True(looked.Wait(5000));
        Thread.Sleep(100);
        Check.Equal(0, button.Calls.Count);
    }

    [Test] public static void ScrollingMovesByTheNotchOrIsLeftToTheWheel()
    {
        var list = new Fake(Pane) { Scroller = (0, 20) };
        Check.True(Over(new Fake(Text) { Parent = list }).Scroll(Here, ScrollDirection.Down, 2));
        Check.Equal("scroll 8", string.Join(",", list.Calls));

        Check.True(!Over(new Fake(Pane) { Scroller = (0, 20) }).Scroll(Here, ScrollDirection.Up, 2), "at the top");
        Check.True(!Over(new Fake(Image) { Parent = new Fake(Pane) { Scroller = (0, 20) } }).Scroll(Here, ScrollDirection.Down, 2), "a map zooms");
        Check.True(!Over(new Fake(Pane)).Scroll(Here, ScrollDirection.Down, 2), "nothing scrolls");
    }

    // ---- the driver ----

    sealed class Patterns(bool done) : IPointerless
    {
        public int Asked;
        public bool Click(Point at) { Asked++; return done; }
        public bool Scroll(Point at, ScrollDirection direction, int notches) { Asked++; return done; }
    }

    [Test] public static void TheCursorIsNotTouchedWhenAPatternDidIt()
    {
        var sent = new List<Event>();
        var driver = new InputDriver(e => { sent.AddRange(e); return e.Length; }, new Patterns(true), () => new Point(7, 7));
        driver.Click(Here);
        driver.Scroll(Here, ScrollDirection.Down, 3);
        Check.Equal(0, sent.Count);
    }

    [Test] public static void RealClicksPutTheCursorBackUnlessTheOwnerMovedIt()
    {
        SetProcessDpiAwarenessContext(-4);
        // The sink plays Windows: moves move the cursor, whose home is (10, 10) on the primary screen.
        var sent = new List<Event>();
        var cursor = new Point(10, 10);
        bool owner = false;
        var desk = SystemInformation.VirtualScreen;
        var driver = new InputDriver(e =>
        {
            sent.AddRange(e);
            foreach (var m in e.Where(x => x.Type == 0).Select(x => x.Data.Mouse))
                if ((m.Flags & 1) != 0) cursor = new(desk.X + (int)((long)m.Dx * desk.Width >> 16), desk.Y + (int)((long)m.Dy * desk.Height >> 16));
                else if (owner) cursor = new(0, 0);
            return e.Length;
        }, new Patterns(false), () => cursor);

        foreach (var act in new Action[]
        {
            () => driver.Click(Here), () => driver.Click(Here, MouseButton.Right), () => driver.Scroll(Here, ScrollDirection.Down, 2),
            () => driver.Drag(Here, new Point(90, 90)),
        })
        {
            sent.Clear();
            act();
            Check.Equal(new Point(10, 10), cursor, "not put back");
            Check.True(sent.Count > 2);
        }

        owner = true;
        driver.Click(Here);
        Check.Equal(new Point(0, 0), cursor, "the owner's move was undone");
    }

    [Test] public static void RightAndDoubleClicksNeverAskForAPatternAndHoverStays()
    {
        var patterns = new Patterns(true);
        var sent = new List<Event>();
        var driver = new InputDriver(e => { sent.AddRange(e); return e.Length; }, patterns, null);
        driver.Click(Here, MouseButton.Right);
        driver.Click(Here, MouseButton.Middle);
        driver.Click(Here, MouseButton.Left, 2);
        Check.Equal(0, patterns.Asked);
        sent.Clear();
        driver.Move(Here);
        Check.Equal(1, sent.Count);
    }

    sealed class Failing : IPointerless
    {
        public bool Click(Point at) => throw new InvalidOperationException("maybe");
        public bool Scroll(Point at, ScrollDirection direction, int notches) => throw new InvalidOperationException("maybe");
    }

    [Test] public static void AFailedPatternIsNeverFollowedByARealClick()
    {
        var sent = new List<Event>();
        var driver = new InputDriver(e => { sent.AddRange(e); return e.Length; }, new Failing(), () => Here);
        Check.Equal("maybe", Unsure(() => driver.Click(Here)));
        Check.Equal("maybe", Unsure(() => driver.Scroll(Here, ScrollDirection.Down, 1)));
        Check.Equal(0, sent.Count);
    }

    [Test] public static void TheAdministratorRefusalComesBeforeAnyPattern()
    {
        var patterns = new Patterns(true);
        var driver = new InputDriver(e => e.Length, _ => "Task Manager");   // the public test constructor has no patterns
        Check.True(Unsure(() => driver.Click(Here)).Contains("administrator"));
        Check.Equal(0, patterns.Asked);
    }

    // ---- real UI Automation on our own window ----

    [DllImport("user32")] static extern bool SetProcessDpiAwarenessContext(nint value);

    sealed class Hidden : Form
    {
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x00000080;   // no activate, tool window
                return p;
            }
        }
    }

    [Test] public static void PatternsWorkOnRealControls()
    {
        SetProcessDpiAwarenessContext(-4);
        int clicks = 0;
        var button = new Button { Text = "Go", Bounds = new(20, 20, 120, 40) };
        var box = new CheckBox { Text = "Remember", Bounds = new(20, 80, 160, 30) };
        var radio = new RadioButton { Text = "Second", Bounds = new(20, 120, 160, 30), AutoCheck = true };
        var list = new ListBox { Bounds = new(220, 20, 160, 100) };
        for (int i = 0; i < 60; i++) list.Items.Add("row " + i);
        button.Click += (_, _) => clicks++;

        Form? form = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            form = new Hidden
            {
                StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None,
                Location = new Point(-30000, -30000), Size = new Size(420, 200),
            };
            form.Controls.AddRange([button, box, radio, list]);
            form.Shown += (_, _) => ready.Set();
            Application.Run(form);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Check.True(ready.Wait(5000), "test window did not show");
        try
        {
            T Ui<T>(Func<T> get) => (T)form!.Invoke(get)!;
            Point Middle(Control c) => Ui(() => c.PointToScreen(new Point(c.Width / 2, c.Height / 2)));
            // The hit test is real; only the rule that the window must be the front one is left out.
            Pointerless On() => new(at => UiaElement.Hit(at, inPopup: false), () => 1) { LookMs = 3000, ActMs = 3000 };

            Check.True(On().Click(Middle(button)), "button");
            var until = Stopwatch.StartNew();
            while (Ui(() => clicks) == 0 && until.ElapsedMilliseconds < 2000) Thread.Sleep(20);
            Check.Equal(1, Ui(() => clicks), "button clicks");

            Check.True(On().Click(Middle(box)), "checkbox");
            Check.True(Ui(() => box.Checked), "not ticked");

            Check.True(On().Click(Middle(radio)), "radio");
            Check.True(Ui(() => radio.Checked), "not selected");

            var row = Ui(() => list.PointToScreen(new Point(30, list.GetItemRectangle(2).Top + 5)));
            Check.True(On().Click(row), "list item");
            Check.Equal(2, Ui(() => list.SelectedIndex), "selected row");

            Check.True(On().Scroll(row, ScrollDirection.Down, 3), "list scroll");
            Check.True(Ui(() => list.TopIndex) > 0, "did not scroll");
        }
        finally
        {
            form!.BeginInvoke(form.Close);
            thread.Join(5000);
        }
    }
}

public static partial class AgentRunnerTests
{
    [Test]
    public static async Task TheCornerStillStopsAfterAClickThatLeftTheCursorAlone()
    {
        var rig = new Rig();
        rig.Input.After = _ => rig.Input.CursorPosition = new(500, 500);   // as when a pattern did it, or it was put back
        rig.Model.Script.Enqueue(async (onLine, ct) =>
        {
            onLine("click 1,1");   // a target in the corner itself
            var until = Stopwatch.StartNew();
            while (rig.Input.Calls.Count == 0 && until.ElapsedMilliseconds < 2000) await Task.Delay(10, ct);
            await Task.Delay(100, ct);
            rig.Input.CursorPosition = new(1, 1);
            await Task.Delay(2000, ct);
            return Model.Result("done");
        });
        var outcome = await rig.Run();
        Check.Equal("Stopped: the mouse went to the top-left corner.", outcome.Answer);
    }
}
