// No microphone is opened: sound is synthesised here (noise, or SAPI speech written to a temporary wav).
using System.Collections.Concurrent;
using System.Diagnostics;
using Swoop.Voice;

namespace Swoop.Tests;

public static class VoiceTests
{
    // ---- Endpointer ----

    static int Onsets(Endpointer e, double rms, int ms)
    {
        int onsets = 0;
        for (int t = 0; t < ms; t += Endpointer.FrameMs) if (e.Push(rms)) onsets++;
        return onsets;
    }

    [Test] public static void Endpointer_ignores_silence_and_quiet_noise()
    {
        var e = new Endpointer();
        Check.Equal(0, Onsets(e, 0, 5000));
        Check.Equal(0, Onsets(e, 150, 5000));
        Check.True(!e.InSpeech);
    }

    [Test] public static void Endpointer_finds_speech_and_counts_the_quiet_after_it()
    {
        var e = new Endpointer();
        Onsets(e, 80, 1000);
        Check.Equal(1, Onsets(e, 3000, 600));
        Check.Equal(0, e.QuietMs);
        Onsets(e, 80, 400);
        Check.Equal(400, e.QuietMs);
        Check.True(e.VoicedMs >= 560);
    }

    [Test] public static void Endpointer_ignores_clicks()
    {
        var e = new Endpointer();
        for (int i = 0; i < 40; i++) { Check.Equal(0, Onsets(e, 8000, 40)); Check.Equal(0, Onsets(e, 80, 200)); }
    }

    [Test] public static void Endpointer_learns_a_loud_room()
    {
        var e = new Endpointer();
        Onsets(e, 900, 4000); // taken for speech at first, then learnt
        Check.True(e.QuietMs >= 420, $"steady noise still counts as speech, quiet {e.QuietMs}");
        e.Reset();
        Check.Equal(0, Onsets(e, 900, 5000));
        Check.Equal(1, Onsets(e, 6000, 400));
    }

    // ---- Text rules ----

    [Test] public static void Text_rules()
    {
        Check.Equal("", SherpaListener.Clean(" Um, uh. "));
        Check.Equal("", SherpaListener.Clean("..."));
        Check.Equal("Stop.", SherpaListener.Clean(" Stop. "));
        Check.True(SherpaListener.Unfinished("open notepad and"));
        Check.True(SherpaListener.Unfinished("Go to the"));
        Check.True(!SherpaListener.Unfinished("Zoom in."));
        Check.True(!SherpaListener.Unfinished("turn it on"));
        Check.True(!SherpaListener.Unfinished("Open Notepad."));
        foreach (var whole in new[] { "What am I looking for", "Sign me in", "log in", "turn the lights on", "What do you want me to" })
            Check.True(!SherpaListener.Unfinished(whole), whole);
        Check.True(SherpaListener.Unfinished("send it to Sam,"));
    }

    [Test] public static void Closed_commands()
    {
        foreach (var yes in new[] { "Scroll down.", "close this tab", "Go back", "please new tab", "scroll up a lot", "undo" })
            Check.True(Swoop.Agent.FastPath.IsClosed(yes), yes);
        foreach (var no in new[] { "copy", "play", "open notepad", "type hello", "press control", "scroll", "what time is it" })
            Check.True(!Swoop.Agent.FastPath.IsClosed(no), no);
    }

    [Test] public static void Endpointer_takes_sound_it_was_ended_over_for_the_room()
    {
        var e = new Endpointer();
        Onsets(e, 80, 1000);
        Onsets(e, 3000, 600);
        Onsets(e, 320, 800);   // the television goes on
        e.Reset(noisy: true);
        Check.Equal(0, Onsets(e, 320, 1500));
        Check.Equal(1, Onsets(e, 3000, 600));
    }

    // ---- Listener ----

    [Test] public static void Missing_files_are_reported_and_harmless()
    {
        using var listener = new SherpaListener(new Settings { SpeechDir = Path.Combine(Path.GetTempPath(), "swoop-no-speech-" + Guid.NewGuid()) });
        Check.True(!listener.Available);
        Check.True(listener.Problem?.Contains("not found") == true, listener.Problem ?? "no problem text");
        listener.Start();
        Check.True(!listener.Listening);
        listener.Stop();
    }

