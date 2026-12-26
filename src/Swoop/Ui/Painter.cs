// What the owner sees of Swoop on the screen itself: its own gliding pointer, and the things it draws.
// Both are layered, click-through windows on their own thread. All coordinates are physical screen pixels.
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Swoop.Ui;

public sealed class Painter : IPainter
{
    const int FrameMs = 15, DrawMs = 420, PointerRestMs = 1800, FadeMs = 300, RippleMs = 380;
    const int DrawingLifeMs = 120_000;
    internal static readonly Color Accent = Color.FromArgb(76, 141, 255);   // the tray icon's disc
    static readonly Color Dark = Color.FromArgb(22, 23, 27);

    readonly Settings _settings;
    readonly object _gate = new();
    Thread? _thread;
    Control? _ui;
    bool _disposed;

    // Painter thread only, from here down.
    Layer _pointer = null!, _canvas = null!;
    System.Windows.Forms.Timer _frame = null!;
    PointF _at, _from, _to;
    bool _shown;
    long _glideStart, _rippleStart = long.MinValue / 2, _lastMove;
    int _glideMs;
    TaskCompletionSource? _glide;
    readonly List<(Shape Shape, long Added)> _shapes = [];
    volatile bool _hasDrawings;
    bool _canvasDirty;
    float _pointerScale;
    Bitmap? _pointerArt;

    public Painter(Settings settings) => _settings = settings;

    public bool HasDrawings => _hasDrawings;

    public Task GlideAsync(Point to, CancellationToken ct)
    {
        if (!_settings.ShowPointer) return Task.CompletedTask;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(() => StartGlide(to, done))) return Task.CompletedTask;
        return Bounded(done.Task, ct);

