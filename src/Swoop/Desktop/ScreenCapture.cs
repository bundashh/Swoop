using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Swoop.Desktop;

/// <summary>GDI monitor capture, own parallel downscaler, GDI+ JPEG.</summary>
public sealed unsafe partial class ScreenCapture : IScreen, ISettle, IGlance
{
    public (Rectangle Bounds, byte[] Cells) Glance(nint window)
    {
        var bounds = MonitorBounds(window);
        return (bounds, Thumbnail(bounds));
    }

    private const int SampleMs = 50;
    private const int MarkerRadius = 7;

    private static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    // Buffers are reused between captures; _gate guards all of them.
    private readonly Lock _gate = new();
    private readonly Dictionary<Size, Surface> _surfaces = new();
    private readonly Imaging.Resizer _resizer = new();
    private byte[] _small = [];
    // The monitor as it was last sent to the model, to see what has been moving by itself since.
    private (Rectangle Bounds, byte[] Thumbnail, long At)? _seen;

    public Rectangle MonitorBounds(nint window)
    {
        using var _ = new PhysicalPixels();
        // A dead or zero handle falls back to the primary monitor.
        const uint DefaultToPrimary = 1;
        var monitor = window == 0 ? MonitorFromPoint(default, DefaultToPrimary) : MonitorFromWindow(window, DefaultToPrimary);
        var info = new MonitorInfo { Size = sizeof(MonitorInfo) };
        if (!GetMonitorInfoW(monitor, ref info)) throw new InvalidOperationException("No monitor information.");
        return Rectangle.FromLTRB(info.Left, info.Top, info.Right, info.Bottom);
    }

    public ScreenShot Capture(nint window, int maxEdge, int jpegQuality)
    {
        using var _ = new PhysicalPixels();
        var bounds = MonitorBounds(window);
        var size = Imaging.Fit(bounds.Size, maxEdge);
        lock (_gate)
        {
            var surface = Grab(bounds);
            _seen = (bounds, Imaging.Thumbnail(surface.Bits, bounds.Width, bounds.Height), Environment.TickCount64);
            byte* pixels = surface.Bits;
            if (size != bounds.Size)
            {
                int bytes = size.Width * size.Height * 4;
                if (_small.Length < bytes) _small = GC.AllocateUninitializedArray<byte>(bytes, pinned: true);
                pixels = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_small)); // pinned above
                _resizer.Resize(surface.Bits, bounds.Width, bounds.Height, pixels, size.Width, size.Height);
            }

            var shot = new ScreenShot([], bounds, size);
            if (GetCursorPos(out var cursor) && bounds.Contains(cursor))
                Imaging.DrawMarker(new Span<byte>(pixels, size.Width * size.Height * 4), size, shot.ToImage(cursor), MarkerRadius);

