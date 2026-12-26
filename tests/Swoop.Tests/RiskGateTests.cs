using System.Drawing;
using Swoop.Agent;

namespace Swoop.Tests;

public static class RiskGateTests
{
    static UiElement El(string role, string name, bool focused = false, bool password = false, Rectangle? bounds = null, int id = 1) =>
        new(id, role, name, null, bounds ?? new Rectangle(100, 100, 80, 30), Focused: focused, IsPassword: password);

    static Observation Obs(string process = "chrome", string title = "Page - Google Chrome", ScreenShot? shot = null, params UiElement[] elements) =>
        new(1, title, process, shot, elements, [], TimeSpan.Zero);

    static string? Click(UiElement e, string process = "chrome", string title = "Page - Google Chrome") =>
        RiskGate.Reason(new ClickAction(Target.Id(e.Id)), e, Obs(process, title, null, e));

    static string? Key(string combo, UiElement? focused = null, string process = "chrome", string title = "Page - Google Chrome") =>
        RiskGate.Reason(new KeyAction(combo), null, Obs(process, title, null, focused == null ? [] : [focused with { Focused = true }]));

    static string? Type(string text, UiElement? focused = null, string process = "chrome", string title = "Page - Google Chrome") =>
        RiskGate.Reason(new TypeAction(text), null, Obs(process, title, null, focused == null ? [] : [focused with { Focused = true }]));

    static void All(bool expected, params (string What, string? Reason)[] rows)
    {
        var bad = rows.Where(r => (r.Reason != null) != expected).Select(r => $"\n  {r.What}: {r.Reason ?? "(no reason)"}").ToList();
        Check.True(bad.Count == 0, (expected ? "should ask:" : "should not ask:") + string.Concat(bad));
    }

    [Test]
    public static void RiskyClicks()
    {
        string[] names = ["Send", "Send (Ctrl+Enter)", "Submit", "Post", "Post reply", "Publish", "Delete", "Delete forever", "Move to Recycle Bin",
            "Remove account", "Empty Recycle Bin", "Format...", "Format disk", "Uninstall", "Install", "Install now", "Buy now", "Pay $12.99",
            "Place your order", "Complete purchase", "Order", "Transfer money", "Sign out", "Log out", "Logout", "Shut down", "Restart",
            "Don't save", "Discard", "Clear browsing data", "Reply and send"];
        All(true, names.Select(n => (n, Click(El("Button", n)))).ToArray());
        All(true,
            ("menu item", Click(El("MenuItem", "Delete"))), ("link", Click(El("Hyperlink", "Sign out"))),
            ("row", Click(El("ListItem", "Uninstall"))), ("control type prefix", Click(El("ControlType.Button", "Send"))),
            ("long button", Click(El("Button", "Delete the conversation with Sam and everyone else in this group"))),
            ("explorer format", Click(El("Button", "Format"), "explorer", "This PC")),
            ("store get", Click(El("Button", "Get"), "ApplicationFrameHost", "Microsoft Store")));
    }

    [Test]
    public static void OrdinaryClicks()
    {
        string[] names = ["File", "Search", "New post", "Posts", "Sent", "Sender", "Post options", "Installed apps", "Sort order", "Order history",
            "Best Buy", "Purchase history", "Remove filter", "Close", "Close tab", "Save", "OK", "Yes", "Continue", "Reply", "Compose",
            "Add to cart", "Proceed to checkout", "Format", "Format Painter", "Empty", "Recycle Bin", "Next", "Back", ""];
        All(false, names.Where(n => n != "Format").Select(n => (n, Click(El("Button", n)))).ToArray());
        All(false,
            ("format menu", Click(El("MenuItem", "Format"), "notepad", "a - Notepad")),
            ("send to submenu", Click(El("MenuItem", "Send to"), "explorer", "Downloads")),
            ("headline link", Click(El("Hyperlink", "How to delete your Facebook account"))),
            ("email row", Click(El("ListItem", "Your order has shipped, pay nothing more"))),
            ("row mentioning send", Click(El("ListItem", "Please send help"))),
            ("message box", Click(El("Edit", "Send a message"))),
            ("delete tab", Click(El("TabItem", "Delete user - Admin"))),
            ("checkbox", Click(El("CheckBox", "Also delete cached files"))), ("radio", Click(El("radio", "Delete after send"))),
            ("right click", RiskGate.Reason(new ClickAction(Target.Id(1), MouseButton.Right), El("Button", "Delete"), Obs())),
            ("hover", RiskGate.Reason(new HoverAction(Target.Id(1)), El("Button", "Delete"), Obs())),
            ("scroll", RiskGate.Reason(new ScrollAction(ScrollDirection.Down), null, Obs())),
            ("done", RiskGate.Reason(new DoneAction("x"), null, Obs())));
    }

