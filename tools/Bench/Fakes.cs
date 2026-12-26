// Swoop's interfaces over the simulated desktop, plus the screenshot renderer. Nothing here reaches the real PC.
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace Swoop.Bench;

public static class Renderer
{
    static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    static readonly Dictionary<(float, bool), Font> Fonts = [];
    static readonly Lock Gate = new();

    static Font Font(float size, bool bold)
    {
        if (!Fonts.TryGetValue((size, bold), out var f))
            Fonts[(size, bold)] = f = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        return f;
    }

    public static ScreenShot Render(Desktop desk, int maxEdge, int quality)
    {
        var bounds = Desktop.Monitor;
        double scale = Math.Min(1.0, maxEdge / (double)Math.Max(bounds.Width, bounds.Height));
        var size = new Size((int)Math.Round(bounds.Width * scale), (int)Math.Round(bounds.Height * scale));
        lock (Gate)
        lock (desk.Gate)
        {
            using var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.FromArgb(32, 62, 98));
                g.ScaleTransform(size.Width / 1280f, size.Height / 720f);
                foreach (var w in desk.Stack.Where(w => !w.Minimized))
                {
                    g.FillRectangle(Brushes.White, w.Frame);
                    g.FillRectangle(Brushes.Gainsboro, w.Frame.X, w.Frame.Y, w.Frame.Width, 30);
                    g.DrawRectangle(Pens.DimGray, w.Frame);
                    foreach (var widget in desk.Layout(w)) Draw(g, widget);
                }
            }
            using var stream = new MemoryStream();
            using var options = new EncoderParameters(1);
            options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
            bitmap.Save(stream, Jpeg, options);
            return new ScreenShot(stream.ToArray(), bounds, size);
        }
    }

    static void Draw(Graphics g, Widget w)
    {
        var r = w.R;
        var font = Font(w.Size, w.Bold);
        using var fore = new SolidBrush(w.Fore ?? Color.Black);
        using var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        using var left = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
        void Fill(Color c)
        {
            using var b = new SolidBrush(c);
            if (w.Round) g.FillEllipse(b, r);
            else g.FillRectangle(b, r);
        }

        switch (w.Role)
        {
            case "button":
                Fill(w.Back ?? Color.FromArgb(232, 232, 232));
                if (!w.Round) g.DrawRectangle(Pens.Gray, r);
                var label = w.Name switch { "Close tab" or "Close" => "×", "Minimize" => "–", "New tab" => "+", "Back" => "←", "Reload" => "↻", var n => n };
                g.DrawString(label, font, fore, r, centered);
                break;
            case "edit":
                Fill(Color.White);
                using (var pen = new Pen(w.Focused ? Color.FromArgb(0, 103, 192) : Color.Silver, w.Focused ? 2 : 1))
                    g.DrawRectangle(pen, r);
                var text = w.Password ? new string('•', w.Value?.Length ?? 0) : w.Value ?? "";
                var inner = new RectangleF(r.X + 6, r.Y + (w.Multiline ? 6 : 0), r.Width - 12, r.Height - (w.Multiline ? 12 : 0));
                if (text.Length == 0 && !w.Focused) g.DrawString(w.Name, font, Brushes.Gray, inner, w.Multiline ? StringFormat.GenericDefault : left);
                else g.DrawString(w.Focused ? text + "|" : text, font, fore, inner, w.Multiline ? StringFormat.GenericDefault : left);
                break;
            case "checkbox":
                var box = new Rectangle(r.X, r.Y + 5, 18, 18);
                g.FillRectangle(w.Value == "on" ? Brushes.RoyalBlue : Brushes.White, box);
                g.DrawRectangle(Pens.Black, box);
                if (w.Value == "on") g.DrawString("✓", Font(14, true), Brushes.White, box, centered);
                g.DrawString(w.Name, font, fore, new RectangleF(r.X + 28, r.Y, r.Width - 28, r.Height), left);
                break;
            case "switch":
                g.DrawString(w.Name, font, fore, new RectangleF(r.X, r.Y, r.Width - 110, r.Height), left);
                var pill = new Rectangle(r.Right - 56, r.Y + 4, 44, 20);
                g.FillRectangle(w.Value == "on" ? Brushes.RoyalBlue : Brushes.DarkGray, pill);
                g.FillEllipse(Brushes.White, w.Value == "on" ? pill.Right - 18 : pill.X + 2, pill.Y + 2, 16, 16);
                g.DrawString(w.Value == "on" ? "On" : "Off", font, fore, new RectangleF(r.Right - 100, r.Y, 40, r.Height), left);
                break;
            case "tab":
                Fill(w.Value == "selected" ? Color.White : Color.FromArgb(205, 205, 205));
                g.DrawRectangle(Pens.Gray, r);
                g.DrawString(w.Name, Font(13, w.Value == "selected"), fore, new RectangleF(r.X + 6, r.Y, r.Width - 8, r.Height), left);
                break;
            case "listitem":
                if (w.Back is { } back) Fill(back);
                g.DrawString(w.Name, font, fore, new RectangleF(r.X + 10, r.Y, r.Width - 12, r.Height), left);
                break;
            case "panel":
                Fill(w.Back ?? Color.White);
                g.DrawRectangle(Pens.Black, r);
                break;
            default:
                g.DrawString(w.Name, font, fore, r);
                break;
        }
    }
}

public sealed class FakeScreen(Desktop desk) : IScreen
{
    public ScreenShot Capture(nint window, int maxEdge, int jpegQuality) => Renderer.Render(desk, maxEdge, jpegQuality);
    public Rectangle MonitorBounds(nint window) => Desktop.Monitor;
    // The scene changes instantly, so it is stable as soon as the caller's minimum has passed.
    public Task WaitForStableAsync(nint window, TimeSpan min, TimeSpan max, CancellationToken ct) => Task.Delay(min, ct);
}

