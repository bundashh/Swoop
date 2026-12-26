// Listening while the owner thinks, and going on listening while Swoop does. Sound is synthesised and words are
// injected: no microphone, no desktop, no Claude.
using Swoop.Agent;
using Swoop.Voice;

namespace Swoop.Tests;

public static class VoicePerfTests
{
    [Test] public static void Trailing_off_is_told_from_a_whole_sentence()
    {
        foreach (var more in new[] { "open notepad and", "what I want you to", "okay, I want you", "Okay I want you to.", "Annotate.", "open", "can you",
            "respond and annotate", "I need you to open", "um", "Swoop.", "and then", "go to the", "open Spotify, um", "so" })
            Check.True(SherpaListener.Unfinished(more), more);
        foreach (var whole in new[] { "open notepad", "annotate the Spotify icon", "stop", "copy", "save", "play", "scroll down",
            "go back", "take a look", "turn it on", "What do you want me to", "no", "yes", "" })
            Check.True(!SherpaListener.Unfinished(whole), whole);
    }

    static short[] Words(string text)
    {
        var speech = VoiceTests.Speak(text);
        int first = Array.FindIndex(speech, s => Math.Abs((int)s) > 500), last = Array.FindLastIndex(speech, s => Math.Abs((int)s) > 500);
        return speech[first..(last + 1)];
    }

    [Test] public static async Task A_pause_to_think_does_not_end_the_sentence()
    {
        foreach (var (before, pause, after, wanted) in new[]
        {
            ("I want you to go to the", 2000, "settings page", "settings"),
            ("okay I want you to", 1800, "take a screenshot", "screenshot"),
            ("open the music player", 900, "and then open the camera", "camera"),
        })
        {
            short[] sound = [.. VoiceTests.Silence(600), .. Words(before), .. VoiceTests.Silence(pause), .. Words(after)];
            var heard = await VoiceTests.Listen(sound, sound.Length / 16 + 3800);
            if (heard == null) return;
            var finals = heard.Where(h => h.Kind == "final" && h.Text.Length > 0).ToList();
            Console.WriteLine($"  {pause} ms pause: {string.Join(" | ", finals.Select(f => $"\"{f.Text}\""))}");
            Check.Equal(1, finals.Count, $"{before} … {after}: {string.Join(" | ", finals.Select(f => f.Text))}");
            Check.True(finals[0].Text.Contains(wanted, StringComparison.OrdinalIgnoreCase), finals[0].Text);
        }
    }

    [Test] public static async Task A_stop_after_a_short_pause_is_as_quick_as_one_alone()
    {
        foreach (var (before, pause, word) in new[]
        {
            ("scroll to the bottom of the page", 600, "stop"), ("open notepad and", 1500, "stop"),
            ("open the music player", 700, "cancel"), ("write a letter to the bank", 600, "abort"),
            ("show me the latest messages", 500, "halt"),
        })
        {
            short[] sound = [.. VoiceTests.Silence(600), .. Words(before), .. VoiceTests.Silence(pause), .. Words(word)];
            var heard = await VoiceTests.Listen(sound, sound.Length / 16 + 1500);
            if (heard == null) return;
            var stop = heard.FirstOrDefault(h => SpokenRules.HasStop(h.Text));
            Check.True(stop.Text != null, $"{word} after {pause} ms: {string.Join(" | ", heard.Select(h => h.Text))}");
            var late = stop.At - sound.Length / 16;
            Console.WriteLine($"  \"{word}\" {pause} ms after other words: acted on in {late} ms");
            Check.True(late < 900, $"{word}: {late} ms");
        }
    }
}

public static partial class AgentRunnerTests
{
    /// <summary>A turn that says these lines only after <paramref name="meanwhile"/> has run.</summary>
    static void Turn(Rig rig, Func<Task> meanwhile, params string[] lines) => rig.Model.Script.Enqueue(async (onLine, ct) =>
    {
        await meanwhile();
        ct.ThrowIfCancellationRequested();
        foreach (var line in lines) onLine(line);
        return Model.Result(string.Join('\n', lines));
    });

