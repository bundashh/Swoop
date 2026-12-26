using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Swoop.Desktop;

/// <summary>One look at the desktop: screenshot and UI tree in parallel. A part that fails is left empty.</summary>
public sealed class Observer(IScreen screen, IUiTree ui, IApps apps, Settings settings) : IObserver, IUiProbe
{
    private const int FreshMs = 700, AgainMs = 250;
    private readonly Lock _gate = new();
    private (Task<Observation> Task, long At)? _ahead;

    public UiElement? Focused() => (ui as IUiProbe)?.Focused();
    public IReadOnlyList<UiElement> At(System.Drawing.Point screen) => (ui as IUiProbe)?.At(screen) ?? [];

    public void Changed()
    {
        lock (_gate) _ahead = null;
        (ui as IUiProbe)?.Changed();
    }

    /// <summary>Starts a look before it is asked for (the owner is still speaking). The next Observe takes it if fresh.</summary>
    public void Prefetch()
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            if (_ahead is { } a && now - a.At < AgainMs) return;
            _ahead = (Task.Run(() => Read(new())), now);
        }
    }

    public Observation Observe(ObserveOptions? options = null)
    {
        (Task<Observation> Task, long At)? ahead;
        lock (_gate) (ahead, _ahead) = (_ahead, null);
        if (ahead is { } a && Environment.TickCount64 - a.At < FreshMs)
        {
            var early = a.Task.GetAwaiter().GetResult();
            if (early.Window == Try(() => apps.ForegroundWindow, 0)) return early;
        }
        return Read(options ?? new());
    }

    private Observation Read(ObserveOptions options)
    {
        var clock = Stopwatch.StartNew();
        nint window = Try(() => apps.ForegroundWindow, 0);

        // The tree goes to a pool (MTA) thread, which UI Automation prefers over a UI thread.
        var budget = TimeSpan.FromMilliseconds(settings.ElementBudgetMs);
        var tree = options.Elements && window != 0
            ? Task.Run(() => Try(() => ui.Read(window, screen.MonitorBounds(window), settings.MaxElements, budget), []))
            : null;

        var shot = options.Screenshot
            ? Try<ScreenShot?>(() => screen.Capture(window, settings.ImageMaxEdge, settings.JpegQuality), null)
            : null;
        if (settings.SaveShots && shot != null) Try(() => Save(shot), false);
        var windows = Try(apps.Windows, []);
        var info = windows.FirstOrDefault(w => w.Handle == window);

        // A hung app can block UI Automation far past its budget; go on without the elements then.
        var left = budget + TimeSpan.FromSeconds(1) - clock.Elapsed;
        var elements = tree != null && tree.Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero) ? tree.Result : [];

        return new Observation(window, info?.Title ?? Title(window), info?.ProcessName ?? ProcessName(window),
            shot, elements, windows, clock.Elapsed);
    }

    private static bool Save(ScreenShot shot)
    {
        Directory.CreateDirectory(Ui.FileLog.Folder);
        File.WriteAllBytes(Path.Combine(Ui.FileLog.Folder, $"shot-{DateTime.Now:yyyyMMdd-HHmmss-fff}.jpg"), shot.Jpeg);
        return true;
    }

    private static T Try<T>(Func<T> get, T fallback)
    {
        try { return get(); }
        catch (Exception e)
        {
            Debug.WriteLine($"observe: {e.Message}");
            return fallback;
        }
    }

    // Dialogs and popups can be in the foreground without being in the window list.
    private static unsafe string Title(nint window)
    {
        if (window == 0) return "";
        char* text = stackalloc char[256];
        int length = GetWindowTextW(window, text, 256);
        return new string(text, 0, Math.Max(0, length));
    }

    private static string ProcessName(nint window)
    {
        if (window == 0 || GetWindowThreadProcessId(window, out int id) == 0) return "";
        return Try(() =>
        {
            using var process = Process.GetProcessById(id);
            return process.ProcessName;
        }, "");
    }

    [DllImport("user32.dll")] private static extern unsafe int GetWindowTextW(nint window, char* text, int max);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(nint window, out int processId);
}
