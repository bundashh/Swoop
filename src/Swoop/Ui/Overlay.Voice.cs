using Swoop.Voice;

namespace Swoop.Ui;

// The open microphone: keeping it open, and acting on what it hears (the rules are in Voice/SpokenRules.cs).
public sealed partial class Overlay
{
    const int SwallowMs = 30000;           // longer than the longest utterance

    IListener? _listener;
    readonly System.Windows.Forms.Timer _micTimer = new() { Interval = 2000 };
    readonly System.Windows.Forms.Timer _heardTimer = new() { Interval = 5000 };
    bool _micReady, _micTold, _micShown;
    bool _muted;                           // never saved: every launch starts as Settings.MicOnStart says
    int _micRestarts;
    string _heard = "";                    // words of a sentence still being spoken, shown on an idle bar
    long _heardSince;                      // when that sentence began, 0 between sentences
    long _ignoreBefore;                    // a sentence begun before this is not a command or an answer
    long _swallowUntil;                    // the rest of a sentence that stopped something

    /// <summary>A spoken command or instruction. What is typed raises <see cref="Submitted"/> instead.</summary>
    public event Action<string>? Spoken;

    /// <summary>Raised when the owner changes whether "Swoop" must be said.</summary>
    public event Action? VoiceChanged;

    public bool MicLive => !_muted && _listener is { Listening: true };

    /// <summary>A short notice that goes by itself, even while a task runs.</summary>
    public void Brief(string text) => Ui(() =>
    {
        _replyTimer.Stop();
        _reply = text.Trim();
        _sticky = false;
        _replyTimer.Interval = 3000;
        _replyTimer.Start();
        KeepOnTop();
        Arrange();
    });

    public void Attach(IListener listener)
    {
        _listener = listener;
        listener.Partial += text => Ui(() => OnPartial(text.Trim()));
        listener.Final += text => Ui(() => OnSpoken(text.Trim()));
    }

    /// <summary>The speech model has loaded: from now on the microphone is open whenever the owner wants it.</summary>
    public void BeginListening() => Ui(() =>
    {
        _micReady = true;
        SyncMic();
    });

    /// <summary>Makes the microphone match muted or not, and opens it again if it stopped by itself.</summary>
    void SyncMic()
    {
        if (_listener is not { } listener || !_micReady) return;
        if (_muted)
        {
            _micTimer.Stop();
            if (listener.Listening)
            {
                try { listener.Stop(); }
                catch (Exception e) { Log("listener stop: " + e.Message); }
            }
            ClearHeard();
            Invalidate();
            return;
        }
        _micTimer.Start();
        var was = listener.Listening;
        string? problem = null;
        if (!was)
        {
            try { listener.Start(); }
            catch (Exception e) { problem = e.Message; }
        }
        if (!listener.Listening) problem ??= listener.Problem ?? "it could not start";
        else if (was)
        {
            problem = listener.Problem;    // open, but delivering nothing
            if (problem is null) (_micRestarts, _micTold) = (0, false);
        }
        // One that opens and fails again and again is as broken as one that does not open.
        else if (++_micRestarts > 3) problem = "it keeps stopping";
        if (problem != null && !_micTold)
        {
            _micTold = true;
            Say($"Microphone: {problem}. I will keep trying.");
        }
        // This runs every two seconds, so repaint only for a change (a reopening counts as one).
        if (MicLive != _micShown || MicLive && !was) Invalidate();
        _micShown = MicLive;
    }

    void ToggleMic()
    {
        if (_muted && _listener is not { Available: true })
        {
            Say(_listener?.Problem ?? "Voice input is not available.");
            return;
        }
        SetMuted(!_muted);
    }

    void SetMuted(bool muted)
    {
        _muted = muted;
        (_micRestarts, _micTold) = (0, false);
        Log(muted ? "microphone muted" : "microphone on");
        SyncMic();
        Invalidate();
    }

    ToolStripMenuItem NameItem() => new("Only act when I say “Swoop” first", null, (_, _) =>
    {
        if (!InputOrigin.CurrentMessageIsHardware()) return;
        _settings.NeedSwoopFirst = !_settings.NeedSwoopFirst;
        VoiceChanged?.Invoke();
        Invalidate();
    });

    VoiceScene Scene => new(_busy, _autonomy != null, _mode == Mode.Confirm, _mode == Mode.Ask, _mode == Mode.Typing,
        _settings.NeedSwoopFirst);

    /// <summary>A sentence still being spoken. Only a stop is acted on this early.</summary>
    void OnPartial(string text)
    {
        if (_muted || text.Length == 0) return;
        var now = Environment.TickCount64;
        if (_heardSince == 0) _heardSince = now;
        if (now < _swallowUntil) return;
        if (Scene.Running && SpokenRules.HasStop(text))
        {
            _swallowUntil = now + SwallowMs;
            StopByVoice();
            return;
        }
        if (_busy || _mode != Mode.Bar) return;
        _heard = text;
        _heardTimer.Stop();
        _heardTimer.Start();
        SetState(UiState.Listening, text);
    }

    void OnSpoken(string text)
    {
        var began = _heardSince;
        _heardSince = 0;
        ClearHeard();
        if (_muted) return;
        if (Environment.TickCount64 < _swallowUntil)
        {
            _swallowUntil = 0;
            if (SpokenRules.IsMute(text)) MuteByVoice();   // "stop listening" stops the work and closes the microphone
            else if (SpokenRules.VoiceSwitch(text) == false) Spoken?.Invoke(text);   // "stop talking" also turns speech off
            return;
        }
        if (text.Length == 0) return;
        var early = began != 0 && began < _ignoreBefore;
        var (kind, words) = SpokenRules.Route(text, Scene);
        switch (kind)
        {
            case Heard.Stop:
                StopByVoice();
                if (SpokenRules.VoiceSwitch(text) == false) Spoken?.Invoke(text);
                break;
            case Heard.Mute: MuteByVoice(); break;
            case Heard.Refuse: CloseConfirm(false); break;
            // Talk that was going on before the question appeared is not an answer to it.
            case Heard.Answer when began == 0 || began >= _dialogShownAt: CloseAsk(words); break;
            case Heard.Command when !early: Spoken?.Invoke(words); break;
        }
    }

    void MuteByVoice()
    {
        SetMuted(true);
        Brief("Microphone muted. Click the mic to unmute.");
    }

    void StopByVoice()
    {
        Log("stopped by voice");
        StopEverything();
    }

    void ClearHeard()
    {
        _heardTimer.Stop();
        if (_heard.Length == 0) return;
        _heard = "";
        if (!_busy) SetState(UiState.Idle, "");
    }
}