        // A stuck painter must never hold up the agent.
        static async Task Bounded(Task task, CancellationToken ct)
        {
            try { await task.WaitAsync(TimeSpan.FromMilliseconds(700), ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    public void Pulse(Point at)
    {
        if (!_settings.ShowPointer) return;
        Post(() =>
        {
            (_at, _from, _to) = (at, at, at);
            _rippleStart = _lastMove = Environment.TickCount64;
            _shown = true;
            _frame.Start();
        });
    }

    public void Draw(Shape shape)
    {
        _hasDrawings = true;
        Post(() =>
        {
            _shapes.Add((shape, Environment.TickCount64));
            _hasDrawings = true;
            _canvasDirty = true;
            _frame.Start();
        });
    }

    /// <summary>Removes every drawing. Returns once they are off the screen, so a capture right after is clean.</summary>
    public void Erase()
    {
        if (!_hasDrawings) return;
        var gone = new ManualResetEventSlim();
        if (Post(() => { ClearShapes(); gone.Set(); })) gone.Wait(150);
        _hasDrawings = false;
    }

    public void HidePointer()
    {
        if (_thread == null) return;
        Post(() =>
        {
            _glide?.TrySetResult();
            _glide = null;
            _shown = false;
            _pointer.Hide();
        });
    }

    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            thread = _thread;
        }
        if (thread == null) return;
        try
        {
            _ui!.BeginInvoke(() =>
            {
                _frame.Dispose();
                _pointer.DestroyHandle();
                _canvas.DestroyHandle();
                _pointerArt?.Dispose();
                Application.ExitThread();
            });
        }
        catch (InvalidOperationException) { }
        thread.Join(1000);
    }

    // ---- the thread ----

    bool Post(Action action)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (_thread == null)
            {
                var ready = new ManualResetEventSlim();
                _thread = new Thread(() =>
                {
                    _ui = new Control();
                    _ui.CreateControl();
                    _ = _ui.Handle;
                    _pointer = new Layer(hiddenFromCapture: true);
                    // Drawings stay in captures, so Claude can check them and the owner can screenshot them.
                    _canvas = new Layer(hiddenFromCapture: false);
                    _frame = new System.Windows.Forms.Timer { Interval = FrameMs };
                    _frame.Tick += (_, _) => Tick();
                    ready.Set();
                    Application.Run();
                }) { IsBackground = true, Name = "swoop-painter" };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
                ready.Wait(2000);
            }
        }
        try
        {
            _ui!.BeginInvoke(action);
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    void StartGlide(Point to, TaskCompletionSource done)
    {
        _glide?.TrySetResult();
        var now = Environment.TickCount64;
        // It sets off from where the owner's pointer is when Swoop's was not on screen.
        _from = _shown ? _at : Cursor.Position;
        _at = _from;
        _to = to;
        _glideMs = GlideDuration(_from, _to);
        _glideStart = _lastMove = now;
        _glide = done;
        _shown = true;
        _frame.Start();
        Tick();
    }

    public static int GlideDuration(PointF from, PointF to)
    {
        var distance = Math.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Y - from.Y) * (to.Y - from.Y));
        return (int)Math.Clamp(90 + distance * 0.09, 100, 260);
    }

    static float EaseInOut(float t) => t < 0.5f ? 4 * t * t * t : 1 - MathF.Pow(-2 * t + 2, 3) / 2;

    void Tick()
    {
        var now = Environment.TickCount64;
        var drawing = false;

        if (_canvasDirty)
        {
            drawing = _shapes.Any(s => now - s.Added < DrawMs);
            PaintCanvas(now);
            _canvasDirty = drawing;
        }
        if (_shapes.Count > 0 && now - _shapes[^1].Added > DrawingLifeMs) ClearShapes();

        if (_shown)
        {
            if (_glide != null)
            {
                var t = Math.Clamp((now - _glideStart) / (float)_glideMs, 0, 1);
                var e = EaseInOut(t);
                _at = new PointF(_from.X + (_to.X - _from.X) * e, _from.Y + (_to.Y - _from.Y) * e);
                _lastMove = now;
                if (t >= 1) { _glide.TrySetResult(); _glide = null; }
            }
            var rest = now - _lastMove;
            if (rest > PointerRestMs + FadeMs) { _shown = false; _pointer.Hide(); }
            else PaintPointer(now, rest <= PointerRestMs ? 1f : 1f - (rest - PointerRestMs) / (float)FadeMs);
        }

        // Drawings at rest only need the timer for their expiry.
        if (!_shown && !drawing)
        {
            if (_shapes.Count == 0) _frame.Stop();
            else _frame.Interval = 1000;
        }
        else _frame.Interval = FrameMs;
    }

    void ClearShapes()
    {
        _shapes.Clear();
        _hasDrawings = false;
        _canvasDirty = false;
        _canvas.Hide();
    }

    // ---- painting ----

    static float ScaleAt(Point p) =>
        UiNative.GetDpiForMonitor(UiNative.MonitorFromPoint(p, 2), 0, out var dpi, out _) == 0 ? dpi / 96f : 1f;

    void PaintPointer(long now, float opacity)
    {
        var tip = Point.Round(_at);
        var scale = ScaleAt(tip);
        var ripple = (now - _rippleStart) / (float)RippleMs;
        if (scale != _pointerScale || _pointerArt == null)
        {
            _pointerArt?.Dispose();
            _pointerArt = PointerImage(scale);
            _pointerScale = scale;
        }
        var origin = new Point(tip.X - (int)(TipOffset * scale), tip.Y - (int)(TipOffset * scale));
        var alpha = (byte)Math.Clamp(opacity * 255, 0, 255);
        if (ripple is >= 0 and < 1)
        {
            using var frame = new Bitmap(_pointerArt.Width, _pointerArt.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(frame))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var radius = (4 + 16 * ripple) * scale;
                var fade = 1 - ripple;
                using var light = new Pen(Color.FromArgb((int)(200 * fade), Color.White), 3.5f * scale);
                using var dark = new Pen(Color.FromArgb((int)(180 * fade), Color.Black), 1.8f * scale);
                var box = new RectangleF(TipOffset * scale - radius, TipOffset * scale - radius, radius * 2, radius * 2);
                g.DrawEllipse(light, box);
                g.DrawEllipse(dark, box);
                g.DrawImageUnscaled(_pointerArt, 0, 0);
            }
            _pointer.Present(frame, origin, alpha);
        }
        else _pointer.Present(_pointerArt, origin, alpha);
    }

    /// <summary>Where the pointer's tip sits in its picture, in unscaled pixels.</summary>
    public const int TipOffset = 24;

    /// <summary>A rounded arrowhead with no tail, as Skydive draws its pointer: see-through black with a white edge.</summary>
    public static Bitmap PointerImage(float scale)
    {
        var side = (int)(48 * scale);
        var bitmap = new Bitmap(side, side, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.ScaleTransform(scale, scale);
        g.TranslateTransform(TipOffset, TipOffset);

        // Tip, lower wing, the shallow notch at the back, right wing.
        using var head = RoundedPolygon([new(0, 0), new(5.8f, 17.6f), new(9, 9.6f), new(17.4f, 6.2f)], 2.6f);
        using (var fill = new SolidBrush(Color.FromArgb(185, 0, 0, 0))) g.FillPath(fill, head);
        using (var edge = new Pen(Color.FromArgb(230, Color.White), 1.4f) { LineJoin = LineJoin.Round }) g.DrawPath(edge, head);
        return bitmap;
    }

    static GraphicsPath RoundedPolygon(PointF[] corners, float radius)
    {
        var path = new GraphicsPath();
        for (var i = 0; i < corners.Length; i++)
        {
            PointF at = corners[i], before = corners[(i + corners.Length - 1) % corners.Length], after = corners[(i + 1) % corners.Length];
            PointF Towards(PointF to)
            {
                float dx = to.X - at.X, dy = to.Y - at.Y, length = MathF.Sqrt(dx * dx + dy * dy);
                var f = Math.Min(radius / length, 0.45f);
                return new PointF(at.X + dx * f, at.Y + dy * f);
            }
            PointF a = Towards(before), b = Towards(after);
            path.AddBezier(a, new PointF((a.X + 2 * at.X) / 3, (a.Y + 2 * at.Y) / 3), new PointF((b.X + 2 * at.X) / 3, (b.Y + 2 * at.Y) / 3), b);
        }
        path.CloseFigure();
        return path;
    }

    void PaintCanvas(long now)
    {
        if (_shapes.Count == 0) { _canvas.Hide(); return; }
        var scale = ScaleAt(_shapes[0].Shape.Points[0]);
        var area = Rectangle.Empty;
        foreach (var (shape, _) in _shapes)
        {
            var b = Bounds(shape, ScaleAt(shape.Points[0]));
            area = area.IsEmpty ? b : Rectangle.Union(area, b);
        }
        area = Rectangle.Intersect(area, SystemInformation.VirtualScreen);
        if (area.Width <= 0 || area.Height <= 0) { _canvas.Hide(); return; }

        using var bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.TranslateTransform(-area.X, -area.Y);
            // Markers under lines under labels, whatever order they were asked for in.
            foreach (var (shape, added) in _shapes.OrderBy(s => s.Shape.Kind switch { ShapeKind.Highlight => 0, ShapeKind.Text => 2, _ => 1 }))
                Render(g, shape, Math.Clamp((now - added) / (float)DrawMs, 0, 1), ScaleAt(shape.Points[0]));
        }
        _canvas.Present(bitmap, area.Location, 255);
    }

    static Font LabelFont(float scale) => new("Segoe UI Semibold", 16 * scale, GraphicsUnit.Pixel);

    static RectangleF LabelBox(Shape shape, float scale)
    {
        using var probe = new Bitmap(1, 1);
        using var g = Graphics.FromImage(probe);
        using var font = LabelFont(scale);
        var size = g.MeasureString(shape.Text ?? "", font, (int)(360 * scale));
        return new RectangleF(shape.Points[0].X, shape.Points[0].Y, size.Width + 18 * scale, size.Height + 10 * scale);
    }

    /// <summary>Screen area a shape can touch, with room for its thickness and arrow head.</summary>
    public static Rectangle Bounds(Shape shape, float scale)
    {
        RectangleF r;
        if (shape.Kind == ShapeKind.Text) r = LabelBox(shape, scale);
        else r = RectangleF.FromLTRB(shape.Points.Min(p => p.X), shape.Points.Min(p => p.Y), shape.Points.Max(p => p.X), shape.Points.Max(p => p.Y));
        var pad = (shape.Kind == ShapeKind.Path ? 60 : 28) * scale;   // a curve may bulge past its points
        r.Inflate(pad, pad);
        return Rectangle.Ceiling(r);
    }

    /// <summary>One shape, drawn as far as <paramref name="progress"/> (0 to 1), in screen coordinates.</summary>
    public static void Render(Graphics g, Shape shape, float progress, float scale)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var t = 1 - MathF.Pow(1 - progress, 3);
        if (t <= 0) return;
        var color = shape.Color;
        var width = 5f * scale;
        using var shadow = new Pen(Color.FromArgb(110, 0, 0, 0), width + 3.5f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

        switch (shape.Kind)
        {
            case ShapeKind.Text:
            {
                var box = LabelBox(shape, scale);
                using var path = Rounded(box, 8 * scale);
                using var fill = new SolidBrush(Color.FromArgb((int)(235 * t), Dark));
                using var edge = new Pen(Color.FromArgb((int)(255 * t), color), 2.2f * scale);
                using var ink = new SolidBrush(Color.FromArgb((int)(255 * t), Color.White));
                using var font = LabelFont(scale);
                g.FillPath(fill, path);
                g.DrawPath(edge, path);
                var inner = box;
                inner.Inflate(-9 * scale, -5 * scale);
                inner.Width += 4 * scale;
                g.DrawString(shape.Text ?? "", font, ink, inner);
                break;
            }
            case ShapeKind.Highlight:
            {
                var r = Span(shape);
                r.Width *= t;
                using var path = Rounded(r, 6 * scale);
                using var fill = new SolidBrush(Color.FromArgb(85, color));
                g.FillPath(fill, path);
                break;
            }
            case ShapeKind.Circle:
            {
                var r = Span(shape);
                if (r.Width < 1 || r.Height < 1) break;
                g.DrawArc(shadow, r, -100, 360 * t);
                g.DrawArc(pen, r, -100, 360 * t);
                break;
            }
            case ShapeKind.Box:
            {
                var r = Span(shape);
                Stroke(g, shadow, pen, [new(r.Left, r.Top), new(r.Right, r.Top), new(r.Right, r.Bottom), new(r.Left, r.Bottom), new(r.Left, r.Top)], t);
                break;
            }
            case ShapeKind.Line:
                Stroke(g, shadow, pen, shape.Points.Select(p => (PointF)p).ToArray(), t);
                break;
            case ShapeKind.Arrow:
            {
                PointF a = shape.Points[0], b = shape.Points[^1];
                var end = new PointF(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
                var angle = MathF.Atan2(b.Y - a.Y, b.X - a.X);
                var head = 20 * scale;
                PointF Wing(float turn) => new(end.X - head * MathF.Cos(angle + turn), end.Y - head * MathF.Sin(angle + turn));
                PointF[] tip = [Wing(0.48f), end, Wing(-0.48f)];
                g.DrawLine(shadow, a, end);
                g.DrawLines(shadow, tip);
                g.DrawLine(pen, a, end);
                g.DrawLines(pen, tip);
                break;
            }
            case ShapeKind.Path:
            {
                using var path = new GraphicsPath();
                path.AddCurve(shape.Points.Select(p => (PointF)p).ToArray(), 0.45f);
                path.Flatten();
                Stroke(g, shadow, pen, path.PathPoints, t);
                break;
            }
        }

        static RectangleF Span(Shape s) => RectangleF.FromLTRB(s.Points.Min(p => p.X), s.Points.Min(p => p.Y), s.Points.Max(p => p.X), s.Points.Max(p => p.Y));
    }

    /// <summary>The first <paramref name="t"/> of a polyline by length, which is what makes it look drawn by hand.</summary>
    static void Stroke(Graphics g, Pen shadow, Pen pen, PointF[] points, float t)
    {
        static float Length(PointF a, PointF b) => MathF.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        var left = 0f;
        for (var i = 1; i < points.Length; i++) left += Length(points[i - 1], points[i]);
        left *= t;
        var part = new List<PointF> { points[0] };
        for (var i = 1; i < points.Length && left > 0; i++)
        {
            var step = Length(points[i - 1], points[i]);
            var f = step <= left || step == 0 ? 1 : left / step;
            part.Add(new PointF(points[i - 1].X + (points[i].X - points[i - 1].X) * f, points[i - 1].Y + (points[i].Y - points[i - 1].Y) * f));
            left -= step;
        }
        if (part.Count < 2) return;
        g.DrawLines(shadow, part.ToArray());
        g.DrawLines(pen, part.ToArray());
    }

    static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>A borderless window with per-pixel alpha that never takes focus or clicks.</summary>
    sealed class Layer : NativeWindow
    {
        bool _visible;
        // What is on screen now. A bitmap is never changed after it is presented.
        (Bitmap? Bitmap, Point At, byte Opacity) _shown;

        public Layer(bool hiddenFromCapture)
        {
            CreateHandle(new CreateParams
            {
                Style = unchecked((int)0x80000000),   // WS_POPUP
                ExStyle = UiNative.WS_EX_LAYERED | UiNative.WS_EX_TRANSPARENT | UiNative.WS_EX_NOACTIVATE
                    | UiNative.WS_EX_TOOLWINDOW | UiNative.WS_EX_TOPMOST,
                X = -32000, Y = -32000, Width = 1, Height = 1,
            });
            if (hiddenFromCapture) UiNative.ExcludeFromCapture(Handle);
        }

        public void Present(Bitmap bitmap, Point at, byte opacity)
        {
            if (_visible && _shown == (bitmap, at, opacity)) return;
            _shown = (bitmap, at, opacity);
            var screen = GetDC(0);
            var memory = CreateCompatibleDC(screen);
            var picture = bitmap.GetHbitmap(Color.FromArgb(0));
            var old = SelectObject(memory, picture);
            try
            {
                var size = bitmap.Size;
                var source = Point.Empty;
                var blend = new Blend { SourceConstantAlpha = opacity, AlphaFormat = 1 };
                UpdateLayeredWindow(Handle, screen, ref at, ref size, memory, ref source, 0, ref blend, 2);
            }
            finally
            {
                SelectObject(memory, old);
                DeleteObject(picture);
                DeleteDC(memory);
                _ = ReleaseDC(0, screen);
            }
            if (_visible) return;
            _visible = true;
            ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */);
            UiNative.SetWindowPos(Handle, -1 /* HWND_TOPMOST */, 0, 0, 0, 0, 0x13);
        }

        public void Hide()
        {
            if (!_visible) return;
            _visible = false;
            ShowWindow(Handle, 0);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Blend { public byte Op, Flags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(nint window, nint destination, ref Point at, ref Size size,
            nint source, ref Point from, int key, ref Blend blend, int flags);
        [DllImport("user32.dll")] static extern bool ShowWindow(nint window, int command);
        [DllImport("user32.dll")] static extern nint GetDC(nint window);
        [DllImport("user32.dll")] static extern int ReleaseDC(nint window, nint dc);
        [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
        [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint item);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(nint item);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    }
}
