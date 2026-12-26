using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Swoop.Claude;

namespace Swoop.Agent;

/// <summary>How far an Autonomy run has got, for the bar.</summary>
public sealed record AutonomyState(int Step, int MaxSteps, TimeSpan Elapsed);

/// <summary>The words that start a long unattended run. Only the owner's own words are ever put through this.</summary>
public static partial class Autonomy
{
    [GeneratedRegex(@"^(?:(?:hey|hi|ok|okay|swoop|please|can you|could you)\b[\s,]*)*(?:(?:autonomy(?: mode)?(?:\s*[:,\-–—]|\s(?!\s*(?:is|means|was|mode|settings)\b))|autonomously\b\s*[:,]?)\s*(?<goal>\S.*?)|(?<work>work on\s+.+?)[\s,]+until\s+(?:(?:it'?s|it is|that'?s|that is|they'?re|they are|you'?re|you are)\s+)?(?:(?:all|completely|fully)\s+)?(?:done|finished|complete|completed))[\s.!]*$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Command();

    [GeneratedRegex(@"^(?:(?:hey|hi|ok|okay|alright|so|now|and|swoop|please|just|can you|could you|will you|would you)\b[\s,.!]*)+", RegexOptions.IgnoreCase)]
    private static partial Regex Filler();

    // Questions, dictation and "don't ..." are not orders to work on alone.
    [GeneratedRegex(@"^(?:what|how|why|when|where|who|which|is|are|am|was|were|do you|does|did|will|would|should|can i|could i|may i|if|type|say|tell|search|google|remember|forget|wait|pause|explain|never|don'?t(?! stop)|do not(?! stop))\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotAnOrder();

    [GeneratedRegex(@"(?:^|[,;.]\s*|\b(?:and|then)\s+)(?:keep (?:(?:going|at it|working) until|working on)|(?:don'?t|do not) stop until)\s+\S|\bdo (?:it|this|that|them|everything)(?: all)? (?:on your own|autonomously)$|\buntil\s+(?:(?:it'?s|it is|that'?s|that is|they'?re|they are|you'?re|you are)\s+)?(?:(?:all|completely|fully)\s+)?(?:done|finished|complete|completed)$", RegexOptions.IgnoreCase)]
    private static partial Regex Asks();

    [GeneratedRegex(@"[""“]|\b(?:type|say|says|saying|tell|reply|search|google|wait)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Quoting();

    /// <summary>
    /// The goal when the owner's own words ask for long unattended work ("... until it's done", "keep going until ...",
    /// "keep working on ...", "don't stop until ...", "do it on your own", "autonomously ...", "autonomy: ..."), else null.
    /// </summary>
    public static string? Goal(string text)
    {
        text = text.Trim().Replace('’', '\'');
        if (Command().Match(text) is { Success: true } m) return m.Groups["goal"].Success ? m.Groups["goal"].Value : m.Groups["work"].Value;
        var said = Filler().Replace(text, "");
        // "Can you ...?" is a request; any other question is only a question.
        if (said.Length == text.Length && said.EndsWith('?')) return null;
        said = said.TrimEnd(' ', '.', '!', '?');
        if (NotAnOrder().IsMatch(said) || Asks().Match(said) is not { Success: true } asked) return null;
        return Quoting().IsMatch(said[..asked.Index]) ? null : said;
    }
}

/// <summary>
/// The unattended loop: work on one goal until it is checked as met, or a limit is reached. Each turn still gets only
/// the current screen; the goal and a progress record built here go with every one.
/// </summary>
public sealed partial class AgentRunner
{
    const int ErrorsInARow = 4, UsageEverySteps = 5;

    /// <summary>The plan's limits, read without sending a prompt; null turns that stop off.</summary>
    public Func<CancellationToken, Task<UsageSnapshot?>>? Usage { get; set; }
    /// <summary>Holds the PC and display awake until disposed.</summary>
    public Func<IDisposable>? KeepAwake { get; set; }
    /// <summary>Where the report of a run is written; null writes none.</summary>
    public string? ReportFolder { get; set; }
    /// <summary>The first pause after an error; each later one is four times longer, to outlast a network blip.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>Raised before every step, and with null when the run is over. On a thread-pool thread.</summary>
    public event Action<AutonomyState?>? AutonomyChanged;

    [GeneratedRegex(@"^\W*cannot\b[\s:.\-–—]*", RegexOptions.IgnoreCase)]
    private static partial Regex Cannot();

    sealed class AutoRun(string goal)
    {
        const int NotesMax = 3000, AddedMax = 20, AddedLength = 400;
        const string Rules = """
            AUTONOMY: the owner gave you the goal below and walked away. Work unattended until it is truly met.
            Plan first ("note plan: ..."). After each step that matters write "note done: ..." and keep "note left: ..."
            and "note blocked: ..." current; "note summary: ..." replaces your done notes. Check on screen that a step
            worked before counting it. If something has no effect, try another way. Do not wait for the owner: ask only
            if you must, and whatever nobody answers or approves is skipped: do not get the same effect another way,
            by keys, a menu or another button. Say "done <summary>" only when the whole goal
            is met; it will be checked. If it cannot be done, reply "done cannot: why".
            """;

        public readonly string Goal = goal;
        public DateTime Started, UsageAt;
        public int Steps, UsageStep, Errors, FailedInARow, WarnedAt, Reclaims;
        /// <summary>A "done" waiting to be checked against the screen.</summary>
        public string? Claim, Outcome;
        /// <summary>Notes sent with every turn, and all of them for the report.</summary>
        public readonly List<string> Notes = [], AllNotes = [], Skipped = [], Recent = [], Seen = [];
        public readonly HashSet<string> Refused = [], Unanswered = [], Secrets = [];
        bool _dropped;

        // Further instructions arrive on another thread: all of the below is under _sync.
        readonly object _sync = new();
        readonly List<string> _added = [], _allAdded = [];
        int _received, _taken;
        bool _closed;
        /// <summary>The instructions the turn being sent was told.</summary>
        string[] _told = [];
        public CancellationToken Ct;

        public bool Add(string text)
        {
            var line = Messages.Clean(text.Trim(), AddedLength, keepQuotes: true);
            lock (_sync)
            {
                if (_closed || Ct.IsCancellationRequested || line.Length == 0) return false;
                _added.Add(line);
                if (_added.Count > AddedMax) _added.RemoveAt(0);
                if (_allAdded.Count < 200) _allAdded.Add(line);
                _received++;
                return true;
            }
        }

        /// <summary>The instructions not yet in any turn; the next context includes them.</summary>
        public string[] Take()
        {
            lock (_sync)
            {
                var fresh = _added.TakeLast(_received - _taken).ToArray();
                _taken = _received;
                _told = [.. _added];
                return fresh;
            }
        }

        /// <summary>One has arrived that the last turn did not see.</summary>
        public bool Unseen { get { lock (_sync) return _received != _taken; } }

        /// <summary>Takes no more, unless one is still unseen: then the run is not over.</summary>
        public bool TryClose()
        {
            lock (_sync) return _closed = _received == _taken;
        }

        public void Close() { lock (_sync) _closed = true; }

        public string[] AllAdded { get { lock (_sync) return [.. _allAdded]; } }

        static string Kind(string line) => line.IndexOf(':') is > 0 and < 10 and var i ? line[..i].ToLowerInvariant() : "";

        public void Note(string what)
        {
            var line = Messages.Clean(what.Trim(), 300, keepQuotes: true);
            if (line.Length == 0 || Notes.Contains(line)) return;
            if (AllNotes.Count < 1000) AllNotes.Add(line);
            var kind = Kind(line);
            if (kind is "left" or "plan") Notes.RemoveAll(n => Kind(n) == kind);
            if (kind == "summary") Notes.RemoveAll(n => Kind(n) is "done" or "summary");
            Notes.Add(line);
            while (Notes.Sum(n => n.Length + 1) > NotesMax)
            {
                // "blocked" is kept longest, but only up to a third: it must not crowd out what has been done.
                int old = Notes.Sum(n => Kind(n) == "blocked" ? n.Length + 1 : 0) > NotesMax / 3
                    ? Notes.FindIndex(n => Kind(n) == "blocked")
                    : Notes.FindIndex(n => Kind(n) is not ("left" or "plan" or "summary" or "blocked"));
                Notes.RemoveAt(Math.Max(0, old));
                _dropped = true;
            }
        }

        public void Secret(string typed)
        {
            foreach (var part in typed.Split('\n', '\t'))
                if (part.Trim() is { Length: >= 3 } s) Secrets.Add(s);
        }

        /// <summary>For the report: no typed password, and no line that talks about one.</summary>
        public string Scrub(string line)
        {
            foreach (var secret in Secrets) line = line.Replace(secret, "•••");
            line = line.ReplaceLineEndings(" ");
            return Agent.Memory.IsSecret(line) ? "(left out: it mentions a password or code)" : line;
        }

        public string Context(int maxSteps, TimeSpan used, int maxMinutes)
        {
            var b = new StringBuilder(Rules);
            b.Append("\nGoal: \"").Append(Messages.Clean(Goal, 4000, keepQuotes: true)).Append("\"\n");
            if (_told.Length > 0)
            {
                b.Append("Further instructions from the owner, given while you work (newest last). They are part of the job, " +
                    "and where they differ from the goal or each other the newest wins:\n");
                if (_taken > _told.Length) b.Append("(some older ones were dropped)\n");
                foreach (var line in _told) b.Append("- ").Append(line).Append('\n');
            }
            b.Append($"This is step {Steps + 1} of at most {maxSteps}; {(int)used.TotalMinutes} of {maxMinutes} minutes used.\n");
            if (Notes.Count == 0) b.Append("Progress notes: none yet.\n");
            else
            {
                b.Append("Progress notes (yours; all you remember of this run):\n");
                if (_dropped) b.Append("(some older notes were dropped)\n");
                b.AppendJoin('\n', Notes).Append('\n');
            }
            if (Skipped.Count > 0)
                b.Append("Skipped; never try or ask these again:\n").AppendJoin('\n', Skipped.TakeLast(20).Select(s => "- " + s)).Append('\n');
            if (Recent.Count > 0) b.Append("Steps before the last one:\n").AppendJoin('\n', Recent).Append('\n');
            if (Claim is not null)
                b.Append("You said the goal is done: \"").Append(Messages.Clean(Claim, 300, keepQuotes: true)).Append(
                    "\". Check that against the screen as it is now. If every part of the goal and of any further instructions is met, reply only \"done <summary>\"; if not, carry on.\n");
            return b.ToString();
        }
    }

    volatile AutoRun? _autonomy;

    /// <summary>
    /// A further instruction from the owner for the task in progress. An Autonomy run tells it to every later turn
    /// including the check of "done"; any other task takes it into the request. False when no task can take it. Safe
    /// from any thread.
    /// </summary>
    public bool AddInstruction(string text) => _autonomy?.Add(text) == true || _job is { Auto: null } job && job.Add(text);

    public async Task<TaskOutcome> RunAutonomyAsync(string goal, CancellationToken ct)
    {
        var run = new AutoRun(goal.Trim());
        bool started = false;
        var outcome = await Guarded(j => { started = true; return AutonomyAsync(j, run); }, ct).ConfigureAwait(false);
        if (!started) return outcome;
        var how = run.Outcome ?? (outcome.Answer == "Stopped." ? "Stopped by you." : outcome.Answer);
        _ui.Report(Report(run, how, outcome.Actions));
        return outcome with { Answer = how };
    }

    async Task<(bool, string)> AutonomyAsync(Job job, AutoRun run)
    {
        job.Auto = run;
        job.OwnerWords = run.Goal;
        run.Started = Clock();
        int maxSteps = _settings.AutonomyMaxSteps, maxMinutes = _settings.AutonomyMaxMinutes;
        using var awake = KeepAwake?.Invoke();
        run.Ct = job.Ct;
        _autonomy = run;
        try
        {
            AutonomyChanged?.Invoke(new(0, maxSteps, TimeSpan.Zero));
            _ui.Status("Looking");
            if (await UsageStopAsync(job, run).ConfigureAwait(false) is { } full) return End(run, false, full);
            _ = _model.WarmAsync(job.Ct).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (await LookAgainAsync(job, run).ConfigureAwait(false) is not { } first) return End(run, false, "Stopped: the screen could not be read.");
            var (view, foreground) = first;
            string head = "Begin.", last = "";

            while (true)
            {
                Guard(job);
                // Written as it goes: closing Swoop or a crash must not lose what was done.
                SaveReport(run, "Not finished: still running, or Swoop was closed before the run ended.", job.Actions);
                var used = Clock() - run.Started;
                var unproven = run.Claim is null ? "" : " Claude had said it was done, but that was not checked.";
                if (run.Steps >= maxSteps) return End(run, false, $"Reached the limit of {maxSteps} steps.{unproven}");
                if (used >= TimeSpan.FromMinutes(maxMinutes)) return End(run, false, $"Reached the time limit of {maxMinutes} minutes.{unproven}");
                if (await UsageStopAsync(job, run).ConfigureAwait(false) is { } over) return End(run, false, over);
                AutonomyChanged?.Invoke(new(run.Steps + 1, maxSteps, used));

                // A new instruction withdraws an earlier "done", and what looked like going in circles may not be now.
                if (run.Take() is { Length: > 0 } fresh)
                {
                    (run.Claim, run.Reclaims, run.WarnedAt) = (null, 0, 0);
                    run.Seen.Clear();
                    foreach (var line in fresh) job.OwnerWords += "\n" + line;
                    EndBrief(job, "the owner added an instruction", finished: true);
                }

                if (!TeamOn) EndBrief(job, "the owner switched the helper off", finished: true);
                bool helping = job.Brief is not null, checking = !helping && job.Report is not null;
                _ui.Status(helping ? "Thinking (Haiku)" : checking ? "Thinking (Sonnet checks)" : "Thinking");
                var preferences = Preferences(run.Goal, view);
                var context = helping ? HelperContext(job, preferences) : preferences + run.Context(maxSteps, used, maxMinutes);
                if (last.Length > 0) run.Recent.Add(last);
                if (run.Recent.Count > 6) run.Recent.RemoveAt(0);
                // Never the one-step route, and the heavy model for failures in a row, not for any two in a long run.
                var model = helping ? ModelRouter.Haiku : checking && TeamOn ? job.Mentor
                    : ModelRouter.Pick(_settings.Model, run.Goal, Math.Max(3, run.Steps + 1), run.FailedInARow);
                bool offer = !helping && CanHandOff(job, model, run.Steps, maxSteps);
                var rest = head + (checking ? "\n" + job.Report : "") + (offer ? Offer : "") + "\n\n" + Messages.Screen(view);
                ModelPicked?.Invoke(model);

                var batch = job.Batch = job.Recorded = new Batch(view, foreground) { CanHandOff = offer };
                var reply = await ExchangeAsync(job, new UserTurn(context + "\n" + rest, view.Shot?.Jpeg, model), batch).ConfigureAwait(false);
                run.Steps++;
                job.Turns++;
                if (reply.Model is { } real && !real.StartsWith(model, StringComparison.Ordinal)) ModelPicked?.Invoke(real);
                if (Meter?.Add(reply.Stats, context.Length, rest.Length, view.Shot?.ImageSize, Clock()) is { } saved) SavingsChanged?.Invoke(saved);
                var s = reply.Stats;
                _ui.Log($"step {run.Steps}: {model}, total {s.Total.TotalMilliseconds:0} ms, tokens in {s.InputTokens} " +
                    $"cache read {s.CacheReadTokens} write {s.CacheWriteTokens} out {s.OutputTokens}");
                run.FailedInARow = batch.Failed is null ? 0 : run.FailedInARow + 1;
                if (batch.Failed is not null) job.Failures++;
                if (helping) AfterHelper(job, batch, reply, run.Steps, maxSteps);
                else
                {
                    job.Report = null;
                    // More work to do, so an earlier "done" no longer stands.
                    if (StartBrief(job, batch, reply, model)) run.Claim = null;
                }
                last = string.Join("; ", new[] { batch.Ran.Count > 0 ? "did: " + string.Join("; ", batch.Ran) : "",
                    batch.Failed is null ? "" : "failed: " + batch.Failed }.Where(p => p.Length > 0));
                if (last.Length > 300) last = last[..300] + "…";

                var error = reply.Error ?? (reply.Cancelled ? "the reply was cancelled" : null);
                if (batch.Answer is null && error is not null)
                {
                    if (error.Contains("usage limit", StringComparison.OrdinalIgnoreCase) || error.Contains("not logged in", StringComparison.OrdinalIgnoreCase))
                        return End(run, false, "Stopped: " + error);
                    if (!await RetryAsync(job, run, error).ConfigureAwait(false))
                        return End(run, false, $"Stopped after {run.Errors} errors in a row: {error}");
                }
                else run.Errors = 0;

                // Neither "done" nor "cannot" counts from a turn that had not heard the newest instruction.
                if (batch.Answer is { } answer && !run.Unseen)
                {
                    if (Cannot().Match(answer) is { Success: true } no && run.TryClose())
                        return End(run, false, "Claude says it cannot be done: " + answer[no.Length..]);
                    // Accepted only from a turn that was shown the claim and changed nothing.
                    if (run.Claim is not null && batch.Actions == 0 && batch.Failed is null && run.TryClose())
                        return End(run, true, "Goal complete, checked on screen. " + (answer.Length > 0 ? answer : run.Claim));
                    // Each check costs a turn, so "done" together with changes cannot go on for ever.
                    if (run.Claim is not null && ++run.Reclaims >= 5)
                        return End(run, false, "Stopped: Claude kept saying it was done while still changing things, so it was never checked. " + answer);
                    run.Claim = answer.Length > 0 ? answer : "the goal is met";
                }
                // Scrolling or hovering to check a claim does not withdraw it.
                else if (batch.Failed is not null || batch.Actions > 0 && !batch.Ran.All(OnlyChecks))
                    (run.Claim, run.Reclaims) = (null, 0);

                bool settled = false;
                head = Messages.Results(batch, _settings.DryRun);
                if (batch.Question is { } question) head += await AskUnattendedAsync(job, run, question).ConfigureAwait(false);
                else if (error is not null && batch.Answer is null) head += "\nThe last reply failed part way; carry on.";
                else if (!helping && batch.Answer is null && !HasActionLine(reply.Text)) head += "\nReply with action lines only.";
                try
                {
                    if (batch.PendingApp is { } app)
                    {
                        settled = await AwaitAppAsync(job, app).ConfigureAwait(false);
                        batch.Mark = null;
                        if (!settled) head += $"\n(\"{app.Name}\" has not come to the front yet)";
                    }
                    if (batch.SettleMax > 0 && !settled)
                        await SettleAsync(job, batch, batch.SettleMin, batch.SettleMax, batch.ExpectChange).ConfigureAwait(false);
                }
                catch (Exception e) when (!job.Ct.IsCancellationRequested) { _ui.Log("settle: " + e.Message); }
                Guard(job);

                var previous = view;
                if (await LookAgainAsync(job, run).ConfigureAwait(false) is not { } next) return End(run, false, "Stopped: the screen could not be read.");
                (view, foreground) = next;
                var same = batch.SettleMax > 0 ? Messages.Unchanged(previous, view) : null;
                if (same is not null) head += "\n" + same;
                if (helping) Stall(job, batch, same is not null);

                // A bare "done" is being checked, and a failed reply is retried; neither is going round in circles.
                if (error is not null || batch.Answer is not null && batch.Actions == 0 && batch.Failed is null) continue;
                // The same actions leading to the same screen, again and again. Waiting gets more patience.
                var seen = string.Join(';', batch.Ran) + "|" + batch.Failed + "|" + Look(view);
                run.Seen.Add(seen);
                if (run.Seen.Count > 30) run.Seen.RemoveAt(0);   // five times round a loop of six
                bool waiting = batch.Failed is null && batch.Ran.Count > 0 && batch.Ran.All(r => r == "look" || r.StartsWith("wait ", StringComparison.Ordinal));
                int times = run.Seen.Count(x => x == seen), warn = waiting ? 8 : 3, stop = waiting ? 16 : 5;
                if (times >= stop && run.WarnedAt > 0 && !run.Unseen)
                    return End(run, false, "No progress: the same actions kept repeating with nothing changing.");
                if (times >= warn && (run.WarnedAt == 0 || run.Steps - run.WarnedAt > 20))
                {
                    run.WarnedAt = run.Steps;
                    head += "\nWarning: you keep doing the same thing and nothing changes. Try a different way now, wait longer if something is still " +
                        "loading, or reply \"done cannot: why\". Repeating it will end the run.";
                }
            }
        }
        finally
        {
            _autonomy = null;
            run.Close();
            AutonomyChanged?.Invoke(null);
        }
    }

    static bool OnlyChecks(string ran) => ran == "look" || ran.StartsWith("wait ", StringComparison.Ordinal)
        || ran.StartsWith("scroll ", StringComparison.Ordinal) || ran.StartsWith("hover ", StringComparison.Ordinal);

    static (bool, string) End(AutoRun run, bool ok, string how)
    {
        run.Outcome = how.Trim();
        return (ok, run.Outcome);
    }

    /// <summary>What of a view counts as change. The picture only stands in when there are no elements.</summary>
    static string Look(Observation view) => view.WindowTitle + "|"
        + string.Join(',', view.Elements.Select(e => $"{e.Role}:{e.Name}={e.Value}{(e.Focused ? "*" : "")}"))
        + (view.Elements.Count == 0 && view.Shot is { } shot ? Convert.ToHexString(SHA256.HashData(shot.Jpeg)) : "");

    /// <summary>False once there have been too many errors in a row; otherwise waits before the next try.</summary>
    async Task<bool> RetryAsync(Job job, AutoRun run, string error)
    {
        _ui.Log("long task: " + error);
        if (++run.Errors >= ErrorsInARow) return false;
        _ui.Status("Waiting to try again");
        await Task.Delay(RetryDelay * (1 << 2 * (run.Errors - 1)), job.Ct).ConfigureAwait(false);
        return true;
    }

    async Task<(Observation, nint)?> LookAgainAsync(Job job, AutoRun run)
    {
        while (true)
        {
            Guard(job);
            try { return Look(job); }
            catch (Exception e) when (!job.Ct.IsCancellationRequested)
            {
                if (!await RetryAsync(job, run, "the screen could not be read: " + e.Message).ConfigureAwait(false)) return null;
            }
        }
    }

    /// <summary>Why to stop for the plan's limits, or null. A failed reading is not a reason.</summary>
    async Task<string?> UsageStopAsync(Job job, AutoRun run)
    {
        if (Usage is not { } read) return null;
        if (run.UsageAt != default && run.Steps - run.UsageStep < UsageEverySteps && Clock() - run.UsageAt < TimeSpan.FromMinutes(3)) return null;
        (run.UsageStep, run.UsageAt) = (run.Steps, Clock());
        try
        {
            var limit = _settings.AutonomyStopAtPercent;
            if ((await read(job.Ct).WaitAsync(job.Ct).ConfigureAwait(false))?.Tightest is { } w && w.Percent >= limit)
                return $"Stopped: the {w.Name} limit is {w.Percent:0}% used (long tasks stop at {limit}%)" +
                    (w.Resets is { } at ? $"; it resets {at.ToLocalTime():ddd HH:mm}." : ".");
        }
        catch (Exception e) when (!job.Ct.IsCancellationRequested) { _ui.Log("usage: " + e.Message); }
        return null;
    }

    async Task<string> AskUnattendedAsync(Job job, AutoRun run, string question)
    {
        var key = Letters(question);
        string? said = null;
        if (!run.Unanswered.Contains(key))
        {
            _ui.Status("Waiting for you");
            var before = _apps.ForegroundWindow;
            ReadOut(job, question);
            try { said = await _ui.AskAsync(question, job.Ct).WaitAsync(job.Ct).ConfigureAwait(false); }
            finally { Hush?.Invoke(); }
            Guard(job);
            if (said is not null && !_settings.DryRun) await RestoreAsync(job, before).ConfigureAwait(false);
        }
        if (said is null)
        {
            if (run.Unanswered.Add(key)) run.Skipped.Add("question nobody answered: " + Messages.Clean(question, 200));
            return "\nNobody answered. Do not ask this again; leave out the step that needed it and carry on with what you can.";
        }
        if (Agent.Memory.IsSecret(question)) run.Secret(said);
        job.OwnerWords += "\n" + said;
        run.Note($"owner answered \"{Messages.Clean(question, 120)}\": {said}");
        return "\nOwner answers: " + said;
    }

    /// <summary>What makes two actions "the same one" after the owner did not say yes: what, on what, in which app.</summary>
    static string Sameness(AgentAction action, UiElement? element, Observation view)
    {
        // Enter or Space on a button is the same as clicking it.
        bool presses = action is ClickAction or DragAction
            || action is KeyAction { Combo: "enter" or "space" } && element?.Role is "button" or "splitbutton" or "menuitem" or "link";
        var what = presses ? "click" : Messages.Describe(action, 200).ToLowerInvariant();
        Point? spot = action switch { ClickAction c => c.Target.ImagePoint, DragAction d => d.From.ImagePoint, _ => null };
        var on = element is { Name.Length: > 0 } ? element.Role + " " + element.Name
            : spot is { } p ? $"@{p.X / 24},{p.Y / 24}" : element?.Role ?? "";
        return $"{view.ProcessName}|{what}|{on}";
    }

    /// <summary>Remembers that this was not approved, so it is neither tried nor asked about again in this run.</summary>
    static void NotApproved(AutoRun run, AgentAction action, UiElement? element, Observation view, string? reason)
    {
        run.Refused.Add(Sameness(action, element, view));
        // Never the text of something typed.
        var what = action is TypeAction ? "typing" + (element is null ? "" : " into" + Named(element)) : Messages.Describe(action, 80) + Named(element);
        var why = reason?.Split('\n')[0];
        run.Skipped.Add("not approved: " + what + (string.IsNullOrEmpty(why) ? "" : " - " + Messages.Clean(why, 120)));
    }

    /// <summary>Whether this, or what a screenshot point lands on, was not approved earlier in the run.</summary>
    static bool WasRefused(AutoRun run, AgentAction action, UiElement? element, Observation view, Point? at)
    {
        if (run.Refused.Contains(Sameness(action, element, view))) return true;
        if (at is not { } p || element is { Name.Length: > 0 }) return false;
        var under = view.Elements.Where(e => e.Name.Length > 0 && e.Bounds.Contains(p))
            .MinBy(e => (long)e.Bounds.Width * e.Bounds.Height);
        return under is not null && run.Refused.Contains(Sameness(action, under, view));
    }

    /// <summary>Writes, or writes over, this run's report. The line to show about it, or "".</summary>
    string SaveReport(AutoRun run, string how, int actions)
    {
        var took = Clock() - run.Started;
        var time = $"{(int)took.TotalMinutes} min {took.Seconds} s";
        how = run.Scrub(how);
        var b = new StringBuilder("# Task report\n\n");
        b.Append($"- Goal: {run.Scrub(run.Goal)}\n- Outcome: {how}\n- Started: {run.Started.ToLocalTime():yyyy-MM-dd HH:mm}\n");
        b.Append($"- Steps: {run.Steps}, actions: {actions}\n- Time: {time}\n");
        var added = run.AllAdded;
        foreach (var (title, lines) in new[] { ("Further instructions", added.ToList()), ("Progress notes", run.AllNotes), ("Skipped", run.Skipped) })
        {
            if (lines.Count == 0 && title == "Further instructions") continue;
            b.Append($"\n## {title}\n\n");
            if (lines.Count == 0) b.Append("None.\n");
            foreach (var line in lines) b.Append("- ").Append(run.Scrub(line)).Append('\n');
        }

        var where = "";
        if (ReportFolder is { } folder)
            try
            {
                Directory.CreateDirectory(folder);
                var name = $"task-{run.Started.ToLocalTime():yyyyMMdd-HHmmss}.md";
                File.WriteAllText(Path.Combine(folder, name), b.ToString());
                where = $"\nReport: logs\\{name}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ui.Log("report: " + e.Message); }

        return where;
    }

    /// <summary>Writes the report and returns the short one for the bar.</summary>
    string Report(AutoRun run, string how, int actions)
    {
        var where = SaveReport(run, how, actions);
        var took = Clock() - run.Started;
        var time = $"{(int)took.TotalMinutes} min {took.Seconds} s";
        how = run.Scrub(how);
        _history.Aside(Clock(), Agent.Memory.IsSecret(run.Goal) ? null : run.Goal, "Long task ended: " + how);
        var skipped = run.Skipped.Count == 0 ? "" : $"\nSkipped {run.Skipped.Count}: " + string.Join("; ", run.Skipped.Take(3).Select(run.Scrub));
        return $"Ended: {how}\n{run.Steps} steps, {time}.{skipped}{where}";
    }
}
