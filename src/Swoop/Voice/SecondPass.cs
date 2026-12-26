// Hears a finished sentence again, whole, with a more accurate model that cannot work on live sound.
using System.Collections.Concurrent;

namespace Swoop.Voice;

/// <summary>
/// The offline model on a thread of its own, so that a "stop" said while it works is not held up. Every answer may be
/// empty, which means: keep what the streaming model heard.
/// </summary>
internal sealed class SecondPass : IDisposable
{
    public const string Folder = "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8";

    readonly BlockingCollection<(float[] Sound, TaskCompletionSource<string> Text)> _jobs = new();
    readonly Thread _thread;
    volatile bool _ready;

    public SecondPass(string runtime, string model)
    {
        _thread = new Thread(() => Work(runtime, model)) { IsBackground = true, Name = "swoop-speech-again" };
        _thread.Start();
    }

    /// <summary>False while the model loads, and for good when it cannot be used.</summary>
    public bool Ready => _ready;

    /// <summary>Completing the result from outside gives up on it; one not yet started is then skipped.</summary>
    public TaskCompletionSource<string> Ask(float[] sound)
    {
        var text = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try { _jobs.Add((sound, text)); }
        catch (InvalidOperationException) { text.TrySetResult(""); } // closed
        return text;
    }

    void Work(string runtime, string model)
    {
        try
        {
            using var engine = new Sherpa.Offline(runtime, model, Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
            engine.Transcribe(new float[16000]); // so the first real sentence is not the slow one
            _ready = true;
            foreach (var (sound, text) in _jobs.GetConsumingEnumerable())
            {
                if (text.Task.IsCompleted) continue;
                try { text.TrySetResult(engine.Transcribe(sound)); }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"second speech pass failed: {e.Message}");
                    text.TrySetResult("");
                }
            }
        }
        catch (Exception e) { Console.Error.WriteLine($"second speech model not used: {e.Message}"); }
        finally
        {
            _ready = false;
            _jobs.CompleteAdding();
            foreach (var (_, text) in _jobs.GetConsumingEnumerable()) text.TrySetResult("");
        }
    }

    public void Dispose()
    {
        _jobs.CompleteAdding();
        _thread.Join(3000);
    }
}
