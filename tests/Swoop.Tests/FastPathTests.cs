using Swoop.Agent;

namespace Swoop.Tests;

public static class FastPathTests
{
    // Renders the actions without the trailing DoneAction, so the table stays readable.
    static string Show(IReadOnlyList<AgentAction>? actions)
    {
        if (actions == null) return "null";
        Check.True(actions[^1] is DoneAction { Answer.Length: > 0 and < 60 }, "must end with a short done");
        return string.Join(" ; ", actions.Take(actions.Count - 1).Select(a => a switch
        {
            KeyAction k => "key " + k.Combo,
            ScrollAction s => $"scroll {s.Direction.ToString().ToLowerInvariant()} {s.Notches}",
            TypeAction t => "type " + t.Text,
            OpenAction o => "open " + o.App,
            FocusAction f => "focus " + f.Window,
            _ => a.ToString()!,
        }));
    }

    static void Table(params (string Said, string Expected)[] rows)
    {
        var bad = rows.Select(r => (r.Said, r.Expected, Got: Show(FastPath.TryParse(r.Said)))).Where(r => r.Got != r.Expected)
            .Select(r => $"\n  '{r.Said}': expected <{r.Expected}> got <{r.Got}>").ToList();
        Check.True(bad.Count == 0, string.Concat(bad));
    }

    [Test]
    public static void Commands() => Table(
        ("scroll down", "scroll down 3"), ("Scroll up.", "scroll up 3"), ("scroll down a bit", "scroll down 2"),
        ("scroll a little bit up", "scroll up 2"), ("scroll down a lot", "scroll down 10"), ("scroll way down", "scroll down 10"),
        ("scroll down more", "scroll down 3"), ("Hey Swoop, can you scroll down, please?", "scroll down 3"),
        ("close tab", "key ctrl+w"), ("Close this tab.", "key ctrl+w"), ("could you close the tab for me", "key ctrl+w"),
        ("new tab", "key ctrl+t"), ("open a new tab", "key ctrl+t"), ("reopen tab", "key ctrl+shift+t"),
        ("next tab", "key ctrl+tab"), ("previous tab", "key ctrl+shift+tab"), ("switch to the next tab", "key ctrl+tab"),
        ("go back", "key alt+left"), ("Go forward!", "key alt+right"), ("refresh", "key f5"), ("reload the page", "key f5"),
        ("copy", "key ctrl+c"), ("copy that", "key ctrl+c"), ("paste", "key ctrl+v"), ("um, paste it here please", "key ctrl+v"),
        ("undo", "key ctrl+z"), ("redo", "key ctrl+y"), ("select all", "key ctrl+a"), ("save", "key ctrl+s"),
        ("Okay, save this file.", "key ctrl+s"), ("minimize", "key minimize"), ("minimize this window", "key minimize"),
        ("show desktop", "key win+d"), ("show me the money", "null"),
        ("volume up", "key volumeup ; key volumeup ; key volumeup"), ("turn the volume down", "key volumedown ; key volumedown ; key volumedown"),
        ("mute", "key volumemute"), ("pause", "key playpause"), ("play", "key playpause"),
        ("zoom in", "key ctrl+plus"), ("zoom out", "key ctrl+minus"));

    [Test]
    public static void PressKeys() => Table(
        ("press enter", "key enter"), ("Press Enter.", "key enter"), ("hit escape", "key esc"), ("press the tab key", "key tab"),
        ("press control c", "key ctrl+c"), ("press ctrl+shift+t", "key ctrl+shift+t"), ("press control plus shift plus n", "key ctrl+shift+n"),
        ("press alt f4", "key alt+f4"), ("press Ctrl-L", "key ctrl+l"), ("press page down", "key pagedown"), ("press the space bar", "key space"),
        ("press the up arrow", "key up"), ("press f5", "key f5"), ("press the windows key", "key win"), ("press windows d", "key win+d"),
        ("press the enter button", "key enter"), ("press the a key", "key a"),
        ("press the submit button", "null"), ("press the delete button", "null"), ("press the a button", "null"),
        ("press play", "null"), ("press control", "null"), ("press enter and then tab", "null"), ("press tab twice", "null"),
        ("press and hold shift", "null"), ("press the red one", "null"), ("press f13", "null"), ("press enter on the send button", "null"));

