using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Swoop.Desktop;

namespace Swoop.Tests;

public static class UiTreeTests
{
    [DllImport("user32")] static extern bool SetProcessDpiAwarenessContext(nint value);
    [DllImport("user32")] static extern nint GetForegroundWindow();

    // ---- pure arrangement ----

    static readonly Rectangle Monitor = new(0, 0, 1000, 800);

    static UiTree.Raw Item(int type, string name, int x, int y, int w = 80, int h = 20, string? value = null,
        bool password = false, UiTree.Source from = UiTree.Source.Window)
        => new(type, name, value, new Rectangle(x, y, w, h), Password: password, From: from);

    const int Button = 50000, Edit = 50004, TabItem = 50019, Text = 50020;

    [Test]
    public static void NumbersInReadingOrder()
    {
        var found = UiTree.Arrange([Item(Button, "c", 10, 100), Item(Button, "b", 300, 14), Item(Button, "a", 10, 10)], Monitor, 10);
        Check.Equal("a,b,c", string.Join(",", found.Select(e => e.Name)));
        Check.Equal("1,2,3", string.Join(",", found.Select(e => e.Id)));
    }

    [Test]
    public static void CapDropsTextBeforeControls()
    {
        var found = UiTree.Arrange([Item(Text, "heading", 10, 10), Item(Button, "go", 10, 200), Item(Edit, "", 10, 300)], Monitor, 2);
        Check.Equal("button,edit", string.Join(",", found.Select(e => e.Role)));
    }

    [Test]
    public static void DropsOutsideUnnamedAndRepeatedLabels()
    {
        var found = UiTree.Arrange(
        [
            Item(Button, "Save", 10, 10), Item(Text, "Save", 20, 12, 40, 10), Item(Button, "", 10, 50),
            Item(Button, "away", 2000, 10), Item(Button, "Save", 10, 10),
        ], Monitor, 10);
        Check.Equal(1, found.Count);
    }

    [Test]
    public static void PasswordValueNeverAppears()
    {
        var found = UiTree.Arrange([Item(Edit, "Password", 10, 10, value: "secret", password: true)], Monitor, 10);
        Check.True(found[0].IsPassword && found[0].Value == null);
    }

    [Test]
    public static void TrimsNamesAndNamesTabCloseButtons()
    {
        var found = UiTree.Arrange(
        [
            Item(TabItem, "Inbox", 10, 10, 200, 30), Item(Button, "Close", 180, 15, 20, 20),
            Item(Button, new string('x', 300) + "\r\n", 10, 100),
        ], Monitor, 10);
        Check.True(found.Any(e => e.Name == "Close tab Inbox"), "close button not renamed");
        Check.Equal(80, found[^1].Name.Length);
    }

    // ---- a real window, placed where no monitor is (the "monitor" passed to Read is the form itself) ----

