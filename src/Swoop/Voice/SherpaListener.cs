// Local streaming speech recognition: microphone -> endpointer -> sherpa-onnx, all in this process.
// Only what the endpointer takes for speech reaches the model, so an idle open microphone costs almost nothing.
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Swoop.Voice;

public sealed partial class SherpaListener : IListener
{
    const int PrerollFrames = 500 / Endpointer.FrameMs; // sound kept from before speech; a lone "stop" is lost without it
    // Quiet before: the last words are pushed out of the model; a closed command is over; a question is; a sentence
    // that sounds whole is; one that trails off is. People stop to think, so only what cannot go on ends quickly.
    // Pushing early means the words are already there when the pause is long enough.
    const int FlushQuietMs = 200, ClosedQuietMs = 400, QuestionQuietMs = 700, EndQuietMs = 1100, HeldQuietMs = 3000;
    // With a television or other talk behind, it never goes quiet: words that stop changing end it too.
    const int SameWordsMs = 1200, SameWordsHeldMs = 3000;
    // Talk that goes this long without one pause is the room. With pauses it may be somebody dictating, and longer.
    const int MinVoicedMs = 160, MaxUtteranceMs = 28000, MaxDictationMs = 60000, PauseMs = 500;
    // What is said after a pause this long is also judged as a sentence of its own, so that "stop" still stops.
    const int NewClauseMs = 420;
    // Frames waiting for the recogniser: past this the oldest are let go, so a slow spell never delays a "stop" for long.
    const int MaxBacklog = 3000 / Endpointer.FrameMs;
    // A "stop" said over talk that goes on is lost among its words. When the sound jumps well above the talk, that
    // stretch is heard again on its own, without the talk before it. It catches most such stops, not all.
    const int SpotAfterMs = 1500, SpotLeadFrames = 360 / Endpointer.FrameMs, SpotQuietMs = 340, SpotMaxMs = 1600;
    // Silence that pushes the last words out of the model. A lone short word ("no", "back") sometimes needs more,
    // which is only spent when the first lot brought out nothing.
    static readonly float[] Push = new float[16 * 480], MorePush = new float[16 * 720];
    // The second pass: silence after the sentence so its last word is not clipped, and how long its answer is waited for.
    const int SecondTailSamples = 16 * 300, SecondWaitMs = 10000;

    readonly BlockingCollection<short[]?> _queue = new(); // null = the microphone was turned off
    readonly object _gate = new();                        // Start/Stop/Dispose
    readonly Func<IAudioSource> _source;
    readonly bool _realMicrophone;
    readonly TaskCompletionSource<bool> _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Thread? _worker;
    IAudioSource? _capture;
    volatile string? _loadProblem, _micProblem;
    bool _disposed;
    Task _events = Task.CompletedTask;

    // Owned by the worker thread.
    readonly Endpointer _vad = new();
    readonly Queue<short[]> _preroll = new();
    Sherpa? _engine;
    SecondPass? _again;                              // only when its model is there
    readonly List<float> _sound = new();             // the whole utterance, kept for it
    readonly List<TaskCompletionSource<string>> _waiting = new(); // its answers that are still to come
    readonly string? _againModel;
    nint _stream;
    int _utteranceMs, _zeroFrames;
    bool _anySound; // since the microphone was turned on
    bool _flushed, _held; // for the current pause
    bool _paused, _stopSaid; // in this utterance
    int _clause = -1, _quietWas; // where in the words the talk after the last long pause starts
    string _told = "", _words = "";
    int _wordsAt;
    readonly Queue<short[]> _lately = new(); // the last moments of an utterance, to start the second stream with
    List<short[]>? _jumped;                  // the sound since it jumped
    int _spotQuietMs, _jump;
    double _level, _spotPeak;

    /// <summary>Says whether words are a whole command that nothing will be added to.</summary>
    public Func<string, bool>? IsClosed { get; set; }

