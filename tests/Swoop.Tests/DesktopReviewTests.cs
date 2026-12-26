using System.Drawing;
using Swoop.Desktop;
using Event = Swoop.Desktop.InputDriver.InputEvent;

namespace Swoop.Tests;

/// <summary>Input that Windows would silently drop. Nothing here sends input, launches or focuses anything.</summary>
public static class DesktopReviewTests
{
    static string Refusal(Action act)
    {
        try { act(); }
        catch (InvalidOperationException e) { return e.Message; }
        return "";
    }

    [Test] public static void ElevatedTargetRefusesAllInput()
    {
        var sent = new List<Event>();
        var driver = new InputDriver(e => { sent.AddRange(e); return e.Length; }, _ => "Task Manager");
        var at = new Point(5, 5);
        foreach (var act in new Action[]
        {
            () => driver.Move(at), () => driver.Click(at), () => driver.Drag(at, at),
            () => driver.Scroll(at, ScrollDirection.Down, 1), () => driver.TypeText("a", default),
            () => driver.Key("enter"), () => driver.Key("minimize"),
        })
        {
            var message = Refusal(act);
            Check.True(message.Contains("'Task Manager'") && message.Contains("administrator"), $"got '{message}'");
        }
        Check.Equal(0, sent.Count);
    }

    [Test] public static void MouseAsksAboutItsPointAndKeysAboutTheForeground()
    {
        var asked = new List<Point?>();
        var driver = new InputDriver(e => e.Length, at => { asked.Add(at); return null; });
        driver.Click(new Point(3, 4));
        driver.Drag(new Point(1, 1), new Point(2, 2));
        driver.Key("a");
        Check.Equal("3,4;1,1;2,2;fg", string.Join(";", asked.Select(p => p is { } q ? $"{q.X},{q.Y}" : "fg")));
    }

    [Test] public static void TypingStopsWhenEnterBringsUpAnElevatedWindow()
    {
        var sent = new List<Event>();
        bool elevated = false;
        var driver = new InputDriver(e =>
        {
            sent.AddRange(e);
            elevated |= e.Any(x => x.Data.Key.Vk == 0x0D);
            return e.Length;
        }, _ => elevated ? "Admin" : null);
        Check.True(Refusal(() => driver.TypeText("a\nsecret", default)).Length > 0);
        Check.Equal(4, sent.Count); // "a" and Enter, each down and up
    }

    [Test] public static void ChordsWindowsIgnoresFailInsteadOfPretending()
    {
        var sent = new List<Event>();
        var driver = new InputDriver(e => { sent.AddRange(e); return e.Length; });
        Check.True(Refusal(() => driver.Key("ctrl+alt+delete")).Contains("ctrl+alt+delete"));
        Check.True(Refusal(() => driver.Key("win+l")).Contains("win+l"));
        Check.Equal(0, sent.Count);
        driver.Key("ctrl+l");
        driver.Key("win+d");
        Check.Equal(8, sent.Count);
    }

    [Test] public static void OnlyAHigherIntegrityLevelBlocks()
    {
        Check.True(Elevation.Above(0x2000, 0x3000));
        Check.True(!Elevation.Above(0x2000, 0x2000));
        Check.True(!Elevation.Above(0x3000, 0x2000));
        Check.True(!Elevation.Above(0x2000, null));
        Check.True(!Elevation.Above(null, 0x3000));
        Check.True(Elevation.Level((uint)Environment.ProcessId) is >= 0x1000, "own level unreadable");
    }

    [Test] public static void AnElevatedWindowIsSaidFirst()
    {
        var long_ = "focused " + new string('x', 100);
        Check.True(AppControl.WithElevation(long_, true)[..40].Contains("administrator"));
        Check.Equal("focused A", AppControl.WithElevation("focused A", false));
    }

    [Test] public static void AMinimizedForegroundWindowIsNotReady()
    {
        Check.True(AppControl.Ready(7, 7, false));
        Check.True(!AppControl.Ready(7, 7, true));
        Check.True(!AppControl.Ready(8, 7, false));
    }
}
