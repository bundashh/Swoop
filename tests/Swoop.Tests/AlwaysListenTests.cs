// The open microphone and the collapsing bar. A fake listener stands in for the microphone; the recogniser tests
// feed it synthesised sound. Nothing is recorded.
using System.Diagnostics;
using Swoop.Ui;
using Swoop.Voice;
using static Swoop.Tests.UiTests;

namespace Swoop.Tests;

public static class AlwaysListenTests
{
    // ---- rules ----

    [Test] public static void Stop_words_are_recognised()
    {
        foreach (var yes in new[] { "stop", "Stop.", "halt", "abort", "cancel", "never mind", "stop it", "stop that", "swoop stop",
            "Swoop, stop!", "no no stop", "No, no, stop.", "okay stop", "wait stop", "stop the video",
            "cloudy with rain. Stop.", "a new library that opened with swoop stop", "and then stop stop" })
            Check.True(SpokenRules.HasStop(yes), yes);
        foreach (var no in new[] { "find the bus stop", "don't stop", "open the stopwatch", "it never stops raining", "we should stop by later" })
            Check.True(!SpokenRules.HasStop(no), no);
        foreach (var bare in new[] { "Stop.", "stop it", "stop that now", "swoop stop", "no no stop", "stop stop", "cancel that" })
            Check.True(SpokenRules.IsBareStop(bare), bare);
        foreach (var longer in new[] { "stop the video", "cancel my subscription" }) Check.True(!SpokenRules.IsBareStop(longer), longer);
    }

    [Test] public static void Noise_is_not_a_command()
    {
        foreach (var noise in new[] { "", "...", "wait", "Actually.", "um", "Uh, um.", "yeah", "Okay.", "mm", "Oh.", "Thank you.", "yeah okay", "you", "the", "a", "no", "yes", "Swoop." })
            Check.Equal(Heard.Ignore, SpokenRules.Route(noise, new()).Kind, noise);
        foreach (var real in new[] { "mute", "undo", "open notepad", "go back", "no, the other one", "okay open the first result" })
            Check.Equal(Heard.Command, SpokenRules.Route(real, new()).Kind, real);
    }

    [Test] public static void Routing_by_what_is_going_on()
    {
        VoiceScene idle = new(), busy = new(Busy: true), autonomy = new(Busy: true, Autonomy: true), named = new(NameOnly: true),
            typing = new(Typing: true), confirm = new(Busy: true, Confirm: true), ask = new(Busy: true, Ask: true);
        Check.Equal((Heard.Ignore, ""), SpokenRules.Route("stop", idle));
        Check.Equal((Heard.Command, "stop the video"), SpokenRules.Route("stop the video", idle));
        foreach (var scene in new[] { busy, autonomy, confirm, ask }) Check.Equal(Heard.Stop, SpokenRules.Route("stop it", scene).Kind);
        Check.Equal(Heard.Stop, SpokenRules.Route("halt", new(Busy: true, NameOnly: true)).Kind, "stop needs no name");

        Check.Equal(Heard.Command, SpokenRules.Route("open notepad", busy).Kind, "a new command replaces a task");
        Check.Equal((Heard.Command, "save it as a draft"), SpokenRules.Route("save it as a draft", autonomy), "an instruction for the run");
        Check.Equal(Heard.Ignore, SpokenRules.Route("um", autonomy).Kind);
        foreach (var mute in new[] { "stop listening", "Stop listening.", "Swoop, mute yourself", "okay mute your mic please" })
            foreach (var scene in new[] { idle, busy, autonomy, named }) Check.Equal(Heard.Mute, SpokenRules.Route(mute, scene).Kind, mute);
        Check.Equal((Heard.Command, "mute"), SpokenRules.Route("mute", idle), "a bare mute is the volume");
        Check.Equal((Heard.Command, "no, the other one"), SpokenRules.Route("Swoop, no, the other one", busy));
        Check.Equal((Heard.Command, "sweep the floor"), SpokenRules.Route("sweep the floor", idle));
        Check.Equal(Heard.Command, SpokenRules.Route("stop listening to the radio", idle).Kind);
        Check.Equal(Heard.Ignore, SpokenRules.Route("open notepad", named).Kind);
        Check.Equal((Heard.Command, "open notepad"), SpokenRules.Route("Hey Swoop, open notepad", named));
        Check.Equal((Heard.Command, "open notepad"), SpokenRules.Route("swoops open notepad", named), "mis-heard name");
        Check.Equal(Heard.Ignore, SpokenRules.Route("open notepad", typing).Kind);
        Check.Equal(Heard.Ignore, SpokenRules.Route("Swoop open notepad", typing).Kind);

        Check.Equal(Heard.Refuse, SpokenRules.Route("No.", confirm).Kind);
        foreach (var never in new[] { "yes", "yes allow", "allow it", "sure, do it" }) Check.Equal(Heard.Ignore, SpokenRules.Route(never, confirm).Kind, never);
        Check.Equal((Heard.Answer, "yes"), SpokenRules.Route("yes", ask));
        Check.Equal(Heard.Answer, SpokenRules.Route("the blue one", ask).Kind);
        Check.Equal(Heard.Ignore, SpokenRules.Route("um", ask).Kind);

        var (kind, goal) = SpokenRules.Route("work on the report until it's done", idle);
        Check.Equal(Heard.Command, kind);
        Check.Equal("work on the report", Swoop.Agent.Autonomy.Goal(goal));
    }