            return shot with { Jpeg = Encode(pixels, size, jpegQuality) };
        }
    }

    private sealed record SettleMark(Rectangle Bounds, byte[] Before, bool[]? Moving);

    public object Mark(nint window, object? since)
    {
        var bounds = MonitorBounds(window);
        var now = Thumbnail(bounds);
        var earlier = since as SettleMark;
        if (earlier != null) return new SettleMark(bounds, now, earlier.Bounds == bounds ? earlier.Moving : null);
        bool[]? moving = null;
        lock (_gate)
            if (_seen is { } seen && seen.Bounds == bounds && Environment.TickCount64 - seen.At < 15_000)
                moving = Imaging.Motion(seen.Thumbnail, now, bounds.Width / Imaging.Block);
        return new SettleMark(bounds, now, moving);
    }

    private byte[] Thumbnail(Rectangle bounds)
    {
        using var _ = new PhysicalPixels();
        lock (_gate) return Imaging.Thumbnail(Grab(bounds).Bits, bounds.Width, bounds.Height);
    }

    private Surface Grab(Rectangle bounds)
    {
        if (!_surfaces.TryGetValue(bounds.Size, out var surface))
            _surfaces[bounds.Size] = surface = new Surface(bounds.Size);

        const int SrcCopy = 0x00CC0020, CaptureBlt = 0x40000000;
        nint screen = GetDC(0);
        if (screen == 0) throw new InvalidOperationException("No screen device context.");
        try
        {
            if (!BitBlt(surface.Dc, 0, 0, bounds.Width, bounds.Height, screen, bounds.X, bounds.Y, SrcCopy | CaptureBlt))
                throw new InvalidOperationException($"Screen capture failed (error {Marshal.GetLastPInvokeError()}).");
            GdiFlush();
        }
        finally { ReleaseDC(0, screen); }
        return surface;
    }

    private static byte[] Encode(byte* pixels, Size size, int quality)
    {
        using var bitmap = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppRgb, (nint)pixels);
        using var options = new EncoderParameters(1);
        options.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
        using var stream = new MemoryStream(256 * 1024);
        bitmap.Save(stream, JpegCodec, options);
        return stream.ToArray();
    }

    /// <summary>A top-down 32-bit DIB section selected into its own memory DC.</summary>
    private sealed class Surface
    {
        public readonly nint Dc;
        public readonly byte* Bits;
        private readonly nint _bitmap, _previous;

        public Surface(Size size)
        {
            var header = new BitmapInfoHeader
            {
                Size = sizeof(BitmapInfoHeader), Width = size.Width, Height = -size.Height, Planes = 1, BitCount = 32,
            };
            Dc = CreateCompatibleDC(0);
            _bitmap = CreateDIBSection(Dc, in header, 0, out nint bits, 0, 0);
            if (Dc == 0 || _bitmap == 0) throw new InvalidOperationException("Could not create the capture bitmap.");
            _previous = SelectObject(Dc, _bitmap);
            Bits = (byte*)bits;
        }

        ~Surface()
        {
            if (_previous != 0) SelectObject(Dc, _previous);
            if (_bitmap != 0) DeleteObject(_bitmap);
            if (Dc != 0) DeleteDC(Dc);
        }
    }

    /// <summary>Makes GDI and monitor calls on this thread use physical pixels even if the process is not DPI aware.</summary>
    private readonly ref struct PhysicalPixels
    {
        private readonly nint _previous;
        public PhysicalPixels() => _previous = SetThreadDpiAwarenessContext(-4); // per monitor aware v2
        public void Dispose()
        {
            if (_previous != 0) SetThreadDpiAwarenessContext(_previous);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, in BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}

// The async part lives outside the unsafe declaration because await is not allowed inside one.
public sealed partial class ScreenCapture
{
    public Task WaitForStableAsync(nint window, TimeSpan min, TimeSpan max, CancellationToken ct) =>
        Watch(MonitorBounds(window), null, min, max, TimeSpan.Zero, null, ct);

    public Task WaitAsync(object mark, TimeSpan min, TimeSpan max, TimeSpan start, Point? pointer, CancellationToken ct)
    {
        var m = (SettleMark)mark;
        return Watch(m.Bounds, m, min, max, start, pointer, ct);
    }

    private Task Watch(Rectangle bounds, SettleMark? mark, TimeSpan min, TimeSpan max, TimeSpan start, Point? pointer,
        CancellationToken ct) => Task.Run(async () =>
    {
        var clock = Stopwatch.StartNew();
        if (max < min) max = min;
        var tracker = new Imaging.StableTracker(mark?.Moving);
        // The hover highlight under the pointer is not the answer to a click.
        Rectangle hover = pointer is { } p
            ? new((p.X - bounds.X - 120) / Imaging.Block, (p.Y - bounds.Y - 40) / Imaging.Block, 240 / Imaging.Block, 80 / Imaging.Block)
            : default;
        bool begun = mark == null || start <= TimeSpan.Zero;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var started = clock.Elapsed;
            bool stable;
            try
            {
                var thumbnail = Thumbnail(bounds);
                // An app may take a while to react; standing still before it has is not being done.
                if (!begun) begun = started >= start || Imaging.Changed(mark!.Before, thumbnail, mark.Moving, bounds.Width / Imaging.Block, hover);
                stable = tracker.Add(thumbnail) && begun;
            }
            catch (InvalidOperationException) { stable = true; } // locked or secure desktop: nothing to watch
            var now = clock.Elapsed;
            if (now >= max || (stable && now >= min)) return;

            var wait = TimeSpan.FromMilliseconds(SampleMs) - (now - started);
            if (stable && min - now < wait) wait = min - now;
            if (max - now < wait) wait = max - now;
            // Rounded up: a truncated sub-millisecond wait would spin.
            await Task.Delay(Math.Max(1, (int)Math.Ceiling(wait.TotalMilliseconds)), ct).ConfigureAwait(false);
        }
    }, ct);
}