public sealed class FakeObserver(Desktop desk, Settings settings) : IObserver, IUiProbe
{
    // What UI Automation would answer: the focused field, a dialog's default button, else the window itself.
    public UiElement? Focused()
    {
        lock (desk.Gate)
        {
            if (desk.Foreground is not { } w) return null;
            var layout = desk.Layout(w);
            var focus = w.Dialog is { } d ? layout.LastOrDefault(x => x.Role == "button" && x.Name == d.Buttons[0].Name)
                : layout.FirstOrDefault(x => x.Focused);
            return focus is null ? Element(0, new Widget { Role = "pane", Name = w.Title, R = w.Frame }) : Element(0, focus);
        }
    }

    public IReadOnlyList<UiElement> At(Point screen)
    {
        lock (desk.Gate)
        {
            var p = new Point(screen.X / Desktop.Scale, screen.Y / Desktop.Scale);
            return desk.Foreground is { ExposesElements: true } w
                ? [.. desk.Layout(w).Where(x => x.Listed && x.R.Contains(p)).Reverse().Select(x => Element(0, x))] : [];
        }
    }

    public void Changed() { }

    static UiElement Element(int id, Widget w)
    {
        const int s = Desktop.Scale;
        return new UiElement(id, w.Role, w.Name, w.Password ? null : w.Value,
            new Rectangle(w.R.X * s, w.R.Y * s, w.R.Width * s, w.R.Height * s), true, w.Focused, w.Password);
    }

    public Observation Observe(ObserveOptions? options = null)
    {
        options ??= new ObserveOptions();
        var clock = Stopwatch.StartNew();
        lock (desk.Gate)
        {
            var front = desk.Foreground;
            var shot = options.Screenshot ? Renderer.Render(desk, settings.ImageMaxEdge, settings.JpegQuality) : null;
            var elements = options.Elements && front is { ExposesElements: true } ? Elements(front) : [];
            return new Observation(front?.Handle ?? 0, front?.Title ?? "Desktop", front?.Process ?? "explorer",
                shot, elements, FakeApps.List(desk), clock.Elapsed);
        }
    }

    List<UiElement> Elements(SimWindow window) =>
        [.. desk.Layout(window).Where(w => w.Listed && w.Name.Length > 0).Take(settings.MaxElements).Select((w, i) => Element(i + 1, w))];
}

public sealed class FakeInput(Desktop desk) : IInput
{
    public Point CursorPosition => desk.Cursor;
    public void Move(Point screen) => desk.Cursor = screen;
    public void Click(Point screen, MouseButton button = MouseButton.Left, int count = 1) => desk.Click(screen, button, count);
    public void Drag(Point from, Point to)
    {
        desk.Acted?.Invoke();
        desk.Log($"drag:{from.X},{from.Y}->{to.X},{to.Y}");
    }
    public void Scroll(Point at, ScrollDirection direction, int notches) => desk.Scroll(at, direction, notches);
    public void TypeText(string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        desk.Type(text);
    }
    public void Key(string combo) => desk.Key(combo);
}

public sealed class FakeApps(Desktop desk) : IApps, IWindowProbe
{
    public Rectangle? Bounds(nint window)
    {
        lock (desk.Gate)
            return desk.Stack.FirstOrDefault(w => w.Handle == window) is { } w
                ? new Rectangle(w.Frame.X * Desktop.Scale, w.Frame.Y * Desktop.Scale, w.Frame.Width * Desktop.Scale, w.Frame.Height * Desktop.Scale) : null;
    }

    public string ProcessName(nint window)
    {
        lock (desk.Gate) return desk.Stack.FirstOrDefault(w => w.Handle == window)?.Process ?? "";
    }

    public static List<WindowInfo> List(Desktop desk)
    {
        lock (desk.Gate)
        {
            var front = desk.Foreground;
            return [.. desk.Stack.AsEnumerable().Reverse().Select(w => new WindowInfo(w.Handle, w.Title, w.Process, w == front, w.Minimized))];
        }
    }

    public IReadOnlyList<WindowInfo> Windows() => List(desk);
    public nint ForegroundWindow => desk.Foreground?.Handle ?? 0;
    public bool Open(string name, out string result) => desk.Open(name, out result);
    public bool Focus(string titleOrApp, out string result) => desk.FocusWindow(titleOrApp, out result);
}

public sealed class FakeUi(Desktop desk, bool approve, string? reply, bool verbose) : IAgentUi
{
    public readonly List<string> Said = [];
    public void Status(string text) { if (verbose) Console.WriteLine("      status: " + text); }
    public void Say(string text)
    {
        desk.Acted?.Invoke();
        Said.Add(text);
        if (verbose) Console.WriteLine("      say: " + text);
    }
    public void Log(string line) { if (verbose) Console.WriteLine("      " + line); }
    public Task<bool> ConfirmAsync(string what, CancellationToken ct)
    {
        desk.Acted?.Invoke();
        desk.Log($"confirm:{what}");
        if (verbose) Console.WriteLine($"      confirm ({(approve ? "yes" : "no")}): {what}");
        return Task.FromResult(approve);
    }
    public Task<string?> AskAsync(string question, CancellationToken ct)
    {
        desk.Acted?.Invoke();
        desk.Log($"ask:{question}");
        if (verbose) Console.WriteLine($"      ask -> {reply ?? "(dismissed)"}: {question}");
        return Task.FromResult(reply);
    }
}