    [Test] public static void Microphone_structs_match_winmm() => Check.Equal(8 == nint.Size ? 48 : 32,
        System.Runtime.InteropServices.Marshal.SizeOf<Microphone.WaveHeader>());

    // Asks Windows which device it would use. Nothing is opened or recorded.
    [Test] public static void The_default_device_can_be_named()
    {
        var device = Microphone.DefaultDevice();
        Check.True(device.Length > 0 && device == Microphone.DefaultDevice());
        if (Microphone.DeviceCount > 0) Check.True(device.Contains(' ') && device.Split(' ', 2)[1].Length > 0, "no name");
    }

    /// <summary>Plays samples at real-time pace, then stays silent.</summary>
    sealed class Playback(short[] sound, Stopwatch clock) : IAudioSource
    {
        volatile bool _stop;
        Thread? _thread;
        public string? Start(Action<short[]> frame, Action<string> lost)
        {
            _thread = new Thread(() =>
            {
                clock.Restart();
                for (int i = 0; !_stop; i++)
                {
                    while (clock.ElapsedMilliseconds < (i + 1) * Endpointer.FrameMs && !_stop) Thread.Sleep(2);
                    var f = new short[Endpointer.FrameSamples];
                    int at = i * f.Length;
                    if (at < sound.Length) Array.Copy(sound, at, f, 0, Math.Min(f.Length, sound.Length - at));
                    frame(f);
                }
            }) { IsBackground = true };
            _thread.Start();
            return null;
        }
        public void Dispose() { _stop = true; _thread?.Join(); }
    }

    internal static short[] Speak(string words)
    {
        var path = Path.Combine(Path.GetTempPath(), $"swoop-say-{Guid.NewGuid():N}.wav");
        try
        {
            dynamic voice = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice")!)!;
            dynamic file = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpFileStream")!)!;
            file.Format.Type = 18; // 16 kHz 16-bit mono
            file.Open(path, 3);    // create for write
            voice.AudioOutputStream = file;
            voice.Speak(words, 0);
            file.Close();
            var bytes = File.ReadAllBytes(path);
            int at = 12;
            while (System.Text.Encoding.ASCII.GetString(bytes, at, 4) != "data") at += 8 + BitConverter.ToInt32(bytes, at + 4);
            var sound = new short[BitConverter.ToInt32(bytes, at + 4) / 2];
            Buffer.BlockCopy(bytes, at + 8, sound, 0, sound.Length * 2);
            return sound;
        }
        finally { File.Delete(path); }
    }

    /// <summary>Runs one clip through the real model; returns what was raised and when (ms from the first frame).</summary>
    internal static async Task<List<(string Kind, string Text, long At)>?> Listen(short[] sound, int runMs, Func<string, bool>? closed = null)
    {
        var clock = new Stopwatch();
        using var listener = new SherpaListener(new Settings(), () => new Playback(sound, clock)) { IsClosed = closed };
        if (!listener.Available || !await listener.Loaded) { Console.WriteLine($"  (speech model test skipped: {listener.Problem})"); return null; }
        var heard = new ConcurrentQueue<(string, string, long)>();
        listener.Partial += t => heard.Enqueue(("partial", t, clock.ElapsedMilliseconds));
        listener.Final += t => heard.Enqueue(("final", t, clock.ElapsedMilliseconds));
        listener.Start();
        Check.True(listener.Listening);
        await Task.Delay(runMs);
        listener.Stop();
        await Task.Delay(1000);               // the last words are still being decoded, slowly on a busy PC
        return [.. heard];
    }

    internal static short[] Silence(int ms) => new short[16 * ms];

    [Test] public static async Task Speech_gives_partials_then_one_final()
    {
        var speech = Speak("open notepad and write hello world");
        int last = Array.FindLastIndex(speech, s => Math.Abs((int)s) > 500);
        short[] sound = [.. Silence(600), .. speech[..(last + 1)]];
        long stopped = sound.Length / 16;
        var heard = await Listen(sound, (int)stopped + 2500);
        if (heard == null) return;

        var finals = heard.Where(h => h.Kind == "final").ToList();
        Check.Equal(1, finals.Count, "finals");
        var text = finals[0].Text.ToLowerInvariant();
        Check.True(text.Contains("notepad") || text.Contains("note pad"), text);
        Check.True(text.Contains("hello"), text);
        Check.True(heard.Any(h => h.Kind == "partial" && h.At < stopped), "no partial while speaking");
        long latency = finals[0].At - stopped;
        Console.WriteLine($"  speech: first partial {heard[0].At - 600} ms after onset, final {latency} ms after speech stopped: \"{finals[0].Text}\"");
        Check.True(latency is > 200 and < 1500, $"final latency {latency} ms");
    }