/// <summary>Pure pixel work (32-bit BGRX buffers), separate from the desktop so it can be tested.</summary>
public static unsafe class Imaging
{
    public const int Block = 8;         // thumbnail cell size in source pixels
    private const int LevelDelta = 8;   // gray levels a cell must move to count as changed

    public static Size Fit(Size size, int maxEdge)
    {
        int edge = Math.Max(size.Width, size.Height);
        if (maxEdge <= 0 || edge <= maxEdge) return size;
        double scale = (double)maxEdge / edge;
        return new Size(Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
    }

    public static byte[] Thumbnail(byte[] pixels, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pixels.Length, width * height * 4);
        fixed (byte* p = pixels) return Thumbnail(p, width, height);
    }

    /// <summary>Grayscale averages of 8x8 blocks (every second pixel is sampled).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static byte[] Thumbnail(byte* src, int width, int height)
    {
        int w = Math.Max(1, width / Block), h = Math.Max(1, height / Block);
        var result = new byte[w * h];
        nint source = (nint)src;
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                int sum = 0, count = 0;
                for (int dy = 0; dy < Block && y * Block + dy < height; dy += 2)
                {
                    byte* p = (byte*)source + ((long)(y * Block + dy) * width + x * Block) * 4;
                    for (int dx = 0; dx < Block && x * Block + dx < width; dx += 2, p += 8)
                    {
                        sum += (p[0] + 2 * p[1] + p[2]) >> 2;
                        count++;
                    }
                }
                result[y * w + x] = (byte)(sum / count);
            }
        });
        return result;
    }

    private static int Allowed(int cells) => cells / 4000 + 2;

    /// <summary>True when the two thumbnails differ by no more than a caret or a clock digit, outside the ignored cells.</summary>
    public static bool Similar(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, bool[]? ignore = null)
    {
        if (a.Length != b.Length) return false;
        int allowed = Allowed(a.Length), changed = 0;
        for (int i = 0; i < a.Length; i++)
            if (Math.Abs(a[i] - b[i]) > LevelDelta && (ignore == null || !ignore[i]) && ++changed > allowed) return false;
        return true;
    }

    /// <summary>True when something beyond the moving cells and the area <paramref name="near"/> the pointer differs.</summary>
    public static bool Changed(ReadOnlySpan<byte> before, ReadOnlySpan<byte> now, bool[]? moving, int width, Rectangle near)
    {
        if (before.Length != now.Length) return true;
        int allowed = Allowed(now.Length), changed = 0;
        for (int i = 0; i < now.Length; i++)
            if (Math.Abs(before[i] - now[i]) > LevelDelta && (moving == null || !moving[i])
                && !near.Contains(i % width, i / width) && ++changed > allowed) return true;
        return false;
    }

    /// <summary>
    /// The cells that changed while nothing was being done, and their neighbours: a video, a spinner, an advertisement.
    /// Null when there are none, or so many that the whole screen has moved on and nothing should be ignored.
    /// </summary>
    public static bool[]? Motion(ReadOnlySpan<byte> earlier, ReadOnlySpan<byte> now, int width)
    {
        if (earlier.Length != now.Length || width <= 0) return null;
        var mask = new bool[now.Length];
        int count = 0, height = now.Length / width;
        for (int i = 0; i < now.Length; i++)
        {
            if (Math.Abs(earlier[i] - now[i]) <= LevelDelta) continue;
            for (int y = Math.Max(0, i / width - 1); y <= Math.Min(height - 1, i / width + 1); y++)
                for (int x = Math.Max(0, i % width - 1); x <= Math.Min(width - 1, i % width + 1); x++)
                    if (!mask[y * width + x]) (mask[y * width + x], count) = (true, count + 1);
        }
        return count == 0 || count > now.Length * 2 / 5 ? null : mask;
    }

    /// <summary>
    /// Stable once two samples in a row match the first one of the run, so slow drift still counts as change.
    /// Cells that are already moving, or that go on changing sample after sample, are not waited for.
    /// </summary>
    public sealed class StableTracker(bool[]? moving = null)
    {
        private const int Warmup = 10;   // samples before anything is written off as endless motion (about half a second)
        private readonly bool[]? _moving = moving;
        private byte[]? _anchor, _previous, _history;
        private bool[]? _ignore;
        private int _matches, _samples;

        public bool Add(byte[] thumbnail)
        {
            if (_previous != null && _previous.Length == thumbnail.Length)
            {
                _history ??= new byte[thumbnail.Length];
                for (int i = 0; i < thumbnail.Length; i++)
                    _history[i] = (byte)((_history[i] << 1 | (Math.Abs(thumbnail[i] - _previous[i]) > LevelDelta ? 1 : 0)) & 63);
                // Changed in at least 4 of the last 6 intervals: it plays on whatever we do.
                if (++_samples >= Warmup)
                    for (int i = 0; i < thumbnail.Length; i++)
                        if (BitOperations.PopCount(_history[i]) >= 4)
                        {
                            _ignore ??= _moving?.Length == thumbnail.Length ? (bool[])_moving.Clone() : new bool[thumbnail.Length];
                            _ignore[i] = true;
                        }
            }
            _previous = thumbnail;
            var ignore = _ignore ?? _moving;
            if (ignore?.Length != thumbnail.Length) ignore = null;
            if (_anchor != null && Similar(_anchor, thumbnail, ignore)) _matches++;
            else (_anchor, _matches) = (thumbnail, 0);
            return _matches >= 2;
        }
    }

    /// <summary>A small white-edged red ring around the mouse pointer position.</summary>
    public static void DrawMarker(Span<byte> pixels, Size size, Point at, int radius)
    {
        for (int y = Math.Max(0, at.Y - radius); y <= Math.Min(size.Height - 1, at.Y + radius); y++)
            for (int x = Math.Max(0, at.X - radius); x <= Math.Min(size.Width - 1, at.X + radius); x++)
            {
                double d = Math.Sqrt((x - at.X) * (x - at.X) + (y - at.Y) * (y - at.Y));
                if (d > radius || d <= radius - 3) continue;
                bool red = d > radius - 2 && d <= radius - 1;
                var p = pixels.Slice((y * size.Width + x) * 4, 3);
                p[0] = p[1] = red ? (byte)0 : (byte)255;
                p[2] = 255;
            }
    }

    /// <summary>Antialiased Catmull-Rom downscale in two parallel passes. Not thread safe: it keeps its buffers.</summary>
    public sealed class Resizer
    {
        private const int Shift = 14;
        private readonly Dictionary<(int, int), Filter> _filters = new();
        private byte[] _rows = [];

        private sealed record Filter(int Taps, int[] Start, int[] Weights);

        public void Resize(byte[] src, int sw, int sh, byte[] dst, int dw, int dh)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(src.Length, sw * sh * 4);
            ArgumentOutOfRangeException.ThrowIfLessThan(dst.Length, dw * dh * 4);
            fixed (byte* s = src, d = dst) Resize(s, sw, sh, d, dw, dh);
        }

        public void Resize(byte* src, int sw, int sh, byte* dst, int dw, int dh)
        {
            var across = Get(sw, dw);
            var down = Get(sh, dh);
            if (_rows.Length < dw * sh * 4) _rows = GC.AllocateUninitializedArray<byte>(dw * sh * 4, pinned: true);
            fixed (byte* rows = _rows)
            fixed (int* xStart = across.Start, xWeights = across.Weights, yStart = down.Start, yWeights = down.Weights)
            {
                nint s = (nint)src, m = (nint)rows, d = (nint)dst;
                nint xs = (nint)xStart, xw = (nint)xWeights, ys = (nint)yStart, yw = (nint)yWeights;
                int xTaps = across.Taps, yTaps = down.Taps;
                Parallel.For(0, sh, y =>
                {
                    byte* from = (byte*)s + (long)y * sw * 4;
                    uint* to = (uint*)m + (long)y * dw;
                    for (int x = 0; x < dw; x++)
                        to[x] = Sample(from + ((int*)xs)[x] * 4L, 4, (int*)xw + x * xTaps, xTaps);
                });
                Parallel.For(0, dh, y =>
                {
                    byte* from = (byte*)m + (long)((int*)ys)[y] * dw * 4;
                    uint* to = (uint*)d + (long)y * dw;
                    for (int x = 0; x < dw; x++)
                        to[x] = Sample(from + x * 4L, dw * 4, (int*)yw + y * yTaps, yTaps);
                });
            }
        }

        /// <summary>The weighted sum of taps pixels spaced stride bytes apart, all four channels at once.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Sample(byte* p, nint stride, int* weights, int taps)
        {
            var sum = Vector128.Create(1 << (Shift - 1));
            for (int t = 0; t < taps; t++, p += stride)
            {
                var bytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(p)).AsByte();
                sum += Vector128.WidenLower(Vector128.WidenLower(bytes)).AsInt32() * Vector128.Create(weights[t]);
            }
            var clamped = Vector128.Min(Vector128.Max(sum >> Shift, Vector128<int>.Zero), Vector128.Create(255)).AsUInt32();
            var narrow = Vector128.Narrow(clamped, clamped);
            return Vector128.Narrow(narrow, narrow).AsUInt32().ToScalar();
        }

        private Filter Get(int src, int dst)
        {
            if (_filters.TryGetValue((src, dst), out var cached)) return cached;
            double scale = (double)src / dst, stretch = Math.Max(1, scale), support = 2 * stretch;
            int window = (int)Math.Ceiling(support) * 2 + 1, taps = Math.Min(src, window);
            var start = new int[dst];
            var weights = new int[dst * taps];
            var raw = new double[taps];
            for (int i = 0; i < dst; i++)
            {
                double centre = (i + 0.5) * scale;
                int first = (int)Math.Floor(centre - support);
                start[i] = Math.Clamp(first, 0, src - taps);
                Array.Clear(raw);
                for (int s = first; s < first + window; s++)
                {
                    double weight = CatmullRom((s + 0.5 - centre) / stretch);
                    int slot = Math.Clamp(s, 0, src - 1) - start[i];
                    if (weight != 0 && slot >= 0 && slot < taps) raw[slot] += weight;
                }
                double total = raw.Sum();
                int used = 0, largest = 0;
                for (int t = 0; t < taps; t++)
                {
                    used += weights[i * taps + t] = (int)Math.Round(raw[t] / total * (1 << Shift));
                    if (raw[t] > raw[largest]) largest = t;
                }
                weights[i * taps + largest] += (1 << Shift) - used; // flat colour stays exactly flat
            }
            return _filters[(src, dst)] = new Filter(taps, start, weights);
        }

        private static double CatmullRom(double x)
        {
            x = Math.Abs(x);
            if (x < 1) return (1.5 * x - 2.5) * x * x + 1;
            return x < 2 ? ((-0.5 * x + 2.5) * x - 4) * x + 2 : 0;
        }
    }
}