    // ---- the bar with an open microphone ----

    sealed class Bar
    {
        public readonly FakeListener Voice = new();
        public readonly List<string> Sent = [];
        public int Stops, Saves;
        public readonly List<string> Typed = [];
        public Bar(Overlay overlay, bool listening = true)
        {
            overlay.Attach(Voice);
            overlay.Spoken += Sent.Add;
            overlay.Submitted += Typed.Add;
            overlay.StopRequested += () => Stops++;
            overlay.VoiceChanged += () => Saves++;
            if (listening) overlay.BeginListening();
            Pump();
        }
        public void Say(string text, params string[] partials)
        {
            foreach (var p in partials) Voice.Hear(p);
            Voice.Finish(text);
            Pump(20);
        }
    }

    [Test] public static Task The_microphone_stays_open_between_sentences() => WithOverlay(overlay =>
    {
        var bar = new Bar(overlay, listening: false);
        Check.True(!bar.Voice.Listening, "not before the speech model is ready");
        overlay.BeginListening();
        Check.True(bar.Voice.Listening && overlay.MicLive);
        bar.Voice.Hear("open note");
        Check.Equal(UiState.Listening, overlay.State);
        bar.Say("open notepad");
        bar.Say("um");
        bar.Say("");
        bar.Say("new tab");
        Check.Equal("open notepad|new tab", string.Join('|', bar.Sent));
        Check.True(bar.Voice.Listening && overlay.State == UiState.Idle);
        overlay.StopEverything();
        Check.True(bar.Voice.Listening, "stopping a task leaves the microphone on");
    });

    [Test] public static Task A_stop_word_stops_at_once_and_is_not_sent() => WithOverlay(overlay =>
    {
        var bar = new Bar(overlay);
        overlay.SetBusy(true);
        bar.Voice.Hear("Stop");
        Check.Equal(1, bar.Stops, "from the unfinished sentence");
        overlay.SetBusy(false);
        bar.Voice.Hear("Stop the video");
        bar.Say("Stop the video.");
        Check.Equal(0, bar.Sent.Count, "the rest of that sentence is dropped");
        Check.Equal(1, bar.Stops);

        bar.Say("stop", "stop");
        bar.Say("swoop stop");
        Check.Equal(0, bar.Sent.Count);
        Check.Equal(1, bar.Stops, "nothing was running");
        bar.Say("stop the video", "stop", "stop the video");
        Check.Equal("stop the video", string.Join('|', bar.Sent));
    });

    [Test] public static Task Speech_is_passed_on_during_autonomy() => WithOverlay(overlay =>
    {
        var bar = new Bar(overlay);
        overlay.SetBusy(true);
        overlay.ShowAutonomy(new(1, 150, TimeSpan.Zero));
        bar.Say("also save a copy", "also save");
        Check.Equal("also save a copy", string.Join('|', bar.Sent));
        Check.Equal(0, bar.Stops);
        Check.Equal(0, bar.Typed.Count);
        overlay.Brief("Queued: also save a copy");
        Check.Equal("Queued: also save a copy", overlay.Reply);
        Pump(3400);
        Check.Equal("", overlay.Reply, "goes by itself while the task runs");
        bar.Say("abort", "abort");
        Check.Equal(1, bar.Stops);
    });

