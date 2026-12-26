using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Swoop.Tests")]

namespace Swoop.Claude;

/// <summary>
/// One conversation held by a long-lived Claude Code process, plus an unused spare so Reset is instant.
/// The spare starts with the first turn and is dropped after a while without one, to save its memory.
/// A turn may name its model; processes are switched over the pipe, the spare ahead of time.
/// onLine is called one line at a time, usually on a thread-pool thread; it should hand work off rather than block.
/// If the process is lost, the next turn starts a new conversation and Turns counts from 1 again.
/// </summary>
public sealed class ClaudeModel : IModel
{
    private readonly Func<ICliProcess> _launch;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private ICliProcess? _active, _spare;
    private bool _used;          // the active process has received a turn
    private bool _dropped;       // the conversation ends in a request that was cancelled or failed
    private int _turns, _epoch;  // epoch changes when the conversation is deliberately thrown away
    private int _interrupts, _switches;
    private string? _wanted;      // the model the last turn asked for
    /// <summary>What each process has been switched to.</summary>
    private readonly ConditionalWeakTable<ICliProcess, string> _models = new();
    private bool _disposed;
    private bool _keepSpare;     // turns are coming in, so a second process is worth its memory
    private System.Threading.Timer? _idle;

    internal TimeSpan SpareIdle = TimeSpan.FromMinutes(5);
    internal TimeSpan SilenceTimeout = TimeSpan.FromSeconds(45);
    internal TimeSpan InterruptTimeout = TimeSpan.FromSeconds(1.5);
    internal bool LastTurnThought { get; private set; }
    private static readonly TimeSpan InterruptRepeat = TimeSpan.FromMilliseconds(25);

    // Without this the model sometimes carries out the cancelled request along with the next one.
    internal const string DroppedNote = "(The previous request was cancelled or failed. Do not carry it out or continue it.)\n";

    public ClaudeModel(Settings settings) : this(Launcher(settings)) { }

    internal ClaudeModel(Func<ICliProcess> launch) => _launch = launch;

    public int Turns { get { lock (_gate) return _turns; } }

    private static Func<ICliProcess> Launcher(Settings settings) => () =>
    {
        var cwd = Path.Combine(AppContext.BaseDirectory, "claude-cwd");
        Directory.CreateDirectory(cwd);
        return new CliProcess(CliProcess.StartInfo(settings, cwd));
    };

    public Task WarmAsync(CancellationToken ct = default) => Task.Run(Fill, ct);

