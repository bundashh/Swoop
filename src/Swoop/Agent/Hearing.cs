namespace Swoop.Agent;

// The owner goes on talking while a task runs: nothing is done while they are mid-sentence, and what they add joins
// the task. Before anything was done it becomes part of the request, which is planned again as a whole.
public sealed partial class AgentRunner
{
    readonly object _hear = new();
    TaskCompletionSource? _speaking; // set while the owner is mid-sentence
    volatile Job? _job;

    /// <summary>Talk that goes on, a television for one, must not hold a task for ever.</summary>
    public TimeSpan MaxHold { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Additions that arrived too late for their task: to be run as requests of their own.</summary>
    public event Action<string>? Unheard;

    /// <summary>Whether the owner is mid-sentence. Safe from any thread.</summary>
    public void OwnerSpeaking(bool speaking)
    {
        lock (_hear)
        {
            if (speaking) _speaking ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            else
            {
                _speaking?.TrySetResult();
                _speaking = null;
            }
        }
    }

    async Task HoldAsync(CancellationToken ct)
    {
        Task? done;
        lock (_hear) done = _speaking?.Task;
        if (done is null) return;
        _ui.Status("Listening");
        try { await done.WaitAsync(MaxHold, ct).ConfigureAwait(false); }
        catch (TimeoutException) { OwnerSpeaking(false); }
    }

    /// <summary>
    /// Before something is done: waits for the owner to finish the sentence. False when they added to the request,
    /// which the model has to hear first.
    /// </summary>
    async Task<bool> ClearToActAsync(Job job, CancellationToken ct)
    {
        await HoldAsync(ct).ConfigureAwait(false);
        return job.Auto is not null || job.Commit();
    }

    sealed partial class Job
    {
        const int AddedMax = 20;
        readonly List<string> _added = [];
        CancellationTokenSource? _turn;
        bool _closed;

        /// <summary>Something has been done or said as an answer: the request can no longer just be planned again.</summary>
        public bool Committed { get; private set; }
        public bool Unheard { get { lock (_added) return _added.Count > 0; } }

        public bool Add(string text)
        {
            var line = Messages.Clean(text.Trim(), 1000, keepQuotes: true);
            lock (_added)
            {
                if (_closed || Ct.IsCancellationRequested || line.Length == 0 || _added.Count >= AddedMax) return false;
                _added.Add(line);
                if (!Committed) _ = _turn?.CancelAsync(); // what is being planned is out of date
                return true;
            }
        }

        public bool Commit()
        {
            lock (_added)
            {
                if (_added.Count > 0) return false;
                return Committed = true;
            }
        }

        public string[] Take()
        {
            lock (_added)
            {
                string[] fresh = [.. _added];
                _added.Clear();
                return fresh;
            }
        }

        /// <summary>Takes no more, unless something is still unheard: then the task is not over.</summary>
        public bool TryClose()
        {
            lock (_added) return _closed = _added.Count == 0;
        }

        /// <summary>A token for one turn, which an addition cancels without stopping the task.</summary>
        public CancellationToken BeginTurn()
        {
            lock (_added)
            {
                _turn = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                if (_added.Count > 0 && !Committed) _turn.Cancel();
                return _turn.Token;
            }
        }

        public void EndTurn()
        {
            lock (_added)
            {
                _turn?.Dispose();
                _turn = null;
            }
        }

        /// <summary>The task is over; what it never heard is returned, unless the owner stopped it.</summary>
        public string[] Close(bool stopped)
        {
            lock (_added) _closed = true;
            var left = Take();
            return stopped ? [] : left;
        }
    }
}