    [Test] public static Task Talk_is_ignored_while_the_owner_types() => WithOverlay(overlay =>
    {
        var bar = new Bar(overlay);
        overlay.Show();
        overlay.OpenTyping();
        bar.Say("open notepad");
        bar.Say("stop");
        Check.Equal(0, bar.Sent.Count);
        Check.Equal(0, bar.Stops);
        Check.True(overlay.InputBox.Visible && bar.Voice.Listening);

        bar.Voice.Hear("and in other news");          // begun while typing, finished after
        Thread.Sleep(40);
        PostMessageW(overlay.InputBox.Handle, 0x100, (nint)Keys.Escape, 0);
        Pump();
        bar.Say("and in other news tonight");
        Check.Equal(0, bar.Sent.Count);
    });

    [Test] public static Task A_voice_refuses_but_never_approves() => WithOverlay(overlay =>
    {
        var bar = new Bar(overlay);
        overlay.SetBusy(true);
        var answer = overlay.ConfirmAsync("send it", CancellationToken.None);
        foreach (var yes in new[] { "yes", "yes allow", "allow" }) bar.Say(yes);
        Check.True(!answer.IsCompleted && bar.Sent.Count == 0);
        bar.Say("No.");
        Check.True(answer.IsCompleted && !answer.Result);

        var again = overlay.ConfirmAsync("delete it", CancellationToken.None);
        bar.Voice.Hear("Cancel");
        Check.True(again.IsCompleted && !again.Result);
        Check.Equal(1, bar.Stops);
    });

    [Test] public static Task A_question_is_not_answered_by_talk_already_going() => WithOverlay(overlay =>
    {
        var bar = new Bar(overlay);
        overlay.SetBusy(true);
        bar.Voice.Hear("the weather");
        Thread.Sleep(40);
        var answer = overlay.AskAsync("Which file?", CancellationToken.None);
        bar.Say("the weather today");
        Check.True(!answer.IsCompleted);
        bar.Say("the second one", "the second");
        Check.Equal("the second one", answer.Result);
    });

