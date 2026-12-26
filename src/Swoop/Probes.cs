// Optional extras the agent uses when an implementation offers them. Contracts.cs stays the minimum a fake must provide.
using System.Drawing;

namespace Swoop;

/// <summary>Live questions to the UI, used by the risk check just before input is sent.</summary>
public interface IUiProbe
{
    /// <summary>The element with keyboard focus right now, or null when it cannot be told in time.</summary>
    UiElement? Focused();
    /// <summary>What is at a screen point: the innermost element first, then any controls around it. Empty when unknown.</summary>
    IReadOnlyList<UiElement> At(Point screen);
    /// <summary>Input was just sent, so anything read earlier is out of date.</summary>
    void Changed();
}

public interface IWindowProbe
{
    Rectangle? Bounds(nint window);
    /// <summary>Also for windows Windows() does not list, such as Start search and tool popups. "" when unknown.</summary>
    string ProcessName(nint window);
}

public interface ICancellableApps
{
    /// <summary>IApps.Open that stops waiting for the new window, and does not activate it, once cancelled.</summary>
    bool Open(string name, CancellationToken ct, out string result);
}

/// <summary>A small grey picture of a window's monitor, one byte per block of pixels, to tell when it changes.</summary>
public interface IGlance
{
    (Rectangle Bounds, byte[] Cells) Glance(nint window);
}

/// <summary>Waiting for the screen with knowledge of how it looked before the input.</summary>
public interface ISettle
{
    /// <summary>
    /// Samples the window's monitor just before input is sent. Without <paramref name="since"/> (an earlier mark of the
    /// same reply), whatever changed since the last screenshot counts as motion that has nothing to do with us.
    /// </summary>
    object Mark(nint window, object? since);
    /// <param name="start">How long to wait for the screen to begin changing first; zero when no change is expected.</param>
    Task WaitAsync(object mark, TimeSpan min, TimeSpan max, TimeSpan start, Point? pointer, CancellationToken ct);
}
