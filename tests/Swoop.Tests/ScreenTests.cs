using System.Drawing;
using Swoop.Desktop;

namespace Swoop.Tests;

// Fakes and synthetic buffers only: nothing here touches the real desktop.
public static class ScreenTests
{
    [Test]
    public static void FitCapsTheLongEdge()
    {
        Check.Equal(new Size(1366, 768), Imaging.Fit(new Size(2560, 1440), 1366));
        Check.Equal(new Size(768, 1366), Imaging.Fit(new Size(1440, 2560), 1366));
        Check.Equal(new Size(800, 600), Imaging.Fit(new Size(800, 600), 1366));
    }

    private static byte[] Resize(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        new Imaging.Resizer().Resize(src, sw, sh, dst, dw, dh);
        return dst;
    }

    [Test]
    public static void ResizeKeepsFlatColourExactly()
    {
        var src = new byte[257 * 131 * 4];
        for (int i = 0; i < src.Length; i += 4) (src[i], src[i + 1], src[i + 2], src[i + 3]) = (10, 130, 250, 255);
        var dst = Resize(src, 257, 131, 137, 70);
        for (int i = 0; i < dst.Length; i += 4)
            Check.True(dst[i] == 10 && dst[i + 1] == 130 && dst[i + 2] == 250, $"pixel {i / 4} changed");
    }

    [Test]
    public static void ResizeKeepsEdgesInPlace()
    {
        // Left half black, right half white, halved: the edge stays in the middle and stays sharp.
        var src = new byte[64 * 8 * 4];
        for (int y = 0; y < 8; y++)
            for (int x = 32; x < 64; x++)
                src.AsSpan((y * 64 + x) * 4, 4).Fill(255);
        var dst = Resize(src, 64, 8, 32, 4);
        Check.True(dst[14 * 4] < 10, "left of the edge should be black");
        Check.True(dst[17 * 4] > 245, "right of the edge should be white");
    }

    [Test]
    public static void ResizeOfTinySourceDoesNotOverrun()
    {
        var src = new byte[3 * 2 * 4];
        src.AsSpan().Fill(77);
        Check.True(Resize(src, 3, 2, 2, 1).All(b => b == 77));
    }

    [Test]
    public static void ThumbnailAveragesBlocks()
    {
        var src = new byte[16 * 8 * 4];
        for (int y = 0; y < 8; y++) src.AsSpan((y * 16 + 8) * 4, 8 * 4).Fill(200);
        var thumb = Imaging.Thumbnail(src, 16, 8);
        Check.Equal(2, thumb.Length);
        Check.Equal((byte)0, thumb[0]);
        Check.Equal((byte)200, thumb[1]);
    }

    private static byte[] Thumb(int changed)
    {
        var t = new byte[320 * 180];
        t.AsSpan(0, changed).Fill(100);
        return t;
    }

    [Test]
    public static void SmallChangesCountAsStill()
    {
        Check.True(Imaging.Similar(Thumb(0), Thumb(8)), "a caret or clock digit");
        Check.True(!Imaging.Similar(Thumb(0), Thumb(100)), "a new panel");
        Check.True(!Imaging.Similar(Thumb(0), new byte[10]), "a different size");
    }

    [Test]
    public static void StableAfterTwoMatches()
    {
        var tracker = new Imaging.StableTracker();
        Check.True(!tracker.Add(Thumb(0)));
        Check.True(!tracker.Add(Thumb(0)));
        Check.True(tracker.Add(Thumb(5)), "third sample matches");
        Check.True(!tracker.Add(Thumb(500)), "a change restarts the run");
        Check.True(!tracker.Add(Thumb(500)));
        Check.True(tracker.Add(Thumb(500)));
    }

    /// <summary>A 320x180 thumbnail with a 40x20 "video" whose picture changes every time, over a given page shade.</summary>
    private static byte[] Playing(int frame, byte page = 0)
    {
        var t = new byte[320 * 180];
        t.AsSpan().Fill(page);
        for (int y = 100; y < 120; y++) t.AsSpan(y * 320 + 100, 40).Fill((byte)(frame * 60 % 250 + 3));
        return t;
    }

    [Test]
    public static void AVideoDoesNotHoldUpTheWaitForLong()
    {
        var tracker = new Imaging.StableTracker();
        int frame = 0;
        while (frame < 40 && !tracker.Add(Playing(frame))) frame++;
        Check.True(frame is >= 9 and <= 14, $"stable after {frame} samples");
        Check.True(!tracker.Add(Playing(++frame, page: 200)), "a new page is still a change");

        var moving = Imaging.Motion(Playing(0), Playing(1), 320)!;
        var told = new Imaging.StableTracker(moving);
        Check.True(!told.Add(Playing(2)) && !told.Add(Playing(3)) && told.Add(Playing(4)), "motion seen beforehand is ignored at once");
    }