    [Test]
    public static void PointClicksUseTheElementUnderThem()
    {
        // Second monitor at x=2560, shown at half size.
        var shot = new ScreenShot([], new Rectangle(2560, 0, 1920, 1080), new Size(960, 540));
        var pane = El("Pane", "Delete", bounds: new Rectangle(2560, 0, 1920, 1080), id: 1);
        var send = El("Button", "Send", bounds: new Rectangle(2760, 200, 100, 40), id: 2);
        var icon = El("Image", "", bounds: new Rectangle(2770, 210, 20, 20), id: 3);
        var obs = Obs("chrome", "Mail", shot, pane, send, icon);
        string? At(int x, int y) => RiskGate.Reason(new ClickAction(Target.At(x, y)), null, obs);
        All(true, ("on Send", At(140, 110)), ("icon inside Send", At(110, 110)));
        All(false, ("empty space", At(500, 400)));
        All(true, ("id without target", RiskGate.Reason(new ClickAction(Target.Id(2)), null, obs)));
        All(false, ("no screenshot", RiskGate.Reason(new ClickAction(Target.At(140, 110)), null, Obs(elements: send))));
    }

    [Test]
    public static void ConfirmationDialogs()
    {
        var yes = El("Button", "Yes");
        var question = El("Text", "Are you sure you want to permanently delete this file?", id: 2);
        All(true,
            ("yes on delete dialog", Click(yes, "explorer", "Delete File")),
            ("yes under question", RiskGate.Reason(new ClickAction(Target.Id(1)), yes, Obs("app", "App", null, yes, question))),
            ("enter on delete dialog", Key("enter", yes, "explorer", "Delete Multiple Items")),
            ("enter with no focus", Key("enter", null, "explorer", "Delete Folder")),
            ("start format", Click(El("Button", "Start"), "explorer", "Format USB Drive (E:)")),
            ("unknown point", RiskGate.Reason(new ClickAction(Target.At(5, 5)), null, Obs("explorer", "Delete File"))));
        All(false,
            ("enter on cancel", Key("enter", El("Button", "Cancel"), "explorer", "Delete File")),
            ("ok in format cells", Click(El("Button", "OK"), "excel", "Format Cells")),
            ("enter editing delete.txt", Key("enter", El("Document", "Text Editor"), "notepad", "delete.txt - Notepad")),
            ("outlook deleted items", Key("enter", null, "outlook", "Deleted Items - Outlook")),
            ("web page titled delete", Click(yes, "chrome", "Delete key - Wikipedia - Google Chrome")));
    }