    sealed class HiddenForm : Form
    {
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020;   // no activate, tool window, click-through
                return p;
            }
        }
    }

    static (Form Form, Thread Thread) Show(Action<Form> fill)
    {
        SetProcessDpiAwarenessContext(-4);
        Form? form = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            form = new HiddenForm
            {
                StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, Opacity = 0, FormBorderStyle = FormBorderStyle.None,
                Location = new Point(-30000, -30000), Size = new Size(600, 400),
            };
            fill(form);
            form.Shown += (_, _) => ready.Set();
            Application.Run(form);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Check.True(ready.Wait(5000), "test window did not show");
        return (form!, thread);
    }

    static void Close((Form Form, Thread Thread) window)
    {
        window.Form.BeginInvoke(window.Form.Close);
        window.Thread.Join(5000);
    }

    static void Controls(Form f)
    {
        f.Controls.Add(new Button { Text = "Send report", Bounds = new(20, 20, 160, 40) });
        f.Controls.Add(new TextBox { AccessibleName = "Subject", Text = "hello", Bounds = new(20, 80, 200, 30) });
        f.Controls.Add(new TextBox { AccessibleName = "Secret", Text = "hunter2", UseSystemPasswordChar = true, Bounds = new(20, 130, 200, 30) });
        f.Controls.Add(new CheckBox { Text = "Remember", Checked = true, Bounds = new(20, 180, 160, 30) });
        f.Controls.Add(new Label { Text = "Account name", Bounds = new(20, 230, 160, 30) });
        f.Controls.Add(new Button { Text = "Hidden one", Visible = false, Bounds = new(300, 20, 100, 30) });
        f.Controls.Add(new Button { Text = "Disabled one", Enabled = false, Bounds = new(300, 80, 160, 30) });
    }

    [Test]
    public static void ReadsAWinFormsWindow()
    {
        var window = Show(Controls);
        try
        {
            var tree = new UiTree(wake: false);
            var handle = (nint)window.Form.Invoke(() => window.Form.Handle);
            var bounds = (Rectangle)window.Form.Invoke(() => window.Form.Bounds);
            Check.True(GetForegroundWindow() != handle, "test window took focus");
            var watch = Stopwatch.StartNew();
            var found = tree.Read(handle, bounds, 50, TimeSpan.FromSeconds(3));
            var first = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            found = tree.Read(handle, bounds, 50, TimeSpan.FromSeconds(3));
            Console.WriteLine($"uitree: winforms window {found.Count} elements, {first:0} ms first, {watch.Elapsed.TotalMilliseconds:0} ms warm");

            UiElement Named(string name) => found.FirstOrDefault(e => e.Name == name && e.Role != "text")
                ?? throw new Exception($"missing '{name}' in: {string.Join(", ", found.Select(e => $"{e.Role} {e.Name}"))}");
            Check.Equal("button", Named("Send report").Role);
            Check.Equal("hello", Named("Subject").Value);
            var secret = Named("Secret");
            Check.True(secret.IsPassword && secret.Value == null, "password exposed");
            Check.True(!found.Any(e => e.Value?.Contains("hunter2") == true || e.Name.Contains("hunter2")), "password exposed");
            Check.Equal("on", Named("Remember").Value);
            Check.True(found.Any(e => e.Role == "text" && e.Name == "Account name"), "label missing");
            Check.True(!found.Any(e => e.Name == "Hidden one"), "hidden control listed");
            Check.True(!Named("Disabled one").Enabled, "disabled state lost");
            Check.True(found.Select(e => e.Id).SequenceEqual(Enumerable.Range(1, found.Count)), "ids not 1..n");
            Check.True(Named("Send report").Center.Y < Named("Subject").Center.Y, "order");
        }
        finally { Close(window); }
    }

    [Test]
    public static void ListsAnOwnedPopupAndHidesWhatItCovers()
    {
        var window = Show(Controls);
        try
        {
            var handle = (nint)window.Form.Invoke(() => window.Form.Handle);
            var bounds = (Rectangle)window.Form.Invoke(() => window.Form.Bounds);
            var popup = (Form)window.Form.Invoke(() =>
            {
                var p = new HiddenForm
                {
                    StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, Opacity = 0, FormBorderStyle = FormBorderStyle.None,
                };
                p.Controls.Add(new Button { Text = "Popup choice", Bounds = new(10, 10, 160, 40) });
                p.Show(window.Form);
                p.Bounds = new Rectangle(window.Form.Left, window.Form.Top, 220, 70);   // over "Send report"
                return p;
            });
            var found = new UiTree(wake: false).Read(handle, bounds, 50, TimeSpan.FromSeconds(3));
            window.Form.Invoke(popup.Close);
            Check.Equal(1, found.Count(e => e.Name == "Popup choice"), "popup button");
            Check.True(!found.Any(e => e.Name == "Send report"), "covered button still listed");
            Check.True(found.Any(e => e.Name == "Remember"), "uncovered control lost");
        }
        finally { Close(window); }
    }

    [Test]
    public static void ALateAnswerIsWaitedForAndKept()
    {
        var window = Show(Controls);
        try
        {
            var tree = new UiTree(wake: false);
            var handle = (nint)window.Form.Invoke(() => window.Form.Handle);
            var bounds = (Rectangle)window.Form.Invoke(() => window.Form.Bounds);
            var budget = TimeSpan.FromMilliseconds(150);
            window.Form.BeginInvoke(() => Thread.Sleep(700));
            Thread.Sleep(30);
            Check.Equal(0, tree.Read(handle, bounds, 50, budget).Count);
            Check.Equal(0, tree.Read(handle, bounds, 50, budget).Count);
            Thread.Sleep(900);   // both queries have finished by now, after everyone stopped waiting
            window.Form.BeginInvoke(() => Thread.Sleep(2600));
            Thread.Sleep(30);
            var watch = Stopwatch.StartNew();
            var late = tree.Read(handle, bounds, 50, budget);
            Check.True(late.Any(e => e.Name == "Send report"), $"the last answer was thrown away ({late.Count} elements)");
            Check.True(watch.ElapsedMilliseconds < 1100, $"took {watch.ElapsedMilliseconds} ms");
            tree.Changed();   // input was sent: that answer no longer describes the window
            Check.Equal(0, tree.Read(handle, bounds, 50, budget).Count, "an answer from before the input was used");
        }
        finally { Close(window); }
    }

    [Test]
    public static void AHungWindowCannotHoldUpTheRead()
    {
        var window = Show(Controls);
        try
        {
            var tree = new UiTree(wake: false);
            var handle = (nint)window.Form.Invoke(() => window.Form.Handle);
            var bounds = (Rectangle)window.Form.Invoke(() => window.Form.Bounds);
            tree.Read(handle, bounds, 50, TimeSpan.FromSeconds(3));
            window.Form.BeginInvoke(() => Thread.Sleep(1500));
            Thread.Sleep(50);
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 4; i++) tree.Read(handle, bounds, 50, TimeSpan.FromMilliseconds(150));
            var took = watch.Elapsed.TotalMilliseconds;
            Console.WriteLine($"uitree: 4 reads of a blocked window, budget 150 ms each, took {took:0} ms");
            Check.True(took < 800, $"took {took:0} ms");
        }
        finally { Close(window); }
    }
}