    [Test]
    public static void MotionIsNotTheChangeBeingWaitedFor()
    {
        var moving = Imaging.Motion(Playing(0), Playing(1), 320);
        Check.True(!Imaging.Changed(Playing(1), Playing(2), moving, 320, default), "only the video");
        Check.True(Imaging.Changed(Playing(1), Playing(2, page: 200), moving, 320, default), "the page");
        var hover = Playing(1);
        for (int y = 10; y < 16; y++) hover.AsSpan(y * 320 + 10, 20).Fill(90);
        Check.True(!Imaging.Changed(Playing(1), hover, moving, 320, new Rectangle(5, 8, 30, 10)), "a highlight under the pointer");
        Check.True(Imaging.Changed(Playing(1), hover, moving, 320, default));
        Check.True(Imaging.Motion(Playing(0), Playing(0), 320) == null, "nothing moving");
        Check.True(Imaging.Motion(Playing(0), Playing(0, page: 200), 320) == null, "everything changed: ignore nothing");
    }

    [Test]
    public static void MarkerStaysInsideThePicture()
    {
        var pixels = new byte[20 * 10 * 4];
        Imaging.DrawMarker(pixels, new Size(20, 10), new Point(0, 9), 7);
        Check.True(pixels.Any(b => b != 0), "something drawn");
        Check.Equal((byte)0, pixels[(9 * 20) * 4 + 2], "the hot spot itself stays clear");
    }

    private sealed class FakeScreen(bool fail = false) : IScreen
    {
        public ScreenShot Capture(nint window, int maxEdge, int jpegQuality) => fail
            ? throw new InvalidOperationException("locked")
            : new ScreenShot([1], new Rectangle(0, 0, 100, 100), new Size(100, 100));
        public Rectangle MonitorBounds(nint window) => new(0, 0, 100, 100);
        public Task WaitForStableAsync(nint window, TimeSpan min, TimeSpan max, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeUi(Func<IReadOnlyList<UiElement>> read) : IUiTree
    {
        public IReadOnlyList<UiElement> Read(nint window, Rectangle monitor, int maxElements, TimeSpan budget) => read();
    }

    private sealed class FakeApps(nint foreground) : IApps
    {
        public IReadOnlyList<WindowInfo> Windows() => [new WindowInfo(42, "Notes", "notepad", true, false)];
        public nint ForegroundWindow => foreground;
        public bool Open(string name, out string result) { result = ""; return false; }
        public bool Focus(string titleOrApp, out string result) { result = ""; return false; }
    }

    private static readonly UiElement Button = new(1, "button", "OK", null, new Rectangle(1, 1, 10, 10));

    [Test]
    public static void ObserveCombinesTheParts()
    {
        var seen = new Observer(new FakeScreen(), new FakeUi(() => [Button]), new FakeApps(42), new Settings()).Observe();
        Check.Equal("Notes", seen.WindowTitle);
        Check.Equal("notepad", seen.ProcessName);
        Check.Equal(1, seen.Elements.Count);
        Check.Equal(1, seen.Windows.Count);
        Check.True(seen.Shot != null);
    }

    [Test]
    public static void ObserveHonoursOptions()
    {
        var seen = new Observer(new FakeScreen(), new FakeUi(() => [Button]), new FakeApps(42), new Settings())
            .Observe(new ObserveOptions(Screenshot: false, Elements: false));
        Check.True(seen.Shot == null);
        Check.Equal(0, seen.Elements.Count);
    }

    [Test]
    public static void ObserveSurvivesAVanishedWindow()
    {
        var ui = new FakeUi(() => throw new ArgumentException("window is gone"));
        var seen = new Observer(new FakeScreen(fail: true), ui, new FakeApps(0x7FFF0001), new Settings()).Observe();
        Check.True(seen.Shot == null);
        Check.Equal(0, seen.Elements.Count);
        Check.Equal("", seen.WindowTitle);
    }

    [Test]
    public static void ObserveGivesUpOnAHungTree()
    {
        using var release = new ManualResetEventSlim();
        var ui = new FakeUi(() => { release.Wait(TimeSpan.FromSeconds(10)); return [Button]; });
        var seen = new Observer(new FakeScreen(), ui, new FakeApps(42), new Settings { ElementBudgetMs = 50 }).Observe();
        release.Set();
        Check.Equal(0, seen.Elements.Count);
        Check.True(seen.Took < TimeSpan.FromSeconds(3), $"took {seen.Took}");
    }

    [Test]
    public static void ObserveTakesAPrefetchedLookOnce()
    {
        int reads = 0;
        var ui = new FakeUi(() => { Interlocked.Increment(ref reads); return [Button]; });
        var observer = new Observer(new FakeScreen(), ui, new FakeApps(42), new Settings());
        observer.Prefetch();
        observer.Prefetch();   // too soon after the first to start another
        Check.Equal(1, observer.Observe().Elements.Count);
        Check.Equal(1, reads);
        observer.Observe();
        Check.Equal(2, reads);
    }
}