    [Test]
    public static async Task HearingMoreBeforeActingPlansTheWholeInstructionAgain()
    {
        var rig = new Rig();
        Turn(rig, async () =>
        {
            Check.True(rig.Runner.AddInstruction("and then record the screen"));
            await Task.Delay(50);
        }, "click 1", "done wrong");
        rig.Model.Reply("click 2", "done Both done.");
        var outcome = await rig.Run("annotate it");
        Check.True(outcome.Success, outcome.Answer);
        Check.Equal("Both done.", outcome.Answer);
        Check.True(rig.Model.Sent[1].Text.Contains("Owner: annotate it and then record the screen"), rig.Model.Sent[1].Text);
        Check.Equal(1, rig.Input.Calls.Count, "nothing from the outdated plan was done");
    }

    [Test]
    public static async Task HearingNothingIsDoneWhileTheOwnerIsMidSentence()
    {
        var rig = new Rig();
        rig.Runner.OwnerSpeaking(true);
        rig.Model.Reply("click 1", "done wrong").Reply("click 2", "done ok");
        var task = rig.Run("open it");
        await Task.Delay(300);
        Check.True(!task.IsCompleted && rig.Input.Calls.Count == 0, "acted while they were speaking");
        Check.True(rig.Runner.AddInstruction("on the left"));
        rig.Runner.OwnerSpeaking(false);
        var outcome = await task;
        Check.Equal("ok", outcome.Answer);
        Check.True(rig.Model.Sent[1].Text.Contains("Owner: open it on the left"), rig.Model.Sent[1].Text);
        Check.Equal(1, rig.Input.Calls.Count);

        // Words that add nothing only delay it.
        var again = new Rig();
        again.Runner.OwnerSpeaking(true);
        again.Model.Reply("click 1", "done ok");
        var held = again.Run();
        await Task.Delay(200);
        Check.Equal(0, again.Input.Calls.Count);
        again.Runner.OwnerSpeaking(false);
        Check.True((await held).Success);
        Check.Equal(1, again.Input.Calls.Count);

        // Stop does not wait for the sentence to end.
        var stopped = new Rig();
        using var stop = new CancellationTokenSource();
        stopped.Runner.OwnerSpeaking(true);
        stopped.Model.Reply("click 1", "done ok");
        var cancelled = stopped.Run(ct: stop.Token);
        await Task.Delay(100);
        stop.Cancel();
        Check.True(!(await cancelled.WaitAsync(TimeSpan.FromSeconds(2))).Success);
        Check.Equal(0, stopped.Input.Calls.Count);
    }

    [Test]
    public static async Task HearingMoreAfterActingSteersTheSameTask()
    {
        var rig = new Rig();
        rig.Model.Script.Enqueue((onLine, _) =>
        {
            onLine("click 1");
            return Task.Run(async () =>
            {
                while (rig.Input.Calls.Count == 0) await Task.Delay(10);
                Check.True(rig.Runner.AddInstruction("also press enter"));
                onLine("done Clicked.");
                return Model.Result("click 1\ndone Clicked.");
            });
        });
        rig.Model.Reply("key enter", "done Both.");
        var outcome = await rig.Run("click alpha");
        Check.Equal("Both.", outcome.Answer);
        var second = rig.Model.Sent[1].Text;
        Check.True(second.Contains("owner added") && second.Contains("also press enter") && second.Contains("click alpha"), second);
        Check.Equal("click 150,125 Left 1|key enter", string.Join('|', rig.Input.Calls).Replace("click 300,250", "click 150,125"));
        Check.True(!rig.Runner.AddInstruction("too late"), "the task is over");
    }

    [Test]
    public static async Task HearingMoreOnALocalCommandGivesTheModelAllOfIt()
    {
        var rig = new Rig();
        rig.Runner.OwnerSpeaking(true);
        rig.Model.Reply("done Both.");
        var task = rig.Runner.RunDirectAsync([new KeyAction("ctrl+t"), new DoneAction("New tab.")], CancellationToken.None, "new tab");
        await Task.Delay(200);
        Check.Equal(0, rig.Input.Calls.Count);
        Check.True(rig.Runner.AddInstruction("and go to the news"));
        rig.Runner.OwnerSpeaking(false);
        Check.Equal("Both.", (await task).Answer);
        Check.Equal(0, rig.Input.Calls.Count);
        Check.True(rig.Model.Sent[0].Text.Contains("new tab and go to the news"), rig.Model.Sent[0].Text);
    }
}