    [Test]
    public static void RiskyKeys()
    {
        var chat = El("Edit", "Message #general");
        var doc = El("Document", "Text Editor");
        All(true,
            ("win+r", Key("win+r")), ("win+r alias", Key("LWin+R")), ("shift+delete", Key("shift+delete", null, "explorer", "Docs")),
            ("delete file", Key("delete", El("ListItem", "report.docx"), "explorer", "Docs")),
            ("delete mail", Key("delete", null, "outlook", "Inbox - Outlook")),
            ("alt+f4 unsaved", Key("alt+f4", doc, "notepad", "*notes - Notepad")),
            ("alt+f4 word", Key("alt+f4", null, "winword", "Report - Word")),
            ("alt+f4 desktop", Key("alt+f4", null, "explorer", "Program Manager")),
            ("ctrl+w unsaved", Key("ctrl+w", null, "Code", "● main.cs - proj - Visual Studio Code")),
            ("enter in chat", Key("enter", chat)), ("enter in discord", Key("enter", El("Edit", "#general"), "Discord", "general")),
            ("ctrl+enter gmail", Key("ctrl+enter", El("Edit", "Body"), "chrome", "Inbox - Gmail - Google Chrome")),
            ("alt+s outlook", Key("alt+s", null, "OUTLOOK", "Report - Message")),
            ("enter in slack, field unknown", Key("enter", null, "slack", "Slack")),
            ("enter on Send", Key("enter", El("Button", "Send"))), ("space on Delete", Key("space", El("Button", "Delete"))),
            ("enter in terminal", Key("enter", null, "WindowsTerminal", "PowerShell")),
            ("paste in terminal", Key("ctrl+v", null, "cmd", "Command Prompt")),
            ("enter in vs code terminal", Key("enter", El("Edit", "Terminal 1, pwsh"), "Code", "proj - Visual Studio Code")),
            ("enter in run", Key("enter", El("Edit", "Open:"), "explorer", "Run")));
    }

    [Test]
    public static void OrdinaryKeys()
    {
        var search = El("Edit", "Search messages");
        var doc = El("Document", "Text Editor");
        All(false,
            ("ctrl+w tab", Key("ctrl+w")), ("ctrl+w starred page", Key("ctrl+w", null, "chrome", "* My page - Google Chrome")),
            ("alt+f4 browser", Key("alt+f4")), ("alt+f4 calculator", Key("alt+f4", null, "ApplicationFrameHost", "Calculator")),
            ("enter in search", Key("enter", search, "slack", "Slack")), ("enter in address", Key("enter", El("Edit", "Address and search bar"))),
            ("enter in doc", Key("enter", doc, "notepad", "a - Notepad")), ("shift+enter in chat", Key("shift+enter", El("Edit", "Message Sam"))),
            ("enter on a link", Key("enter", El("Hyperlink", "Home"))), ("delete text", Key("delete", doc, "notepad", "a - Notepad")),
            ("delete in rename", Key("delete", El("Edit", "report"), "explorer", "Docs")),
            ("ctrl+t", Key("ctrl+t")), ("ctrl+s", Key("ctrl+s", doc, "winword", "Report - Word")), ("esc", Key("esc", null, "cmd", "cmd")),
            ("ctrl+c in terminal", Key("ctrl+c", null, "pwsh", "pwsh")), ("win+d", Key("win+d")), ("volume", Key("volumeup")),
            ("ctrl+plus", Key("ctrl+plus")), ("ctrl+enter editor", Key("ctrl+enter", doc, "devenv", "proj - Visual Studio")));
    }

    [Test]
    public static void Typing()
    {
        var password = El("Edit", "Enter it here", password: true);
        var box = El("Edit", "Search");
        All(true,
            ("password", Type("hunter2", password)), ("password by name", Type("x", El("Edit", "Password"))),
            ("password key", Key("a", password)), ("password paste", Key("ctrl+v", password)),
            ("password as target", RiskGate.Reason(new TypeAction("x"), password, Obs())),
            ("terminal", Type("dir", null, "WindowsTerminal", "PowerShell")), ("run box", Type("cmd", El("ComboBox", "Open:"), "explorer", "Run")),
            ("newline sends", Type("hi\n", El("Edit", "Message #general"))),
            ("newline on button", Type("\n", El("Button", "Submit"))));
        All(false,
            ("search", Type("cats\n", box)), ("search passwords", Type("x", El("Edit", "Search passwords"))),
            ("target field wins over stale focus", RiskGate.Reason(new TypeAction("bob"), El("Edit", "Email"), Obs(elements: password with { Focused = true }))),
            ("document", Type("line one\nline two", El("Document", "Text Editor"), "notepad", "a - Notepad")),
            ("message without enter", Type("hello", El("Edit", "Message #general"))),
            ("tab in password form", Key("tab", password)), ("nothing focused", Type("hello")));
        Check.True(Type("x", password)!.Contains("password", StringComparison.OrdinalIgnoreCase), "says why");
    }

