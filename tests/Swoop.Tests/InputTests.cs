using System.Drawing;
using System.Runtime.InteropServices;
using Swoop.Desktop;
using Event = Swoop.Desktop.InputDriver.InputEvent;

namespace Swoop.Tests;

/// <summary>InputDriver and AppControl. Nothing here sends input, launches or focuses anything.</summary>
public static class InputTests
{
    static readonly Rectangle Desk = new(0, 0, 4480, 1440); // 2560x1440 primary, 1920x1080 to its right

    static string Vks(string combo) => string.Join(",", InputDriver.ParseChord(combo).Select(k => k.Vk.ToString("X2")));

    [Test] public static void ChordsParseInPressOrder()
    {
        Check.Equal("11,10,54", Vks("ctrl+shift+t"));
        Check.Equal("11,10,54", Vks("Ctrl + Shift + T"));
        Check.Equal("0D", Vks("enter"));
        Check.Equal("5B,44", Vks("win+d"));
        Check.Equal("12,73", Vks("alt+f4"));
        Check.Equal("5B", Vks("win"));
        Check.Equal("87", Vks("f24"));
        Check.Equal("22", Vks("Page Down"));
        Check.Equal("22", Vks("page_down"));
        Check.Equal("B3", Vks("playpause"));
        Check.Equal("11,BB", Vks("ctrl++"));
        Check.Equal("11,BD", Vks("ctrl+-"));
        Check.Equal("11,30", Vks("ctrl+0"));
        Check.Equal("10,BF", Vks("?"));
        Check.Equal("11,10,31", Vks("ctrl+shift+!"));
        Check.True(InputDriver.ParseChord("left")[0].Extended);
        Check.True(!InputDriver.ParseChord("a")[0].Extended);
    }

    [Test] public static void UnknownKeysThrowBeforeAnythingIsSent()
    {
        var sent = new List<Event>();
        var driver = new InputDriver(e => { sent.AddRange(e); return e.Length; });
        foreach (var bad in new[] { "", "ctrl+", "ctrl+banana", "f25", "hyper+a" })
        {
            try { driver.Key(bad); Check.True(false, $"'{bad}' was accepted"); }
            catch (ArgumentException) { }
        }
        Check.Equal(0, sent.Count);
    }

    [Test] public static void ChordReleasesInReverse()
    {
        var sent = new List<Event>();
        new InputDriver(e => { sent.AddRange(e); return e.Length; }).Key("ctrl+shift+t");
        Check.Equal("11d,10d,54d,54u,10u,11u",
            string.Join(",", sent.Select(e => $"{e.Data.Key.Vk:X2}{((e.Data.Key.Flags & 2) == 0 ? 'd' : 'u')}")));
    }

    [Test] public static void ModifiersReleasedWhenSendingFails()
    {
        var sent = new List<Event>();
        var driver = new InputDriver(e =>
        {
            sent.AddRange(e);
            return e[0].Data.Key.Vk == 0x54 && (e[0].Data.Key.Flags & 2) == 0 ? 0 : e.Length; // "t" down is blocked
        });
        try { driver.Key("ctrl+t"); Check.True(false, "no error"); }
        catch (InvalidOperationException) { }
        Check.True(sent.Any(e => e.Data.Key.Vk == 0x11 && (e.Data.Key.Flags & 2) != 0), "ctrl left down");
    }

    [Test] public static void TextSplitsIntoRunsAndKeys()
    {
        var parts = InputDriver.SplitText("a\tb\r\nc\nd\r").Select(p => p.Vk == 0 ? p.Text : p.Vk == 9 ? "<T>" : "<E>");
        Check.Equal("a|<T>|b|<E>|c|<E>|d|<E>", string.Join("|", parts));
        Check.Equal(0, InputDriver.SplitText("").Count());
    }

    [Test] public static void SurrogatePairsStayTogether()
    {
        var text = new string('x', 31) + "\U0001F600" + new string('y', 40);
        var chunks = InputDriver.SplitText(text).Select(p => p.Text).ToList();
        Check.Equal(text, string.Concat(chunks));
        Check.True(chunks.All(c => !char.IsHighSurrogate(c[^1]) && !char.IsLowSurrogate(c[0])), "pair was cut");
        Check.True(chunks.All(c => c.Length <= 33));
    }

    [Test] public static void TypingSendsUnicodeDownUpPairs()
    {
        var sent = new List<Event>();
        new InputDriver(e => { sent.AddRange(e); return e.Length; }).TypeText("é\n", CancellationToken.None);
        Check.Equal(4, sent.Count);
        Check.Equal((ushort)'é', sent[0].Data.Key.Scan);
        Check.Equal(4u, sent[0].Data.Key.Flags);
        Check.Equal(6u, sent[1].Data.Key.Flags);
        Check.Equal((ushort)0x0D, sent[2].Data.Key.Vk);
    }

    [Test] public static void CancelledTypingSendsNothing()
    {
        int sent = 0;
        var driver = new InputDriver(e => sent += e.Length);
        try { driver.TypeText("hello", new CancellationToken(true)); Check.True(false, "not cancelled"); }
        catch (OperationCanceledException) { }
        Check.Equal(0, sent);
    }