    // Start-up failures are swallowed here; the next SendAsync hits them again and reports them.
    private void Fill()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                var active = Active();
                if (_wanted is { } model && !_used) Switch(active, model);
                FillSpare();
            }
        }
        catch (Exception e) { Debug.WriteLine($"claude warm-up failed: {e.Message}"); }
    }

    private void FillSpare()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed || !_keepSpare) return;
                if (_spare is not { HasExited: false }) _spare = _launch();
                if (_wanted is { } model) Switch(_spare, model);
            }
        }
        catch (Exception e) { Debug.WriteLine($"claude warm-up failed: {e.Message}"); }
    }

    private void DropSpare()
    {
        lock (_gate)
        {
            if (_disposed || _sending.CurrentCount == 0) return;  // a turn is running; it restarts the clock
            _keepSpare = false;
            if (_spare is not { } spare) return;
            _spare = null;
            Task.Run(spare.Kill);
        }
    }

    /// <summary>Puts a process on a model, if it is not already. The write is queued ahead of any turn.</summary>
    private void Switch(ICliProcess process, string model)
    {
        lock (_gate)
        {
            if (_models.TryGetValue(process, out var on) && on == model) return;
            _models.AddOrUpdate(process, model);
            try
            {
                process.WriteAsync(CliInput.SetModel(++_switches, model))
                    .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (IOException) { }  // the process has gone; the turn finds out
        }
    }

    /// <summary>The process holding the conversation, replaced if it has died. Call under the lock.</summary>
    private ICliProcess Active()
    {
        if (_active is { HasExited: false }) return _active;
        Discard();
        _active = _spare is { HasExited: false } ? _spare : null;
        if (_active != null) _spare = null;
        return _active ??= _launch();
    }

    /// <summary>Drop the active process and its conversation. Call under the lock.</summary>
    private void Discard()
    {
        var old = _active;
        _active = null;
        _used = _dropped = false;
        _turns = 0;
        if (old != null) Task.Run(old.Kill);
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _turns = 0;
            if (_used || _active is { HasExited: true })
            {
                _epoch++;
                Discard();
                if (_spare is { HasExited: false }) (_active, _spare) = (_spare, null);
            }
        }
        Task.Run(Fill);
    }

    /// <summary>
    /// For a setting the CLI takes only at start, such as --effort: processes started before the change are
    /// replaced. A turn in flight finishes on its own process, which the Reset after it throws away.
    /// </summary>
    public void Relaunch()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_spare is { } spare)
            {
                _spare = null;
                Task.Run(spare.Kill);
            }
            if (!_used) Discard();
        }
        Task.Run(Fill);
    }

    public async Task<TurnResult> SendAsync(UserTurn turn, Action<string> onLine, CancellationToken ct)
    {
        var reader = new TurnReader(onLine, ct);
        try { await _sending.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return reader.ToResult(cancelled: true); }
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                if (ct.IsCancellationRequested) return reader.ToResult(cancelled: true);
                reader = new TurnReader(onLine, ct);
                ICliProcess process;
                int epoch;
                bool dropped;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    process = Active();
                    epoch = _epoch;
                    dropped = _dropped;
                    _used = true;
                    _dropped = false;
                    _turns++;
                    if (turn.Model != null) _wanted = turn.Model;
                    _keepSpare = true;
                    _idle?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
                while (process.Output.TryRead(out _)) { }
                var message = CliInput.User(dropped ? turn with { Text = DroppedNote + turn.Text } : turn);

                bool alive;
                try
                {
                    if (turn.Model != null) Switch(process, turn.Model);
                    var write = process.WriteAsync(message);
                    await write.WaitAsync(SilenceTimeout, ct).ConfigureAwait(false);
                    _ = Task.Run(FillSpare);  // after the write, so starting it does not hold up this turn
                    alive = await ReadTurn(process, reader, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Lose(process);  // cancelled mid-write: the pipe holds half a message
                    return reader.ToResult(cancelled: true);
                }
                catch (TimeoutException)
                {
                    Lose(process);
                    return reader.ToResult(ct.IsCancellationRequested,
                        $"Claude did not respond for {SilenceTimeout.TotalSeconds:0} s.");
                }
                catch (IOException) { alive = false; }

                LastTurnThought = reader.Thought;
                if (alive)
                {
                    if (reader.AuthFailed) Lose(process, spareToo: true);  // start over after the owner logs in
                    var result = reader.ToResult(ct.IsCancellationRequested);
                    if (result.Cancelled || result.Error != null)
                        lock (_gate) _dropped = _active == process;
                    return result;
                }

                bool abandoned;
                lock (_gate) abandoned = epoch != _epoch || _disposed;
                var stderr = process.ErrorTail;
                Lose(process);
                if (abandoned || ct.IsCancellationRequested) return reader.ToResult(cancelled: true);
                if (attempt == 0 && !reader.Started) continue;
                return reader.ToResult(false, "Claude Code stopped unexpectedly." + (stderr.Length > 0 ? " " + stderr : ""));
            }
        }
        catch (Exception e) when (e is not ObjectDisposedException)
        {
            return reader.ToResult(ct.IsCancellationRequested, $"Could not run Claude Code: {e.Message}");
        }
        finally
        {
            _sending.Release();
            lock (_gate)
                if (!_disposed)
                    (_idle ??= new System.Threading.Timer(_ => DropSpare())).Change(SpareIdle, Timeout.InfiniteTimeSpan);
        }
    }

    private void Lose(ICliProcess process, bool spareToo = false)
    {
        lock (_gate)
        {
            if (_active == process) Discard();
            if (spareToo && _spare is { } spare)
            {
                _spare = null;
                Task.Run(spare.Kill);
            }
        }
        process.Kill();
    }

    /// <summary>Reads until the result message. False if the process ended first; TimeoutException if it went silent.</summary>
    private async Task<bool> ReadTurn(ICliProcess process, TurnReader reader, CancellationToken ct)
    {
        var output = process.Output;
        var interrupting = new Stopwatch();
        var nextInterrupt = TimeSpan.Zero;
        while (true)
        {
            while (!reader.Done && output.TryRead(out var line)) reader.Feed(line);
            if (reader.Done) return true;

            if (ct.IsCancellationRequested)
            {
                if (!interrupting.IsRunning) interrupting.Start();
                if (interrupting.Elapsed > InterruptTimeout)
                {
                    Lose(process);
                    return true;
                }
                // Repeated because the CLI ignores an interrupt that arrives before the turn has begun.
                if (interrupting.Elapsed >= nextInterrupt)
                {
                    nextInterrupt = interrupting.Elapsed + InterruptRepeat;
                    await process.WriteAsync(CliInput.Interrupt(Interlocked.Increment(ref _interrupts)))
                        .WaitAsync(InterruptTimeout).ConfigureAwait(false);
                }
            }

            using var wait = interrupting.IsRunning ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(interrupting.IsRunning ? InterruptRepeat : SilenceTimeout);
            try
            {
                if (!await output.WaitToReadAsync(wait.Token).ConfigureAwait(false)) return false;
            }
            catch (OperationCanceledException)
            {
                if (!ct.IsCancellationRequested) throw new TimeoutException();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        ICliProcess?[] processes;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _epoch++;
            _idle?.Dispose();
            processes = [_active, _spare];
            _active = _spare = null;
        }
        await Task.Run(() =>
        {
            foreach (var process in processes) process?.Kill();
        }).ConfigureAwait(false);
    }
}
