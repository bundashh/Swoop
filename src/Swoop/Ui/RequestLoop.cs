using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Swoop.Ui;

/// <summary>
/// Runs one request at a time. A new typed request, or "stop", cancels the one in flight; spoken ones wait their turn.
/// </summary>
public sealed partial class RequestLoop
{
    const int MaxWaiting = 8;
    const long RepeatMs = 4000;

    // "wait for it to load" and "wait 5 seconds" are instructions of their own, not corrections.
    [GeneratedRegex(@"^(?:no|wait|actually|instead)\b(?![-'’])(?!\s+(?:for|until|till|\d))", RegexOptions.IgnoreCase)]
    private static partial Regex Correction();

    static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "stop", "stop stop", "stop it", "stop that", "stop now", "cancel", "cancel that", "abort", "halt",
        "never mind", "nevermind", "swoop stop",
    };

    readonly Func<string, CancellationToken, Task<TaskOutcome>> _run;
    readonly Action<bool> _busy;
    readonly Action<string> _say;
    readonly FileLog _log;
    readonly Func<string> _model;
    readonly object _gate = new();
    CancellationTokenSource? _cts;
    Task _current = Task.CompletedTask;
    readonly Queue<string> _waiting = new();
    (string Text, long At) _heard = ("", 0);
    int _stops;

    /// <summary>Offered spoken words first while a task runs; true if the running task took them.</summary>
    public Func<string, bool>? Steer { get; set; }
    /// <summary>A spoken instruction is waiting for the running task to end.</summary>
    public event Action<string>? Queued;
    /// <summary>Milliseconds, for telling a repeat.</summary>
    public Func<long> Ticks { get; set; } = () => Environment.TickCount64;

    public RequestLoop(Func<string, CancellationToken, Task<TaskOutcome>> run, Action<bool> busy, Action<string> say,
        FileLog log, Func<string> model)
    {
        (_run, _busy, _say, _log, _model) = (run, busy, say, log, model);
    }

    public bool Busy { get { lock (_gate) return _cts != null; } }

    public static bool IsStop(string text) =>
        StopWords.Contains(string.Join(' ', text.Split([' ', ',', '.', '!', '?'], StringSplitOptions.RemoveEmptyEntries)));

    [GeneratedRegex(@"^\W*(?:swoop\W+)?clear\s+(?:the\s+)?context(?:\W+please)?\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex ClearWords();

    public static bool IsClearContext(string text) => ClearWords().IsMatch(text);

    /// <summary>Whatever is being read out is over: stopped, cleared or replaced.</summary>
    public Action? Hush { get; set; }

    /// <summary>Drops whatever the conversation carries. Runs once the cancelled request has wound down.</summary>
    public Action? Forget { get; set; }

    /// <summary>Stops what runs, forgets the waiting instructions, then forgets the conversation. No model call.</summary>
    public Task ClearContext()
    {
        CancellationTokenSource? cts;
        Task done;
        lock (_gate)
        {
            _waiting.Clear();
            _stops++;
            _heard = ("", 0);
            cts = _cts;
            // Later requests start after this, so it cannot wipe one of them.
            done = _current = _current.ContinueWith(_ =>
            {
                try { Forget?.Invoke(); }
                catch (Exception e) { _log.Write("clear context: " + e.Message); }
            }, TaskScheduler.Default);
        }
        cts?.Cancel();
        Hush?.Invoke();
        return done;
    }

    public Task Submit(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return Task.CompletedTask;
        if (IsStop(text)) return Stop();
        if (IsClearContext(text)) return ClearContext();
        Hush?.Invoke();
        CancellationTokenSource? old;
        Task task;
        lock (_gate)
        {
            old = _cts;
            task = Start(text);
        }
        old?.Cancel();
        return task;
    }

    /// <summary>
    /// Words heard while the mic is open: run now if idle, else steer the running task, replace it (a correction),
    /// or wait in line.
    /// </summary>
    public void SubmitSpoken(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (IsStop(text)) { Stop(); return; }
        if (IsClearContext(text)) { ClearContext(); return; }
        var said = text.TrimEnd('.', '!', '?', ',', ' ');
        int stops;
        lock (_gate)
        {
            // A cancelled task only has to unwind: nothing to steer or wait behind.
            if (_cts is null || _cts.IsCancellationRequested) { Heard(said); Start(text); return; }
            if (Ticks() - _heard.At < RepeatMs && said.Equals(_heard.Text, StringComparison.OrdinalIgnoreCase)) return;
            Heard(said);
            stops = _stops;
        }
        if (Steer?.Invoke(text) == true) return;

        CancellationTokenSource? old = null;
        lock (_gate)
        {
            if (stops != _stops) return;   // "stop" came after these words
            if (_cts is null) { Start(text); return; }
            if (Correction().IsMatch(text))
            {
                old = _cts;
                Start(text);
            }
            else if (_waiting.Count < MaxWaiting) _waiting.Enqueue(text);
            else
            {
                _log.Write($"spoken instruction dropped, {MaxWaiting} already waiting");
                _heard = ("", 0);
                text = "";
            }
        }
        if (old != null) old.Cancel();
        else if (text.Length == 0) _say($"{MaxWaiting} instructions are already waiting; say that again later.");
        else Queued?.Invoke(text);
    }

    /// <summary>Cancels the running request and forgets the waiting ones; the task completes when it has wound down.</summary>
    public Task Stop()
    {
        CancellationTokenSource? cts;
        Task current;
        lock (_gate)
        {
            _waiting.Clear();
            _stops++;
            (cts, current) = (_cts, _current);
        }
        cts?.Cancel();
        Hush?.Invoke();
        return current;
    }

    void Heard(string said) => _heard = (said, Ticks());

    /// <summary>Under the lock. The caller cancels what was running.</summary>
    Task Start(string text)
    {
        var cts = new CancellationTokenSource();
        var previous = _current;
        _cts = cts;
        return _current = Task.Run(() => RunOne(text, previous, cts));
    }

    async Task RunOne(string text, Task previous, CancellationTokenSource cts)
    {
        // The runner drives one mouse and one conversation: let the old request finish unwinding first.
        try { await previous.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { _log.Write("previous request did not stop within 5 s"); }

        var clock = Stopwatch.StartNew();
        try
        {
            if (cts.IsCancellationRequested) return;
            _busy(true);
            var outcome = await _run(text, cts.Token);
            _log.Write(Describe(text, _model(), outcome, clock.Elapsed, cts.IsCancellationRequested));
        }
        catch (OperationCanceledException)
        {
            _log.Write(Describe(text, _model(), null, clock.Elapsed, true));
        }
        catch (Exception e)
        {
            _log.Write(Describe(text, _model(), null, clock.Elapsed, false) + $" error=\"{Clean(e.Message, 300)}\"");
            _say("Something went wrong: " + e.Message);
        }
        finally
        {
            bool last;
            lock (_gate)
            {
                last = _cts == cts;
                if (last && _waiting.TryDequeue(out var next))
                {
                    Start(next);
                    last = false;
                }
                else if (last) _cts = null;
            }
            if (last) _busy(false);
        }
    }

    public static string Describe(string request, string model, TaskOutcome? outcome, TimeSpan wall, bool cancelled)
    {
        var line = new StringBuilder("request ");
        line.Append(outcome is { ModelTurns: 0 } ? "route=fast" : "route=model").Append(" model=").Append(model);
        line.Append(" first_action_ms=").Append(outcome?.FirstAction is { } f ? ((long)f.TotalMilliseconds).ToString() : "-");
        line.Append(" total_ms=").Append((long)(outcome?.Elapsed ?? wall).TotalMilliseconds);
        line.Append(" turns=").Append(outcome?.ModelTurns.ToString() ?? "-");
        line.Append(" actions=").Append(outcome?.Actions.ToString() ?? "-");
        line.Append(" result=").Append(cancelled ? "cancelled" : outcome is { Success: true } ? "ok" : "failed");
        line.Append(" text=\"").Append(Clean(request, 80)).Append('"');
        return line.ToString();
    }

    static string Clean(string text, int max)
    {
        text = text.ReplaceLineEndings(" ").Replace('"', '\'');
        return text.Length <= max ? text : text[..max] + "…";
    }
}

/// <summary>Appends timestamped lines; never throws into the caller.</summary>
public sealed class FileLog
{
    const long MaxBytes = 2_000_000;
    readonly object _gate = new();

    public string Path { get; }

    public FileLog(string path) => Path = path;

    /// <summary>logs/ beside the bin folder the exe runs from, else beside the exe.</summary>
    public static string Folder
    {
        get
        {
            var exe = new DirectoryInfo(AppContext.BaseDirectory);
            var root = exe.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) && exe.Parent != null ? exe.Parent : exe;
            return System.IO.Path.Combine(root.FullName, "logs");
        }
    }

    public void Write(string line)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                if (new FileInfo(Path) is { Exists: true, Length: > MaxBytes }) File.Move(Path, Path + ".old", true);
                File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line.ReplaceLineEndings(" ")}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