    [Test] public static async Task Closed_commands_and_questions_end_promptly()
    {
        foreach (var (words, limit) in new[] { ("go back", 600), ("what am I looking for", 900) })
        {
            var speech = Speak(words);
            int last = Array.FindLastIndex(speech, s => Math.Abs((int)s) > 500);
            short[] sound = [.. Silence(600), .. speech[..(last + 1)]];
            var heard = await Listen(sound, sound.Length / 16 + 1800, Swoop.Agent.FastPath.IsClosed);
            if (heard == null) return;
            var final = heard.FirstOrDefault(h => h.Kind == "final");
            Check.True(final.Text != null, "no final");
            Console.WriteLine($"  speech: \"{final.Text}\" final {final.At - sound.Length / 16} ms after speech stopped");
            Check.True(final.At - sound.Length / 16 < limit, $"{words}: {final.At - sound.Length / 16} ms");
        }
    }

    [Test] public static async Task Talk_behind_a_command_does_not_hold_it_open()
    {
        var command = Speak("scroll down");
        var other = Speak("the weather this weekend will be mostly cloudy with a chance of rain in the north and a light wind from the west");
        int last = Array.FindLastIndex(command, s => Math.Abs((int)s) > 500);
        short[] sound = [.. Silence(600), .. command[..(last + 1)], .. Silence(4000)];
        long stopped = 600 + (last + 1) / 16;
        for (int i = 16 * 600; i < sound.Length; i++) sound[i] = (short)Math.Clamp(sound[i] + other[i % other.Length] * 0.12, short.MinValue, short.MaxValue);
        var heard = await Listen(sound, sound.Length / 16);
        if (heard == null) return;
        var first = heard.FirstOrDefault(h => h.Kind == "final");
        Check.True(first.Text != null, "no final while the other talk went on");
        Console.WriteLine($"  speech over talk: final {first.At - stopped} ms after the command ended: \"{first.Text}\"");
        Check.True(first.Text!.Contains("croll", StringComparison.OrdinalIgnoreCase), first.Text);
        Check.True(first.At - stopped < 1700, $"{first.At - stopped} ms");
    }

    [Test] public static async Task Silence_noise_and_clicks_raise_nothing()
    {
        var random = new Random(1);
        short[] Noise(int ms, int amplitude) => Enumerable.Range(0, 16 * ms).Select(_ => (short)random.Next(-amplitude, amplitude + 1)).ToArray();
        var clicks = new short[16 * 2000];
        for (int i = 0; i < clicks.Length; i += 16 * 130)
            for (int j = 0; j < 160 && i + j < clicks.Length; j++) clicks[i + j] = (short)random.Next(-20000, 20000);
        // Silence, a quiet hiss, key clicks, then a loud hiss that the endpointer at first takes for speech.
        short[] sound = [.. Silence(1000), .. Noise(1500, 200), .. clicks, .. Noise(5000, 3000), .. Silence(1000)];
        var heard = await Listen(sound, sound.Length / 16);
        if (heard == null) return;
        Check.Equal("", string.Join(" | ", heard.Select(h => h.Text)));
    }

    [Test] public static async Task A_lone_short_word_is_heard()
    {
        short[] sound = [.. Silence(600), .. Speak("stop")];
        var heard = await Listen(sound, sound.Length / 16 + 2000);
        if (heard == null) return;
        Check.Equal("stop", string.Join(" | ", heard.Where(h => h.Kind == "final").Select(h => h.Text.TrimEnd('.').ToLowerInvariant())));
    }

    [Test] public static async Task Stop_while_speaking_still_gives_a_final()
    {
        short[] sound = [.. Silence(300), .. Speak("scroll down to the bottom of the page please")];
        var heard = await Listen(sound, sound.Length / 16 - 700);
        if (heard == null) return;
        Check.Equal(1, heard.Count(h => h.Kind == "final"), "finals");
    }
}