    [Test] public static void NormalizedPointsLandOnTheSamePixel()
    {
        foreach (var desk in new[] { Desk, new Rectangle(-1920, -200, 4480, 1640) })
        {
            // Windows maps back with (n * size) >> 16.
            for (int x = desk.Left; x < desk.Right; x++)
                Check.Equal(x, desk.X + (int)((long)InputDriver.Normalize(new Point(x, desk.Top), desk).X * desk.Width >> 16), "x");
            for (int y = desk.Top; y < desk.Bottom; y++)
                Check.Equal(y, desk.Y + (int)((long)InputDriver.Normalize(new Point(desk.Left, y), desk).Y * desk.Height >> 16), "y");
        }
    }

    [Test] public static void OffScreenPointsAreClamped()
    {
        Check.Equal(new Point(4479, 0), InputDriver.Clamp(new Point(9000, -5), Desk));
        Check.True(InputDriver.Normalize(new Point(9000, 9000), Desk) is { X: < 65536, Y: < 65536 });
    }

    [Test] public static void InputStructMatchesWin32() =>
        Check.Equal(IntPtr.Size == 8 ? 40 : 28, Marshal.SizeOf<Event>());

    static AppEntry App(string name, string? target = null) => new(name, name + ".lnk", LinkTarget: target);

    static readonly AppEntry[] Menu =
    [
        App("Uninstall Spotify"), App("Spotify"), App("Notepad++", @"C:\n\notepad++.exe"), App("Notepad"),
        App("Google Chrome"), App("Microsoft Edge"), App("Word"), App("WordPad"), App("Visual Studio Code"),
        App("Visual Studio 2022"), App("Python 3.12 Manuals", @"C:\p\python.chm"), App("Python 3.12 (64-bit)"),
        App("Calculator"), App("File Explorer"), App("Command Prompt"), App("Git Help", @"C:\g\index.html"),
        App("Git Bash"), App("Git Website", "https://example.com"), App("Zed", @"C:\zed\unins000.exe"),
        App("Get Help"), App("Roblox Player"), App("Roblox Studio"), App("Discord"), App("Snipping Tool"),
    ];

    static string Pick(string query) => AppControl.Best(query, Menu)?.Name ?? "-";

    [Test] public static void NamesResolveToTheRightApp()
    {
        (string, string)[] cases =
        [
            ("notepad", "Notepad"), ("note pad", "Notepad"), ("notepad++", "Notepad++"), ("chrome", "Google Chrome"),
            ("edge", "Microsoft Edge"), ("word", "Word"), ("vs code", "Visual Studio Code"), ("vscode", "Visual Studio Code"),
            ("visual studio", "Visual Studio 2022"), ("calc", "Calculator"), ("explorer", "File Explorer"),
            ("cmd", "Command Prompt"), ("python", "Python 3.12 (64-bit)"), ("git", "Git Bash"), ("spotify", "Spotify"),
            ("spotifi", "Spotify"), ("discor", "Discord"), ("roblox studio", "Roblox Studio"),
            ("snipping", "Snipping Tool"), ("help", "Get Help"), ("uninstall spotify", "Uninstall Spotify"),
            ("zed", "-"), ("git website", "-"), ("photoshop", "-"), ("a", "-"),
        ];
        var wrong = cases.Where(c => Pick(c.Item1) != c.Item2).Select(c => $"{c.Item1} -> {Pick(c.Item1)}");
        Check.Equal("", string.Join("; ", wrong));
    }

    [Test] public static void PathsUrlsAndCommandsAreRefused()
    {
        foreach (var bad in new[] { @"C:\Windows\System32\cmd.exe", "c:notepad", "https://example.com", "www.example.com",
                     @"\\server\share\a.exe", "cmd /c \"del x\"", "a && b", "x | y", "%comspec%", "/bin/sh", "" })
            Check.True(!AppControl.IsAppName(bad), bad);
        Check.True(AppControl.IsAppName("Notepad++"));
        Check.True(AppControl.IsAppName("Visual Studio Code"));
        Check.Equal("-", Pick("cmd /c del everything"));
    }

    static WindowInfo Win(int handle, string title, string process) => new(handle, title, process, false, false);

    static readonly WindowInfo[] Open =
    [
        Win(1, "Notepad tips - Google Search - Google Chrome", "chrome"),
        Win(2, "Inbox - someone@example.com - Outlook", "olk"),
        Win(3, "Untitled - Notepad", "Notepad"),
        Win(4, "Report.docx - Word", "WINWORD"),
        Win(5, "Downloads - File Explorer", "explorer"),
        Win(6, "main.cs - swoop - Visual Studio Code", "Code"),
    ];

    [Test] public static void RunningAppsAreRecognised()
    {
        nint Running(string name) => AppControl.BestRunning(name, Open)?.Handle ?? 0;
        Check.Equal((nint)3, Running("notepad"));
        Check.Equal((nint)1, Running("chrome"));
        Check.Equal((nint)1, Running("Google Chrome"));
        Check.Equal((nint)4, Running("word"));
        Check.Equal((nint)2, Running("outlook"));
        Check.Equal((nint)5, Running("file explorer"));
        Check.Equal((nint)6, Running("vs code"));
        Check.Equal((nint)0, Running("search"));
        Check.Equal((nint)0, Running("spotify"));
    }

    [Test] public static void FocusMatchesTitleOrApp()
    {
        nint Focus(string what) => AppControl.BestWindow(what, Open)?.Handle ?? 0;
        Check.Equal((nint)2, Focus("Inbox"));
        Check.Equal((nint)4, Focus("report"));
        Check.Equal((nint)3, Focus("notepad"));
        Check.Equal((nint)1, Focus("chrome"));
        Check.Equal((nint)6, Focus("main.cs"));
        Check.Equal((nint)0, Focus("spotify"));
        Check.Equal((nint)0, Focus(""));
    }
}
