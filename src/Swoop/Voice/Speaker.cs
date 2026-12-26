using System.Collections.Concurrent;
using System.Reflection;

namespace Swoop.Voice;

/// <summary>
/// Reads short replies with Windows' own voice (SAPI.SpVoice, late-bound COM). Off unless Settings.SpeakReplies.
/// It keeps what is being said, so the open microphone can tell Swoop's own voice from the owner's.
/// </summary>
public sealed class Speaker(Settings settings, Action<string> log) : IDisposable
{
    const int Async = 1, Purge = 2, NotXml = 16, RecentMs = 3000;

    readonly object _gate = new();
    readonly BlockingCollection<(string Text, int Turn)> _queue = [];
    Thread? _thread;
    int _turn;
    string _text = "";
    bool _speaking;
    long _ended = long.MinValue / 2;

    /// <summary>What is being said or was said last, whether it is still going, and when it ended (TickCount64).</summary>
    public (string Text, bool Speaking, long Ended) Heard
    {
        get { lock (_gate) return (_text, _speaking, _ended); }
    }

    public void Say(string text)
    {
        text = text.Trim();
        if (!settings.SpeakReplies || text.Length == 0) return;
        lock (_gate)
        {
            if (_queue.IsAddingCompleted) return;
            // The end of the one being cut off may still be heard.
            _text = _speaking || Environment.TickCount64 - _ended < RecentMs ? _text + " " + text : text;
            _speaking = true;                     // before any sound, so none of it is taken for the owner
            _queue.Add((text, ++_turn));
            if (_thread is null)
            {
                _thread = new Thread(Work) { IsBackground = true, Name = "swoop-voice" };
                _thread.Start();
            }
        }
    }

    public void Silence()
    {
        lock (_gate)
        {
            if (!_speaking) return;
            _turn++;
            (_speaking, _ended) = (false, Environment.TickCount64);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_queue.IsAddingCompleted) return;
            Silence();
            _queue.CompleteAdding();
        }
        _thread?.Join(1000);
    }

    bool Current(int turn) => Volatile.Read(ref _turn) == turn;

    void Work()
    {
        object? voice = null;
        foreach (var (text, turn) in _queue.GetConsumingEnumerable())
        {
            if (!Current(turn)) continue;
            try
            {
                voice ??= Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice", true)!)!;
                Call(voice, "Speak", text, Async | Purge | NotXml);
                var limit = Environment.TickCount64 + 10_000 + text.Length * 200L;
                while (Call(voice, "WaitUntilDone", 40) is false)
                {
                    if (Current(turn) && Environment.TickCount64 < limit) continue;
                    Call(voice, "Speak", "", Async | Purge | NotXml);
                    break;
                }
            }
            catch (Exception e) { log("speech: " + (e.InnerException ?? e).Message); }
            lock (_gate)
                if (_turn == turn) (_speaking, _ended) = (false, Environment.TickCount64);
        }
    }

    static object? Call(object voice, string method, params object[] args) =>
        voice.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, voice, args);
}