    [Test]
    public static void TypeText() => Table(
        ("type hello", "type hello"), ("Type Hello World.", "type Hello World"), ("please type see you soon", "type see you soon"),
        ("write good morning", "type good morning"), ("type: hello, how are you?", "type hello, how are you?"),
        ("type \"a plan and then some\"", "type a plan and then some"), ("Type \"hello\".", "type hello"),
        ("type thank you", "type thank you"), ("type yes please", "type yes please"), ("type hello, please.", "type hello"),
        ("type wait...", "type wait..."), ("type bob@example.com", "type bob@example.com"),
        ("type", "null"), ("type hello and press enter", "null"), ("type hi then send it", "null"), ("type hello, press enter", "null"),
        ("type a reply saying thanks", "null"), ("write an email to Bob", "null"), ("write a poem about cats", "null"),
        ("write code that sorts a list", "null"), ("write back to her", "null"), ("write John an email", "null"),
        ("type my address", "null"), ("type it", "null"), ("type that", "null"), ("type in the search box", "null"),
        ("type hello in notepad", "null"), ("type cats into google", "null"), ("type up my notes", "null"),
        ("type the password", "null"), ("write something nice", "null"), ("type \"x\" and \"y\"", "null"));

    [Test]
    public static void OpenAndSwitch() => Table(
        ("open notepad", "open notepad"), ("Open Notepad.", "open Notepad"), ("launch Spotify", "open Spotify"),
        ("open up chrome", "open chrome"), ("can you open the calculator app", "open calculator"), ("open the file explorer", "open file explorer"),
        ("open visual studio code", "open visual studio code"), ("launch task manager", "open task manager"),
        ("open the settings, please", "open settings"), ("swoop, open obs", "open obs"), ("open notepad++", "open notepad++"),
        ("switch to chrome", "focus chrome"), ("switch back to Discord", "focus Discord"), ("switch to the Spotify app", "focus Spotify"),
        ("open it", "null"), ("open that", "null"), ("open the second email", "null"), ("open the first one", "null"),
        ("open notepad and type hi", "null"), ("open notepad, type hi", "null"), ("open notepad. open paint", "null"),
        ("open the invoice", "null"), ("open my documents", "null"), ("open downloads", "null"), ("open youtube", "null"),
        ("open youtube.com", "null"), ("open a new window", "null"), ("open the menu", "null"), ("open the link", "null"),
        ("open reply", "null"), ("open chrome on the other screen", "null"), ("open the email from Sam", "null"),
        ("switch to dark mode", "null"), ("switch to the other window", "null"), ("switch to private browsing", "null"),
        ("start the video", "null"), ("open", "null"));

    [Test]
    public static void LeftToTheModel() => Table(
        ("", "null"), ("   ", "null"), ("hey swoop", "null"), ("please", "null"), ("thank you", "null"),
        ("close it", "null"), ("close this", "null"), ("close the tab about cats", "null"), ("close all tabs", "null"),
        ("close the window", "null"), ("scroll down to the comments", "null"), ("scroll down and click subscribe", "null"),
        ("go back to the inbox", "null"), ("copy the link", "null"), ("copy it to notepad", "null"), ("save it as report", "null"),
        ("delete this", "null"), ("send it", "null"), ("click the button", "null"), ("don't close the tab", "null"),
        ("new tab and go to reddit", "null"), ("mute Dave", "null"), ("play despacito", "null"), ("what time is it", "null"),
        ("undo that and try the other one", "null"), ("refresh my memory", "null"), ("no, not that", "null"),
        (new string('a', 400), "null"));
}