    [Test]
    public static void EverySpellingTheDriverAcceptsIsGated()
    {
        var password = El("Edit", "x", password: true);
        All(true,
            ("shift+ins in terminal", Key("shift+ins", null, "cmd", "cmd")), ("shift+ins in password", Key("shift+ins", password)),
            ("ent-er", Key("ent-er", null, "cmd", "cmd")), ("l-win+r", Key("l-win+r")), ("win + R", Key("Win+R")),
            ("ctrl+shift+v", Key("ctrl+shift+v", null, "WindowsTerminal", "PowerShell")),
            ("space_bar on Delete", Key("space_bar", El("Button", "Delete"))),
            ("space typed on Delete", Type(" ", El("Button", "Delete"))));
        All(false, ("nonsense", Key("blorp")), ("minimize", Key("minimize")));
    }

    [Test]
    public static void CommandsTypedIntoAddressBarsAndStartSearch()
    {
        var address = El("Edit", "Address Bar");
        var search = El("Edit", "Search box");
        All(true,
            ("cmd in explorer", Type("cmd /c del /q *.*\n", address, "explorer", "Docs")),
            ("powershell in start", Type("powershell -c Remove-Item x\n", search, "SearchHost", "Search")),
            ("shutdown alone", Type("shutdown\n", address, "explorer", "Docs")),
            ("a script by path", Type(@"C:\Users\me\Downloads\x.bat" + "\n", address, "explorer", "Docs")),
            ("start menu, focus unknown", Type("mshta http://x/y.hta\n", null, "StartMenuExperienceHost", "Start")),
            ("enter on a typed command", RiskGate.Reason(new KeyAction("enter"), search, Obs("SearchHost", "Search", null, search), "reg delete HKCU\\x /f")),
            ("enter on what the box holds", Key("enter", address with { Value = "cmd /k whoami" }, "explorer", "Docs")));
        All(false,
            ("folder", Type(@"C:\Users\me\Documents" + "\n", address, "explorer", "Docs")),
            ("app name", Type("notepad\n", search, "SearchHost", "Search")),
            ("just cmd", Type("cmd\n", search, "SearchHost", "Search")),
            ("words", Type("wi-fi settings\n", search, "SearchHost", "Search")),
            ("web address bar", Type("reg flags in dating\n", El("Edit", "Address and search bar"))),
            ("no enter yet", Type("cmd /c x", search, "SearchHost", "Search")),
            ("enter on a folder", Key("enter", address with { Value = @"C:\Users" }, "explorer", "Docs")));
    }

    [Test]
    public static void TheOwnerSeesReasonAndTargetFirst()
    {
        var text = string.Concat(Enumerable.Repeat("Hello there everyone. ", 20)) + "see you\n";
        var shown = Messages.Confirmation(new TypeAction(text), El("Edit", "Message #general"), "Enter here sends the message.");
        var lines = shown.Split('\n');
        Check.Equal("Enter here sends the message.", lines[0]);
        Check.Equal("type into Edit \"Message #general\":", lines[1]);
        Check.True(lines[2].StartsWith("\"Hello there") && lines[2].Contains(" … ") && lines[2].EndsWith($"see you\\n\" ({text.Length} characters)"), lines[2]);
        Check.True(shown.Length < 260, $"{shown.Length}");
    }

    [Test]
    public static void OpenAndDrag()
    {
        All(true, ("uninstaller", RiskGate.Reason(new OpenAction("Uninstall Python"), null, Obs())));
        All(false, ("notepad", RiskGate.Reason(new OpenAction("notepad"), null, Obs())));
        var shot = new ScreenShot([], new Rectangle(0, 0, 1000, 1000), new Size(1000, 1000));
        var bin = El("ListItem", "Recycle Bin", bounds: new Rectangle(0, 0, 80, 80), id: 2);
        var file = El("ListItem", "a.txt", bounds: new Rectangle(200, 0, 80, 80), id: 1);
        var obs = Obs("explorer", "Program Manager", shot, file, bin);
        All(true, ("to bin", RiskGate.Reason(new DragAction(Target.Id(1), Target.At(20, 20)), null, obs)));
        All(false, ("elsewhere", RiskGate.Reason(new DragAction(Target.Id(1), Target.At(500, 500)), null, obs)));
    }
}