    public event Action<string>? Partial;
    public event Action<string>? Final;

    public SherpaListener(Settings settings) : this(settings, null) { }

    /// <param name="source">Replaces the microphone (tests).</param>
    public SherpaListener(Settings settings, Func<IAudioSource>? source)
    {
        _realMicrophone = source == null;
        _source = source ?? (() => new Microphone());

        var found = Sherpa.Find(settings.SpeechDir, out var problem);
        if (found is not { } paths)
        {
            _loadProblem = problem;
            _loaded.SetResult(false);
            return;
        }
        _againModel = Sherpa.FindSecond(settings.SpeechDir);
        _worker = new Thread(() => Work(paths.Runtime, paths.Model)) { IsBackground = true, Name = "swoop-speech" };
        _worker.Start();
    }

    /// <summary>Completes when the model has loaded (true) or cannot be (false).</summary>
    public Task<bool> Loaded => _loaded.Task;

    public bool Available => _loadProblem == null && (!_realMicrophone || Microphone.DeviceCount > 0);
    public string? Problem => _loadProblem ?? (_realMicrophone && Microphone.DeviceCount == 0 ? "no microphone found" : _micProblem);
    public bool Listening { get; private set; }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || Listening || !Available) return;
            _micProblem = null;
            var capture = _source();
            var error = capture.Start(frame => Post(frame), lost => Lost(capture, lost));
            if (error != null) { capture.Dispose(); _micProblem = error; return; }
            _capture = capture;
            Listening = true;
        }
    }

    /// <summary>Turns the microphone off. What was being said still becomes a Final.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (!Listening) return;
            Listening = false;
            _capture!.Dispose(); // returns once no more frames can arrive
            _capture = null;
            Post(null);
        }
    }

    void Post(short[]? frame)
    {
        try { _queue.Add(frame); }
        catch (InvalidOperationException) { } // disposed, or the model failed to load
    }

    // Called on the capture thread, which Stop() waits for: stop from another one.
    void Lost(IAudioSource capture, string why) => ThreadPool.QueueUserWorkItem(_ =>
    {
        lock (_gate)
        {
            if (_capture != capture) return;
            _micProblem = why;
            Stop();
        }
    });

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Stop();
            _disposed = true;
            _queue.CompleteAdding();
        }
        _worker?.Join(5000);
    }

    // ---- Worker thread ----

    void Work(string runtime, string model)
    {
        try
        {
            // With their spinning off (see Sherpa), four threads decode a third faster than two spinning ones did and
            // take 1.2 cores of a 24 core PC during talk instead of 3.
            _engine = new Sherpa(runtime, model, 4);
            var warm = _engine.NewStream(); // so the first real words are not the slow ones
            _engine.Accept(warm, new float[16000]);
            _engine.Free(warm);
            _loaded.TrySetResult(true);
            // Loaded after that, so listening does not wait for it.
            if (_againModel != null) _again = new SecondPass(runtime, _againModel);

            foreach (var frame in _queue.GetConsumingEnumerable())
                if (frame == null) Cut();
                else if (_queue.Count <= MaxBacklog) Hear(frame);
        }
        catch (Exception e)
        {
            _loadProblem = $"speech recognition failed: {e.Message}";
            _loaded.TrySetResult(false);
            _queue.CompleteAdding();
            ThreadPool.QueueUserWorkItem(_ => Stop());
        }
        finally
        {
            if (_stream != 0) _engine?.Free(_stream);
            _engine?.Dispose();
            Hurry();
            _again?.Dispose();
        }
    }

    void Hear(short[] frame)
    {
        double rms = Endpointer.Rms(frame);
        WatchForDeadMicrophone(rms);
        bool onset = _vad.Push(rms);
        if (!_vad.InSpeech)
        {
            _preroll.Enqueue(frame);
            if (_preroll.Count > PrerollFrames) _preroll.Dequeue();
            return;
        }
        if (onset) Begin();

        _utteranceMs += Endpointer.FrameMs;
        if (_vad.QuietMs == 0 && _quietWas >= NewClauseMs) _clause = _words.Length;
        _quietWas = _vad.QuietMs;
        _paused |= _vad.QuietMs >= PauseMs;
        if (_vad.QuietMs >= NewClauseMs) _wordsAt = _utteranceMs; // after a pause, new words get their time
        SpotStop(frame, rms);
        var samples = Samples(frame);
        if (_again != null) _sound.AddRange(samples);
        bool decoded = _engine!.Accept(_stream, samples);
        if (_vad.QuietMs == 0) _flushed = _held = false;
        else if (_vad.QuietMs >= FlushQuietMs && !_flushed && _vad.VoicedMs >= MinVoicedMs)
        {
            PushOut();
            decoded = true;
        }
        if (decoded && _vad.VoicedMs >= MinVoicedMs)
        {
            var text = Words();
            if (text != _words) (_words, _wordsAt) = (text, _utteranceMs);
            if (text.Length > 0 && text != _told) Raise(Partial, _told = text);
            if (_clause >= 0 && text.Length > _clause && SpokenRules.HasStop(text[_clause..].TrimStart(' ', '.', ',', '!', '?', '…')))
            {
                (_clause, _stopSaid) = (-1, true);
                if (!SpokenRules.HasStop(text)) Raise(Partial, _told = "Stop.");
            }
        }

        if (_utteranceMs >= (_paused ? MaxDictationMs : MaxUtteranceMs) || _vad.QuietMs >= HeldQuietMs) Finish();
        else if (_flushed && _vad.QuietMs >= ClosedQuietMs && _words.Length > 0 &&
            (_stopSaid || SpokenRules.IsBareStop(_words) || IsClosed?.Invoke(_words) == true)) Finish();
        else if (_flushed && _vad.QuietMs >= QuestionQuietMs && Asked(_words) && !Unfinished(_words)) Finish();
        else if (_vad.QuietMs >= EndQuietMs && !_held)
        {
            if (_vad.VoicedMs < MinVoicedMs) Drop();
            else if (Unfinished(Words())) _held = true; // wait for the rest
            else Finish();
        }
        else if (_vad.QuietMs < FlushQuietMs && _words.Length > 0 && _utteranceMs - _wordsAt >= (Unfinished(_words) ? SameWordsHeldMs : SameWordsMs))
            Finish(noisy: true);
    }

    void PushOut()
    {
        _engine!.Accept(_stream, Push);
        _flushed = true;
    }

    string Words() => Clean(_engine!.Text(_stream));

    void Begin()
    {
        _stream = _engine!.NewStream();
        _utteranceMs = 0;
        _flushed = _held = _paused = _stopSaid = false;
        (_clause, _quietWas) = (-1, 0);
        _told = _words = "";
        _wordsAt = _jump = 0;
        _jumped = null;
        _level = 0;
        _lately.Clear();
        int missing = PrerollFrames - _preroll.Count;
        if (missing > 0) _engine.Accept(_stream, new float[missing * Endpointer.FrameSamples]);
        _sound.Clear();
        foreach (var frame in _preroll)
        {
            var samples = Samples(frame);
            if (_again != null) _sound.AddRange(samples);
            _engine.Accept(_stream, samples);
        }
        _preroll.Clear();
    }

    void Finish(bool noisy = false)
    {
        if (!_flushed) PushOut();
        var text = Words();
        if (text.Length == 0 && _vad.VoicedMs >= MinVoicedMs)
        {
            _engine!.Accept(_stream, MorePush);
            text = Words();
        }
        // Talk that never paused for this long is the room, and what was cut off must not be acted on.
        if (text.Length > 0 && _vad.VoicedMs >= MinVoicedMs && (_paused || _utteranceMs < MaxUtteranceMs)) RaiseFinal(text);
        else if (_told.Length > 0) Raise(Final, ""); // words were shown: say that the sentence is over all the same
        Drop(noisy);
    }

    void SpotStop(short[] frame, double rms)
    {
        _lately.Enqueue(frame);
        if (_lately.Count > SpotLeadFrames) _lately.Dequeue();
        if (_jumped is null)
        {
            bool loud = _utteranceMs > SpotAfterMs && rms > Math.Max(_level * 3, 600);
            _jump = loud ? _jump + 1 : 0;
            if (!loud) _level += (rms - _level) * (_level == 0 ? 1 : 0.03);
            if (_jump < 3) return;
            _jumped = [.. _lately];
            (_spotQuietMs, _spotPeak, _jump) = (0, rms, 0);
            return;
        }
        _jumped.Add(frame);
        _spotPeak = Math.Max(_spotPeak, rms);
        _spotQuietMs = rms < _spotPeak * 0.3 ? _spotQuietMs + Endpointer.FrameMs : 0;
        if (_spotQuietMs < SpotQuietMs && _jumped.Count * Endpointer.FrameMs < SpotMaxMs) return;
        var sound = _jumped;
        _jumped = null;
        // Only a stop is taken from this: everything else it hears is heard by the main stream too.
        if (StopIn(sound, hushed: false) || StopIn(sound, hushed: true))
        {
            _stopSaid = true;
            Raise(Partial, _told = "Stop.");
        }
    }

    /// <summary>Recognises a stretch on its own, the second way with what led up to the jump silenced.</summary>
    bool StopIn(List<short[]> sound, bool hushed)
    {
        var stream = _engine!.NewStream();
        if (hushed) _engine.Accept(stream, new float[SpotLeadFrames * Endpointer.FrameSamples]);
        for (int i = 0; i < sound.Count; i++)
            _engine.Accept(stream, hushed && i < SpotLeadFrames - 3 ? new float[sound[i].Length] : Samples(sound[i]));
        _engine.Accept(stream, Push);
        var found = SpottedStop().IsMatch(_engine.Text(stream));
        _engine.Free(stream);
        return found;
    }

    void Drop(bool noisy = false)
    {
        _engine!.Free(_stream);
        _stream = 0;
        _vad.Reset(noisy);
    }

    void Cut()
    {
        if (_stream != 0) Finish();
        _vad.Reset();
        _preroll.Clear();
        _zeroFrames = 0;
        _anySound = false;
    }

    // Windows gives exact zeros when the microphone is muted or blocked by the privacy setting. Only from the start:
    // noise suppression may well put out zeros later.
    void WatchForDeadMicrophone(double rms)
    {
        const string Silent = "the microphone only delivers silence: check that it is not muted and that Windows lets desktop apps use it";
        if (_anySound) return;
        if (rms > 0)
        {
            _anySound = true;
            if (_micProblem == Silent) _micProblem = null;
        }
        else if (++_zeroFrames == 3000 / Endpointer.FrameMs) _micProblem = Silent;
    }

    // A stop is never heard twice, so it is as quick as without the second model.
    void RaiseFinal(string streamed)
    {
        if (Final == null || _again is not { Ready: true } || _stopSaid || SpokenRules.HasStop(streamed))
        {
            Raise(Final, streamed);
            return;
        }
        var again = _again.Ask([.. _sound, .. new float[SecondTailSamples]]);
        _waiting.RemoveAll(answer => answer.Task.IsCompleted);
        _waiting.Add(again);
        Raise(Final, streamed, again);
    }

    /// <summary>Stops waiting for the second pass: those sentences go out as the streaming model heard them.</summary>
    void Hurry()
    {
        foreach (var answer in _waiting) answer.TrySetResult("");
        _waiting.Clear();
    }

    // In order, and off the worker thread so a slow handler never holds up recognition.
    void Raise(Action<string>? handler, string text, TaskCompletionSource<string>? better = null)
    {
        // Events keep their order, so a stop must not stand in line behind a sentence that is being heard again.
        if (_waiting.Count > 0 && better == null && SpokenRules.HasStop(text)) Hurry();
        if (handler == null) return;
        void Call(string words)
        {
            try { handler(words); }
            catch (Exception e) { Console.Error.WriteLine($"speech handler failed: {e.Message}"); }
        }
        _events = better == null
            ? _events.ContinueWith(_ => Call(text), TaskScheduler.Default)
            : _events.ContinueWith(async _ =>
            {
                if (await Task.WhenAny(better.Task, Task.Delay(SecondWaitMs)) != better.Task) better.TrySetResult("");
                var words = Clean(await better.Task);
                Call(words.Length > 0 ? words : text);
            }, TaskScheduler.Default).Unwrap();
    }

    static float[] Samples(short[] frame)
    {
        var samples = new float[frame.Length];
        for (int i = 0; i < frame.Length; i++) samples[i] = frame[i] / 32768f;
        return samples;
    }

    // "aboard" is what a buried "abort" tends to come out as.
    [GeneratedRegex(@"\b(stop|halt|abort|aboard|cancel)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SpottedStop();

    /// <summary>Empty when there is nothing but hesitation noises or punctuation.</summary>
    public static string Clean(string text)
    {
        text = text.Trim();
        return !text.Any(char.IsLetterOrDigit) || Hesitation().IsMatch(text) ? "" : text;
    }

    /// <summary>
    /// Sounds as if more is coming: "and", "the", "um" or a comma at the end, an opener such as "okay, I want you", or
    /// a verb still without its object. "in", "for" or "on" can end a sentence, and so can a question.
    /// </summary>
    public static bool Unfinished(string text) =>
        text.Length > 0 && (Dangling().IsMatch(text) || Opener().IsMatch(text) || VerbLeft().IsMatch(text)) && !Asked(text);

    /// <summary>A question, which may well end in "for" or "to". "What I want you to" is not one.</summary>
    static bool Asked(string text) => text.EndsWith('?') || Question().IsMatch(text);

    // Verbs that want an object. Those that are whole commands alone ("copy", "save", "play", "stop") are not here.
    const string Verb = "annotate|open|type|write|search|find|click|press|launch|start|make|create|send|show|tell|switch|select|move|" +
        "drag|add|put|set|turn|respond|reply|draw|highlight|explain|read|check|look|download|take|record|go|close|run|remember|google|message|share";

    [GeneratedRegex(@"^(\s*(uh+|um+|mm+|hm+|mhm|huh|ah+|eh|er+)\b[\s.,!?…-]*)+$", RegexOptions.IgnoreCase)]
    private static partial Regex Hesitation();

    [GeneratedRegex(@"(,|\.\.\.|…|\b(and|then|also|plus|but|or|because|so|like|um+|uh+|er+|to|of|with|from|into|at|about|the|a|an|my|your))[.]?$", RegexOptions.IgnoreCase)]
    private static partial Regex Dangling();

    [GeneratedRegex(@"^\W*(?:(?:okay|ok|so|now|well|hey|hi|um+|uh+|alright|all right|swoop|and|then|also|please)\b[\s,.!?]*)*" +
        @"(?:(?:(?:can|could|would|will) you|i (?:want|need)(?: you)?|i(?: would|'d) like(?: you)?|let's|let me|go ahead|" + Verb + @")(?: please)?)?[\s,.!?…]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Opener();

    [GeneratedRegex(@"\b(?:and|then|to|you|please)\s+(?:" + Verb + @")[.]?$", RegexOptions.IgnoreCase)]
    private static partial Regex VerbLeft();

    [GeneratedRegex(@"^\s*(what|where|who|which|why|how)\b(?!\s+(?:i|we|you)\b)\s+\S+\s+[^,]*[a-z]\??[.]?$", RegexOptions.IgnoreCase)]
    private static partial Regex Question();
}