    [Test] public static Task Muted_stays_muted_until_unmuted() => WithOverlay(overlay =>
    {
        var bar = new Bar(overlay);
        PostClick(overlay, overlay.MicButton);
        Check.True(!bar.Voice.Listening && !overlay.MicLive);
        bar.Say("open notepad");
        Check.Equal(0, bar.Sent.Count, "what was being said when it went off is dropped");
        Pump(2500);
        Check.True(!bar.Voice.Listening, "the watchdog leaves a muted microphone alone");
        PostClick(overlay, overlay.MicButton);
        Check.True(bar.Voice.Listening);

        bar.Say("stop listening");
        Check.True(!bar.Voice.Listening && !overlay.MicLive);
        Check.Equal(0, bar.Sent.Count);

        PostClick(overlay, overlay.MicButton);
        Check.True(bar.Voice.Listening);
        overlay.BarMenu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text!.StartsWith("Only act when")).PerformClick();
        Check.Equal(0, bar.Saves, "a scripted click cannot change whether the name is needed");

        overlay.SetBusy(true);                        // said over a task, it stops the task as well
        bar.Voice.Hear("Stop");
        Check.Equal(1, bar.Stops);
        bar.Say("Stop listening.");
        Check.True(!bar.Voice.Listening);
    });

    [Test] public static Task A_lost_microphone_comes_back_and_a_dead_one_is_reported_once() => WithOverlay(overlay =>
    {
        var bar = new Bar(overlay);
        bar.Voice.Drop();
        Pump(2500);
        Check.True(bar.Voice.Listening, "opened again");
        Check.Equal("", overlay.Reply, "nothing to report");

        bar.Voice.Broken = true;
        bar.Voice.Drop();
        Pump(2500);
        Check.True(overlay.Reply.StartsWith("Microphone: no microphone found"), overlay.Reply);
        overlay.StopEverything();                     // clears the message
        Pump(4500);
        Check.Equal("", overlay.Reply, "reported once");
        bar.Voice.Broken = false;
        Pump(2500);
        Check.True(bar.Voice.Listening && overlay.MicLive);
    });

    [Test] public static void Saving_the_voice_choices_keeps_other_settings()
    {
        var path = Path.Combine(Path.GetTempPath(), $"swoop-voice-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ // mine\n \"Permission\": \"AskLess\", \"Model\": \"auto\", }");
            var settings = Settings.Load(path);
            Check.True(!settings.NeedSwoopFirst, "off by default");
            settings.NeedSwoopFirst = true;
            settings.SaveVoice(path);
            var again = Settings.Load(path);
            Check.True(again.NeedSwoopFirst);
            Check.Equal("auto", again.Model);
            Check.Equal(PermissionLevel.AskLess, again.Permission);
        }
        finally { File.Delete(path); }
    }

    // ---- collapsing settings ----

    [Test] public static Task Settings_start_collapsed_and_the_gear_opens_them() => WithOverlay(overlay =>
    {
        Rectangle[] Settings() => [overlay.ModelChip, overlay.EffortChip, overlay.PermissionsButton];
        Rectangle[] Always() => [overlay.UsageRing, overlay.MicButton, overlay.SettingsButton, overlay.CloseButton];
        void Fits(params Rectangle[] parts)
        {
            for (var i = 0; i < parts.Length; i++)
            {
                Check.True(parts[i].Width > 0 && overlay.ClientRectangle.Contains(parts[i]), $"{parts[i]} in {overlay.ClientSize}");
                for (var j = 0; j < i; j++) Check.True(!parts[i].IntersectsWith(parts[j]), $"{parts[i]} over {parts[j]}");
            }
        }
        Check.True(!overlay.Expanded && Settings().All(r => r.IsEmpty));
        Fits(Always());
        var (width, centre) = (overlay.Width, overlay.Left + overlay.Width / 2);

        PostClick(overlay, overlay.SettingsButton);
        Check.True(overlay.Expanded);
        Check.Equal(width, overlay.Width, "the panel opens below, no wider");
        Fits([.. Settings(), .. Always()]);

        PostClick(overlay, overlay.SettingsButton);
        Check.True(!overlay.Expanded && overlay.Width == width && Settings().All(r => r.IsEmpty));
        Check.Equal(centre, overlay.Left + overlay.Width / 2);
    });

    [Test] public static Task The_collapsed_bar_still_types_confirms_and_reports() => WithOverlay(overlay =>
    {
        var bar = overlay.Height;
        overlay.Show();
        PostClick(overlay, new Rectangle(80, 10, 40, 40));     // the title
        Check.True(overlay.InputBox.Visible && overlay.ClientRectangle.Contains(overlay.InputBox.Bounds));
        overlay.StopEverything();
        var answer = overlay.ConfirmAsync("click 4 on Button \"Send\"\nThis sends a message.", CancellationToken.None);
        Check.True(overlay.ClientRectangle.Contains(overlay.Choices.No) && overlay.ClientRectangle.Contains(overlay.Choices.Yes));
        PostClick(overlay, overlay.Choices.No);
        Check.True(answer.IsCompleted);
        overlay.ShowAutonomy(new(3, 150, TimeSpan.FromSeconds(65)));
        overlay.Report("Ended: Goal complete.");
        overlay.ShowAutonomy(null);
        Check.True(overlay.Height > bar && !overlay.Expanded);
    });

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PostMessageW(nint hwnd, int message, nint w, nint l);

    // ---- recogniser ----

    /// <summary>Speech with its pauses taken out: talk that never stops.</summary>
    static short[] Gapless(short[] sound)
    {
        var kept = new List<short>();
        int quiet = 0;
        for (int i = 0; i + 160 <= sound.Length; i += 160)
        {
            quiet = Endpointer.Rms(sound.AsSpan(i, 160)) < 400 ? quiet + 10 : 0;
            if (quiet <= 80) kept.AddRange(sound.AsSpan(i, 160));
        }
        return [.. kept];
    }

    const string Chatter = "the weather this weekend will be mostly cloudy with a chance of rain in the north and a light wind from the west " +
        "and our next story is about a new library that opened downtown this morning with more than ten thousand books";

    static (int First, int Last) Voiced(short[] s) =>
        (Array.FindIndex(s, x => Math.Abs((int)x) > 500), Array.FindLastIndex(s, x => Math.Abs((int)x) > 500));

    [Test] public static async Task Stop_words_are_heard_quickly()
    {
        foreach (var word in new[] { "stop", "halt", "abort", "cancel", "stop it", "swoop stop", "no no stop" })
        {
            var speech = VoiceTests.Speak(word);
            short[] sound = [.. VoiceTests.Silence(600), .. speech[..(Voiced(speech).Last + 1)]];
            var heard = await VoiceTests.Listen(sound, sound.Length / 16 + 1200);
            if (heard == null) return;
            var stop = heard.FirstOrDefault(h => SpokenRules.HasStop(h.Text));
            Check.True(stop.Text != null, $"{word}: heard {string.Join(" | ", heard.Select(h => h.Text))}");
            var late = stop.At - sound.Length / 16;
            Console.WriteLine($"  stop: \"{word}\" acted on {late} ms after the word ended (\"{stop.Text}\")");
            Check.True(late < 900, $"{word}: {late} ms");
        }
    }

    [Test] public static async Task Talk_that_never_pauses_is_cut_off_and_a_stop_after_it_is_quick()
    {
        var talk = Gapless(VoiceTests.Speak(Chatter));
        var sound = new short[16 * 31000];
        for (int i = 0; i < sound.Length; i++) sound[i] = talk[i % talk.Length];
        var stop = VoiceTests.Speak("stop");
        short[] all = [.. sound, .. VoiceTests.Silence(700), .. stop[..(Voiced(stop).Last + 1)]];
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        var heard = await VoiceTests.Listen(all, all.Length / 16 + 1500);
        if (heard == null) return;
        var used = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds;
        var finals = heard.Where(h => h.Kind == "final" && h.Text.Length > 0).ToList(); // "" only ends a sentence
        Check.True(!finals.Any(f => f.At is > 27800 and < 29500), "the truncated utterance was delivered");
        Check.True(finals.All(f => f.Text.Length < 700), "an utterance grew without bound");
        var after = heard.FirstOrDefault(h => h.At > 31000 && SpokenRules.HasStop(h.Text));
        Check.True(after.Text != null, $"no stop after the talk: {string.Join(" | ", heard.Where(h => h.At > 31000).Select(h => h.Text))}");
        var late = after.At - all.Length / 16;
        Console.WriteLine($"  31 s of nonstop talk: \"stop\" after it acted on in {late} ms; {used:0} CPU seconds including model load");
        Check.True(late < 1200, $"{late} ms");
    }

    // Far from every one is caught (see the README): the recogniser is being asked to pick one voice out of two.
    // These two are ones it does catch, so this fails if the second pass stops working.
    [Test] public static async Task Some_stops_over_quieter_talk_are_caught()
    {
        var talk = Gapless(VoiceTests.Speak(Chatter));
        foreach (var (word, ms) in new[] { ("swoop stop", 4000), ("abort", 3000) })
        {
            var said = VoiceTests.Speak(word);
            var sound = new short[16 * (ms + 2500)];
            for (int i = 16 * 300; i < sound.Length; i++) sound[i] = (short)(talk[i % talk.Length] * 0.1);
            for (int i = 0; i < said.Length && 16 * ms + i < sound.Length; i++)
                sound[16 * ms + i] = (short)Math.Clamp(sound[16 * ms + i] + said[i], short.MinValue, short.MaxValue);
            var heard = await VoiceTests.Listen(sound, sound.Length / 16);
            if (heard == null) return;
            var stop = heard.FirstOrDefault(h => h.At > ms && SpokenRules.HasStop(h.Text));
            Check.True(stop.Text != null, $"{word} was lost under the talk");
            Console.WriteLine($"  \"{word}\" over talk at a tenth of the loudness: acted on {stop.At - ms - Voiced(said).Last / 16} ms after the word ended");
        }
    }
}
