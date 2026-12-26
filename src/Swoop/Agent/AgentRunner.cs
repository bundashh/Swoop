using System.Diagnostics;
using System.Drawing;
using System.Threading.Channels;

namespace Swoop.Agent;

/// <summary>
/// The observe / ask Claude / act loop. Each action line runs while the reply is still streaming.
/// Every turn is a fresh Claude session: it gets the current view and Swoop's own short record, never old screens.
/// Runs on thread-pool threads, so IAgentUi implementations must marshal to their own thread.
/// Every answer and failure is passed to IAgentUi.Say; callers need not repeat TaskOutcome.Answer.
/// </summary>
public sealed partial class AgentRunner
{
    const int CornerSize = 4;
    const int ChangeStartMs = 700, QuietStartMs = 450, FocusMoveMs = 30, EnterBreathMs = 15, TypeChunk = 40;

    readonly IModel _model;
    readonly IObserver _observer;
    readonly IScreen _screen;
    readonly IInput _input;
    readonly IApps _apps;
    readonly IAgentUi _ui;
    readonly Settings _settings;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly History _history = new();

    public AgentRunner(IModel model, IObserver observer, IScreen screen, IInput input, IApps apps, IAgentUi ui, Settings settings)
    {
        (_model, _observer, _screen, _input, _apps, _ui, _settings) = (model, observer, screen, input, apps, ui, settings);
    }

    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    /// <summary>Swoop's pointer and drawings on the screen; without one nothing is shown and "draw" fails.</summary>
    public IPainter? Painter { get; set; }
    /// <summary>The owner's lasting preferences; null turns memory off.</summary>
    public Memory? Memory { get; set; } = new(Agent.Memory.DefaultPath);
    /// <summary>Counts what light context saves; null turns the counting off.</summary>
    public SavingsMeter? Meter { get; set; } = new(SavingsMeter.DefaultPath);
    /// <summary>Raised after each turn that reports usage, with the running totals. On a thread-pool thread.</summary>
    public event Action<SavingsReport>? SavingsChanged;
    /// <summary>Swoop's own token use; null turns the counting off.</summary>
    public TokenMeter? Tokens { get; set; } = new(TokenMeter.DefaultPath);
    public event Action? TokensChanged;
    /// <summary>The model id about to be used, raised before every turn. On a thread-pool thread.</summary>
    public event Action<string>? ModelPicked;
    /// <summary>How long an opened app may take to come to the front before typing into it is given up.</summary>
    public TimeSpan AppTimeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>How long to keep looking for a window that matches the app's name before accepting any new one.</summary>
    public TimeSpan AppMatchGrace { get; set; } = TimeSpan.FromMilliseconds(700);

    // Offered by the real implementations; without them the checks below fall back to the observation.
    IUiProbe? Probe => _observer as IUiProbe;
    IWindowProbe? WindowProbe => _apps as IWindowProbe;
    ISettle? Settle => _screen as ISettle;

    /// <summary>How keyboard focus may have left the control the last view showed it on.</summary>
    enum FocusMove { None, Click, Traversal, Submit, Other }

    sealed partial class Job(CancellationTokenSource cts)
    {
        public readonly CancellationTokenSource Cts = cts;
        public readonly CancellationToken Ct = cts.Token;
        public readonly Stopwatch Watch = Stopwatch.StartNew();
        public TimeSpan? FirstAction;
        public int Turns, Actions;
        public volatile bool Corner;
        public bool CornerArmed;
        /// <summary>Where we have the owner's cursor, so our own clicks near the corner do not stop us.</summary>
        public Point? Pointer;
        /// <summary>Best guess at what has keyboard focus.</summary>
        public UiElement? Focus;
        public FocusMove Moved;
        /// <summary>What has been typed where the focus is.</summary>
        public string Typed = "";
        /// <summary>The request given to Claude, once it is; the owner's words so far; and how the task ended if badly.</summary>
        public string? Request, Ending;
        public string OwnerWords = "", Preface = "";
        public int Failures;
        /// <summary>The last batch already written into the record.</summary>
        public Batch? Recorded;
        /// <summary>Set by a "confirm" line until an action that could commit something uses it.</summary>
        public string? ConfirmReason;
        public Batch? Batch;
        /// <summary>Set for a long unattended run.</summary>
        public AutoRun? Auto;
    }

    public Task<TaskOutcome> RunAsync(string request, CancellationToken ct) => Guarded(j => RequestAsync(j, request), ct);

    /// <summary>Forgets the record of this conversation. Memory is kept.</summary>
    public void NewConversation()
    {
        _history.Clear();
        Meter?.NewConversation();
        _model.Reset();
        Tokens?.ResetSession();
        TokensChanged?.Invoke();
    }

    /// <summary>"remember ..." and "forget ..." need no model; everything else does.</summary>
    Task<(bool, string)> RequestAsync(Job job, string request)
    {
        if (Memory?.Command(request) is not { } told) return LoopAsync(job, request);
        _ui.Say(told);
        var secret = Agent.Memory.IsSecret(request);
        _history.Aside(Clock(), secret ? null : request, secret ? "The owner gave you a secret to remember; it was not kept." : "Swoop: " + told);
        return Task.FromResult((true, told));
    }

    /// <param name="request">The owner's words. If an app or window cannot be opened locally, the model gets them.</param>
    public Task<TaskOutcome> RunDirectAsync(IReadOnlyList<AgentAction> actions, CancellationToken ct, string? request = null) =>
        Guarded(j => DirectAsync(j, actions, request), ct);

    Task<TaskOutcome> Guarded(Func<Job, Task<(bool, string)>> body, CancellationToken ct) => Task.Run(async () =>
    {
        try { await _gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new TaskOutcome(false, "Stopped.", 0, 0, TimeSpan.Zero, null); }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watchStop = new CancellationTokenSource();
        var job = _job = new Job(cts);
        var watcher = Task.CompletedTask;
        bool ok = false;
        string answer;
        try
        {
            job.CornerArmed = !AtCorner(_input.CursorPosition);
            watcher = WatchCornerAsync(job, watchStop.Token);
            Guard(job);
            (ok, answer) = await body(job).ConfigureAwait(false);
            if (ok && job.Auto is null) ReadOut(job, answer);
        }
        catch (OperationCanceledException) when (job.Ct.IsCancellationRequested)
        {
            answer = job.Corner ? "Stopped: the mouse went to the top-left corner." : "Stopped.";
            if (job.Corner) _ui.Say(answer);
            Painter?.HidePointer();
            Painter?.Erase();
            job.Ending = "the owner stopped that task";
        }
        catch (Exception e)
        {
            answer = "Error: " + e.Message;
            _ui.Log(e.ToString());
            _ui.Say(answer);
            job.Ending = "that task failed: " + e.Message;
        }
        finally
        {
            watchStop.Cancel();
            try { await watcher.ConfigureAwait(false); } catch (Exception e) { _ui.Log("corner watch: " + e.Message); }
            try { Close(job); }
            catch (Exception e) { _ui.Log("record: " + e.Message); }
            _job = null;
            if (job.Brief is not null) ModelPicked?.Invoke(job.Mentor);   // the helper has stopped
            foreach (var line in job.Close(ct.IsCancellationRequested || job.Corner)) Unheard?.Invoke(line);
            _gate.Release();
        }
        _ui.Status(ok ? "Done" : "Stopped");
        return new TaskOutcome(ok, answer, job.Turns, job.Actions, job.Watch.Elapsed, job.FirstAction);
    });

    // ---- The model loop ----

    async Task<(bool, string)> LoopAsync(Job job, string request)
    {
        _ui.Status("Looking");
        // A cold model starts while the screen is being read.
        _ = _model.WarmAsync(job.Ct).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        var (view, foreground) = Look(job);
        _history.Begin(request, view.ProcessName, Clock(), Painter?.HasDrawings == true);
        (job.Request, job.OwnerWords) = (request, request);
        var head = job.Preface + "Owner: " + request;
        bool nudged = false;

        while (true)
        {
            Guard(job);
            if (job.Take() is { Length: > 0 } added)
            {
                var more = string.Join(' ', added);
                job.OwnerWords += "\n" + more;
                if (!job.Committed)
                {
                    // Nothing has been done yet, so it is all one instruction.
                    job.Request = request = request + " " + more;
                    head = job.Preface + "Owner: " + request;
                    _history.Begin(request, view.ProcessName, Clock(), Painter?.HasDrawings == true);
                    nudged = false;
                }
                else
                {
                    _history.Step("the owner added: " + more);
                    head += "\nThe owner added, while you were working (part of the request; where it differs, this wins): " + more;
                }
                EndBrief(job, "the owner added to the request", finished: true);
            }
            if (!TeamOn) EndBrief(job, "the owner switched the helper off", finished: true);
            bool helping = job.Brief is not null, checking = !helping && job.Report is not null;
            _ui.Status(helping ? "Thinking (Haiku)" : checking ? "Thinking (Sonnet checks)" : "Thinking");
            var preferences = Preferences(request, view);
            var context = helping ? HelperContext(job, preferences) : preferences + _history.Context(job.Turns > 0);
            Record(job);   // after Context: the last step is in the head, in full
            var rest = head;
            if (_settings.Permission == PermissionLevel.ClaudeDecides)
                rest = "(The owner leaves it to you when to ask first. Put confirm only before what they would want to check: " +
                    "losing something, money, sending to others, anything they did not plainly ask for.)\n" + rest;
            var model = helping ? ModelRouter.Haiku : checking && TeamOn ? job.Mentor
                : ModelRouter.Pick(_settings.Model, request, job.Turns + 1, job.Failures);
            bool offer = !helping && CanHandOff(job, model, job.Turns, _settings.MaxSteps);
            if (checking) rest += "\n" + job.Report;
            if (offer) rest += Offer;
            rest += "\n\n" + Messages.Screen(view);
            ModelPicked?.Invoke(model);

            var batch = job.Batch = new Batch(view, foreground) { CanHandOff = offer };
            var reply = await ExchangeAsync(job, new UserTurn(context + rest, view.Shot?.Jpeg, model), batch).ConfigureAwait(false);
            // Overtaken by more words before anything was done: plan again with all of it, on a fresh look.
            if (!job.Committed && job.Unheard)
            {
                await HoldAsync(job.Ct).ConfigureAwait(false);
                (view, foreground) = Look(job);
                continue;
            }
            job.Turns++;
            if (batch.Failed is not null) job.Failures++;
            if (helping) AfterHelper(job, batch, reply, job.Turns, _settings.MaxSteps);
            else
            {
                job.Report = null;
                StartBrief(job, batch, reply, model);
            }
            // The indicator must not claim a model that did not answer.
            if (reply.Model is { } used && !used.StartsWith(model, StringComparison.Ordinal)) ModelPicked?.Invoke(used);
            if (Meter?.Add(reply.Stats, context.Length, rest.Length, view.Shot?.ImageSize, Clock()) is { } saved) SavingsChanged?.Invoke(saved);
            var s = reply.Stats;
            _ui.Log($"turn {job.Turns}: {model}, first token {s.FirstToken.TotalMilliseconds:0} ms, total {s.Total.TotalMilliseconds:0} ms, " +
                $"tokens in {s.InputTokens} cache read {s.CacheReadTokens} write {s.CacheWriteTokens} out {s.OutputTokens}");

            // An answer given without having heard the latest words does not end the task.
            if (batch.Answer is not null && job.TryClose()) return (true, batch.Answer);
            // A helper's failed turn goes back to the planner; only the planner's ends the task.
            if (!helping && reply.Error is not null) return GiveUp(job, "Claude error: " + reply.Error);
            if (reply.Cancelled) { job.Ending = "the reply was cancelled"; return (false, "Stopped."); }

            bool acted = batch.Actions > 0 || batch.Ran.Count > 0 || batch.Failed is not null || batch.NotRun.Count > 0;
            if (!helping && !acted && batch.Question is null && !HasActionLine(reply.Text))
            {
                // Prose instead of actions: remind it once, then take the prose as the answer.
                if (nudged)
                {
                    var text = reply.Text.Trim();
                    if (text.Length == 0) return GiveUp(job, "Claude returned nothing.");
                    _ui.Say(text);
                    batch.Answer = text;
                    return (true, text);
                }
                nudged = true;
            }
            if (job.Turns >= _settings.MaxSteps) return GiveUp(job, $"Stopped after {job.Turns} steps without finishing.");

            bool settled = false;
            if (batch.Question is { } question)
            {
                _ui.Status("Waiting for you");
                var before = _apps.ForegroundWindow;
                ReadOut(job, question);
                string? said;
                try { said = await _ui.AskAsync(question, job.Ct).WaitAsync(job.Ct).ConfigureAwait(false); }
                finally { Hush?.Invoke(); }
                Guard(job);
                if (said is null)
                {
                    job.Ending = "the owner dismissed your question";
                    return (false, "Question dismissed.");
                }
                if (!_settings.DryRun) await RestoreAsync(job, before).ConfigureAwait(false);
                head = Messages.Results(batch, _settings.DryRun) + "\nOwner answers: " + said;
                batch.Reply = said;
                job.OwnerWords += "\n" + said;
            }
            else
            {
                if (batch.PendingApp is { } app)
                {
                    settled = await AwaitAppAsync(job, app).ConfigureAwait(false);
                    batch.Mark = null;
                    if (!settled) batch.Ran.Add($"(\"{app.Name}\" has not come to the front yet)");
                }
                head = Messages.Results(batch, _settings.DryRun);
                if (!helping && !acted && nudged) head += "\nReply with action lines only; answer with \"done ...\".";
            }

            // Waiting for an opened app already ended with the screen standing still.
            if (batch.SettleMax > 0 && !settled)
                await SettleAsync(job, batch, batch.SettleMin, batch.SettleMax, batch.ExpectChange).ConfigureAwait(false);
            Guard(job);
            var previous = view;
            (view, foreground) = Look(job);
            var same = batch.SettleMax > 0 ? Messages.Unchanged(previous, view) : null;
            if (same is not null) head += "\n" + same;
            if (helping) Stall(job, batch, same is not null);
        }
    }

    static bool HasActionLine(string reply) => reply.Split('\n').Any(l => ActionParser.Parse(l) is not null);

    async Task<TurnResult> ExchangeAsync(Job job, UserTurn turn, Batch batch)
    {
        var lines = Channel.CreateUnbounded<string>();
        var current = job.BeginTurn();
        var send = Task.Run(async () =>
        {
            try
            {
                var result = await _model.SendAsync(turn, line => lines.Writer.TryWrite(line), current).ConfigureAwait(false);
                // Counted here so that a stopped or replaced turn is counted too.
                Tokens?.Add(result.Stats, Clock().ToLocalTime());
                TokensChanged?.Invoke();
                return result;
            }
            // An unattended run retries; it must not count as the owner stopping it.
            catch (Exception e) when (job.Auto is not null && !job.Ct.IsCancellationRequested)
            {
                return new TurnResult("", new TurnStats(default, default, 0, 0, 0, 0), Error: e.Message);
            }
            finally { lines.Writer.TryComplete(); }
        });
        try
        {
            await foreach (var line in lines.Reader.ReadAllAsync(current).ConfigureAwait(false))
                await LineAsync(job, batch, line, current).ConfigureAwait(false);
            return await send.WaitAsync(current).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested && !job.Ct.IsCancellationRequested)
        {
            // The owner said more before anything was done: this plan is dropped, not the task.
            await Task.WhenAny(send, Task.Delay(1500)).ConfigureAwait(false);
            _ = send.Exception;
            return new TurnResult("", new TurnStats(default, default, 0, 0, 0, 0), Cancelled: true);
        }
        catch (Exception e)
        {
            bool stopped = job.Ct.IsCancellationRequested;
            // Let the model finish winding down so the next request does not overlap this one.
            job.Cts.Cancel();
            await Task.WhenAny(send, Task.Delay(1500)).ConfigureAwait(false);
            _ = send.Exception;
            // A cancellation we did not ask for is a failure, not the owner stopping us.
            if (e is OperationCanceledException && !stopped) throw new TimeoutException("the request to Claude was cancelled or timed out", e);
            throw;
        }
        // The next turn gets a fresh session; starting it now gives its spare the longest head start.
        finally
        {
            job.EndTurn();
            _model.Reset();
        }
    }

    async Task LineAsync(Job job, Batch batch, string line, CancellationToken current)
    {
        // Lines already queued must not run after a stop.
        Guard(job);
        if (string.IsNullOrWhiteSpace(line)) return;
        _ui.Log("> " + line);
        if (batch.Answer is not null) return;
        if (batch.Brief is not null) { batch.Brief = Longer(batch.Brief, line); return; }
        if (ActionParser.Parse(line) is { } action)
        {
            // Nothing is done while the owner is mid-sentence, and once they have added something the rest of this
            // plan waits for the model to hear it.
            if (action is not (SayAction or NoteAction or LookAction or WaitAction or ConfirmAction or HandoffAction or HandBackAction)
                && !batch.Stopped
                && !await ClearToActAsync(job, current).ConfigureAwait(false)) batch.Stopped = true;
            await PerformAsync(job, batch, action).ConfigureAwait(false);
        }
        // A garbled action must stop the batch: later lines may depend on it.
        else if (ActionParser.StartsWithVerb(line)) batch.Fail(Messages.Clean(line.Trim(), 80), "not understood");
    }

    // ---- Local fast path ----

    async Task<(bool, string)> DirectAsync(Job job, IReadOnlyList<AgentAction> actions, string? request)
    {
        bool points = actions.Any(a => a is ClickAction { Target.ImagePoint: not null } or HoverAction { Target.ImagePoint: not null }
            or DragAction { From.ImagePoint: not null } or DragAction { To.ImagePoint: not null } or ScrollAction { At.ImagePoint: not null });
        // Elements cost time, so they are read only when an action or the risk check can use them.
        bool elements = actions.Any(a => a is ClickAction or HoverAction or DragAction or ScrollAction { At: not null } or TypeAction
            or KeyAction { Combo: "enter" or "space" });
        var (view, foreground) = Look(job, new ObserveOptions(points, elements));
        var batch = job.Batch = new Batch(view, foreground);
        foreach (var action in actions)
        {
            Guard(job);
            // More was said before this was done: the model gets all of it.
            if (action is not DoneAction && !await ClearToActAsync(job, job.Ct).ConfigureAwait(false) && !job.Committed && request is not null)
                return await LoopAsync(job, request).ConfigureAwait(false);
            await PerformAsync(job, batch, action).ConfigureAwait(false);
        }

        if (batch.Failed is not null)
        {
            // The local parser cannot know what exists on this PC; the model can look.
            if (request is null || batch.Actions > 0 || !actions.Any(a => a is OpenAction or FocusAction)) return GiveUp(job, "Failed: " + batch.Failed);
            job.Preface = "Swoop could not do this by itself.\n" + Messages.Results(batch, _settings.DryRun) + "\n";
            job.Recorded = batch;
            return await LoopAsync(job, request).ConfigureAwait(false);
        }
        if (batch.Question is { } question) { _ui.Say(question); return (false, question); }
        if (request is not null && !job.TryClose())
        {
            job.Preface = "Swoop did the first part itself.\n" + Messages.Results(batch, _settings.DryRun) + "\n";
            job.Recorded = batch;
            return await LoopAsync(job, request).ConfigureAwait(false);
        }
        job.OwnerWords = request ?? "";
        return (true, batch.Answer ?? "");
    }

    // ---- Actions ----

    async Task PerformAsync(Job job, Batch batch, AgentAction action)
    {
        if (batch.Stopped) { batch.NotRun.Add(Messages.Describe(action)); return; }
        if (job.Brief is not null && KeptFromHelper(batch, action)) return;
        if (action is TypeAction typing) KeepTyped(typing.Text);
        switch (action)
        {
            case HandoffAction handoff:
                batch.Stopped = true;
                if (batch.CanHandOff) batch.Brief = Longer("", handoff.Brief);
                else batch.Ran.Add("handoff: no helper now, do it yourself");
                break;
            case HandBackAction:   // only the helper's, and dealt with above
                break;
            case SayAction say:
                _ui.Say(say.Text);
                batch.Said = say.Text;
                break;
            case NoteAction note:
                if (job.Auto is { } run) run.Note(note.Text);
                else _history.Note(note.Text);
                break;
            case RememberAction remember:
                if (Memory is not { } memory) { batch.Ran.Add("remember: memory is off"); break; }
                if (!Agent.Memory.OwnerAllows(job.OwnerWords, remember.Fact)) { batch.Ran.Add("remember: not saved, the owner did not ask"); break; }
                var kept = memory.Add(remember.Fact);
                _ui.Say(kept);
                batch.Ran.Add($"remember ({Messages.Clean(kept, 100)})");
                break;
            case ConfirmAction confirm:
                job.ConfirmReason = confirm.Reason.Length > 0 ? confirm.Reason : "Claude asked for your approval.";
                break;
            case AskAction ask:
                batch.Question = ask.Question;
                batch.Stopped = true;
                break;
            case DoneAction done:
                batch.Answer = done.Answer;
                batch.Stopped = true;
                // Unattended, it is only a claim until checked; the report says how it ended.
                if (done.Answer.Length > 0 && job.Auto is null) _ui.Say(done.Answer);
                break;
            case LookAction:
                batch.Stopped = true;
                batch.Ran.Add("look");
                batch.Settle(100, 1000);
                break;
            case DrawAction draw:
                if (Painter is not { } canvas) { batch.Fail(Messages.Describe(draw), "drawing is not available"); break; }
                if (Drawing.ToShape(draw, batch.View, out var cannot) is not { } shape) { batch.Fail(Messages.Describe(draw), cannot); break; }
                Guard(job);
                job.FirstAction ??= job.Watch.Elapsed;
                canvas.Draw(shape);
                Count(job, batch, Messages.Describe(draw) + string.Concat(draw.Points.Select(t => t.ElementId is int id ? Named(batch.View.Element(id)) : "")));
                break;
            case EraseAction:
                job.FirstAction ??= job.Watch.Elapsed;
                Painter?.Erase();
                Count(job, batch, "erase");
                break;
            case WaitAction wait:
                await Task.Delay(wait.Milliseconds, job.Ct).ConfigureAwait(false);
                batch.Ran.Add(Messages.Describe(wait));
                batch.Settle(0, 500);
                break;
            default:
                await ActAsync(job, batch, action).ConfigureAwait(false);
                break;
        }
    }

    static void Count(Job job, Batch batch, string what)
    {
        job.Actions++;
        batch.Actions++;
        batch.Ran.Add(what);
    }

    /// <summary>An action that touches the PC: wait for the previous one, locate, clear with the owner, then send.</summary>
    async Task ActAsync(Job job, Batch batch, AgentAction action)
    {
        var what = Messages.Describe(action);
        // Pressing these would make Swoop listen, which is for the owner only.
        if (action is KeyAction own && IsSwoopShortcut(own.Combo)) { batch.Fail(what, "that is Swoop's own shortcut"); return; }
        try
        {
            if (batch.PendingApp is { } app)
            {
                (batch.PendingApp, batch.Gap, batch.Mark) = (null, null, null);
                if (!await AwaitAppAsync(job, app).ConfigureAwait(false)) { batch.Fail(what, $"\"{app.Name}\" did not come to the front"); return; }
                (batch.Expected, batch.Adopted, batch.MayChange) = (_apps.ForegroundWindow, true, WindowChange.SameApp);
            }
            else if (batch.Gap is { } gap)
            {
                batch.Gap = null;
                await SettleAsync(job, batch, gap.Min, gap.Max, gap.ExpectChange).ConfigureAwait(false);
            }
            Guard(job);

            var view = batch.View;
            Point at = default, to = default;
            UiElement? element = null;
            Target? target = action switch
            {
                ClickAction c => c.Target,
                HoverAction h => h.Target,
                DragAction d => d.From,
                ScrollAction s => s.At,
                _ => null
            };
            if (target is { } first)
            {
                if (!Locate(view, first, out at, out element, out var why) ||
                    action is DragAction drag && !Locate(view, drag.To, out to, out _, out why))
                {
                    batch.Fail(what, why);
                    return;
                }
                var front = _apps.ForegroundWindow;
                if (view.Window != 0 && front != view.Window && front != batch.Foreground)
                {
                    batch.Fail(what, Intruder(front));
                    return;
                }
            }

            // Keys go to whatever is in front and to whatever has the focus there, so both are checked as they are now.
            bool keys = action is TypeAction || action is KeyAction pressed && !IsGlobalKey(pressed.Combo);
            var seen = view;
            if (keys)
            {
                if (!_settings.DryRun && !KeysStayPut(job, batch, out var front)) { batch.Fail(what, Intruder(front)); return; }
                element = Focused(job);
                if (element is null && job.Moved is FocusMove.Traversal or FocusMove.Submit && Activates(action))
                {
                    batch.Fail(what, "keyboard focus moved and cannot be read; look first");
                    return;
                }
                seen = WithFocus(InFront(batch), element);
            }

            // Text with Tab or Enter inside is judged one piece at a time, as the focus moves on.
            var judged = action is TypeAction whole && Probe is not null ? new TypeAction(Segments(whole.Text)[0]) : action;
            // For a point the gate does its own hit test: it also considers the button around what is under it.
            var risk = RiskGate.Reason(judged, target is { ImagePoint: not null } ? null : element, seen, job.Typed);
            if (risk is null && action is ClickAction { Button: MouseButton.Left, Target.ImagePoint: not null })
                risk = RiskGate.Unseen(at, view, Probe is { } probe ? probe.At : null);
            if (keys && element is null && job.Moved != FocusMove.None && Activates(action) && view.Elements.Any(e => e.IsPassword))
                risk ??= "Swoop cannot tell which field this goes into, and there is a password field on screen.";
            if (Probe is null && action is TypeAction tabbed && tabbed.Text.IndexOf('\t') is var tab and >= 0
                && (view.Elements.Any(e => e.IsPassword) || tabbed.Text.IndexOf('\n', tab) >= 0))
                risk ??= "Tab moves on to a field or button Swoop has not checked.";

            if (job.Auto is { } unattended)
            {
                if (action is TypeAction secret && (element?.IsPassword == true || risk?.Contains("password") == true)) unattended.Secret(secret.Text);
                if (WasRefused(unattended, action, element, view, target is { ImagePoint: not null } ? at : null))
                {
                    batch.Fail(what, "it was not approved before; do not retry it");
                    return;
                }
            }

            // A "confirm" line waits for something that can commit: not a scroll, a hover or an arrow key.
            var asked = Commits(action) ? job.ConfirmReason : null;
            if (asked is not null) job.ConfirmReason = null;
            if (Permissions.NeedsYes(_settings.Permission, risk, asked, out var reason)
                && !await ApproveAsync(job, batch, what + Named(element), action, element, reason).ConfigureAwait(false)) return;

            // The owner sees where Swoop is going. What is in front is looked at again, since this takes a moment.
            if (Painter is { } painter && PointerGoal(batch, action, at, element) is { } goal)
            {
                await painter.GlideAsync(goal, job.Ct).ConfigureAwait(false);
                Guard(job);
                if (!_settings.DryRun)
                {
                    var front = _apps.ForegroundWindow;
                    if (target is not null && view.Window != 0 && front != view.Window && front != batch.Foreground) { batch.Fail(what, Intruder(front)); return; }
                    if (keys && !KeysStayPut(job, batch, out front)) { batch.Fail(what, Intruder(front)); return; }
                }
            }
            // Old drawings would be stale once something changes.
            if (action is not HoverAction) Painter?.Erase();

            _ui.Status(job.Brief is null ? what : "Haiku: " + what);
            Guard(job);
            job.FirstAction ??= job.Watch.Elapsed;
            if (action is ClickAction || action is KeyAction opening && OpensUi(opening.Combo) && !IsNewLine(opening, element)) MarkScreen(batch);
            string? outcome = null;
            batch.Since = null;
            if (_settings.DryRun) _ui.Log("dry run: " + what);
            else try
            {
                switch (action)
                {
                    case ClickAction c:
                        job.Pointer = at;
                        _input.Click(at, c.Button, c.Count);
                        Painter?.Pulse(at);
                        break;
                    case HoverAction:
                        job.Pointer = at;
                        _input.Move(at);
                        break;
                    case DragAction:
                        job.Pointer = to;
                        _input.Drag(at, to);
                        break;
                    case ScrollAction s:
                        var where = s.At is null ? Middle(batch.Switched || batch.Adopted ? _apps.ForegroundWindow : view.Window) : at;
                        job.Pointer = where;
                        _input.Scroll(where, s.Direction, s.Notches);
                        break;
                    case TypeAction type:
                        if (!await TypeAsync(job, batch, what, type, element, risk).ConfigureAwait(false)) return;
                        break;
                    case KeyAction key:
                        _input.Key(key.Combo);
                        break;
                    case OpenAction or FocusAction:
                        var front = _apps.ForegroundWindow;
                        var name = action is OpenAction o ? o.App : ((FocusAction)action).Window;
                        string result;
                        bool done = action is not OpenAction ? _apps.Focus(name, out result)
                            : _apps is ICancellableApps cancellable ? cancellable.Open(name, job.Ct, out result) : _apps.Open(name, out result);
                        if (!done) { batch.Fail(what, result); return; }
                        batch.PendingApp = (front, name, result);
                        batch.Switched = true;
                        outcome = result;
                        break;
                }
            }
            finally
            {
                // Most clicks leave the cursor, or put it back: then the corner is the owner's again.
                if (job.Pointer is { } mine && _input.CursorPosition is var left
                    && (Math.Abs(mine.X - left.X) > CornerSize || Math.Abs(mine.Y - left.Y) > CornerSize)) job.Pointer = null;
            }
            if (!_settings.DryRun) Probe?.Changed();
            // A tooltip or a new app takes its own time from here, so their pauses are not shortened.
            if (action is not (HoverAction or OpenAction or FocusAction)) batch.Since = Stopwatch.StartNew();
            // Recorded before the stop check: it did happen.
            job.Actions++;
            batch.Actions++;
            // Named, because a later turn does not have the view that the numbers refer to.
            var ran = Messages.Describe(action, 100) + (action is KeyAction or OpenAction or FocusAction ? "" : Named(element));
            batch.Ran.Add(string.IsNullOrEmpty(outcome) ? ran : $"{ran} ({Messages.Clean(outcome, 80)})");
            job.Ct.ThrowIfCancellationRequested();
            After(job, batch, action, element);
        }
        catch (Exception e) when (!job.Ct.IsCancellationRequested)
        {
            _ui.Log($"{what}: {e.Message}");
            batch.Fail(what, e.Message);
        }
    }

    static string Named(UiElement? e) => e is { Name.Length: > 0 } ? $" ({e.Role} \"{Messages.Clean(e.Name, 40)}\")" : "";

    /// <summary>Where on screen an action happens, for those that happen somewhere.</summary>
    Point? PointerGoal(Batch batch, AgentAction action, Point at, UiElement? element) => action switch
    {
        ClickAction or HoverAction or DragAction => at,
        ScrollAction s => s.At is null ? Middle(batch.Switched || batch.Adopted ? _apps.ForegroundWindow : batch.View.Window) : at,
        TypeAction when element is { Bounds.Width: > 0 } => element.Center,
        _ => null,
    };

    /// <summary>The owner's yes, then back to the window the prompt may have taken focus from.</summary>
    async Task<bool> ApproveAsync(Job job, Batch batch, string what, AgentAction action, UiElement? element, string? reason)
    {
        var before = _apps.ForegroundWindow;
        _ui.Status("Waiting for your approval");
        bool approved = await _ui.ConfirmAsync(Messages.Confirmation(action, element, reason), job.Ct).WaitAsync(job.Ct).ConfigureAwait(false);
        Guard(job);
        if (!approved)
        {
            if (job.Auto is { } run) NotApproved(run, action, element, batch.View, reason);
            batch.Fail(what, job.Auto is null ? "the owner refused; do not retry it"
                : "not approved (No, or no answer); do not retry it, carry on with what you can");
            return false;
        }
        // Keys must not land anywhere else.
        if (!_settings.DryRun && !await RestoreAsync(job, before).ConfigureAwait(false) && action is not (OpenAction or FocusAction))
        {
            batch.Fail(what, "approved, but the window lost focus while asking");
            return false;
        }
        return true;
    }

    /// <summary>
    /// Types in pieces, looking between them: the owner may switch windows, and a Tab or Enter moves on to a control
    /// that has to be judged like the first one. False when it stopped early; the batch then says why.
    /// </summary>
    async Task<bool> TypeAsync(Job job, Batch batch, string what, TypeAction action, UiElement? first, string? judged)
    {
        var segments = Segments(action.Text);
        var approved = new HashSet<(string, UiElement?)>();
        if (judged is not null && first is not null) approved.Add((judged, first with { Value = null }));
        int sent = 0;
        bool Stop(string why)
        {
            if (sent > 0)
            {
                job.Actions++;
                batch.Actions++;
                batch.Ran.Add($"typed only the first {sent} characters");
                batch.Since = null;   // the last of it has only just gone
                Probe?.Changed();
            }
            batch.Fail(what, why);
            return false;
        }

        var into = first;
        for (int k = 0; k < segments.Count; k++)
        {
            var segment = segments[k];
            // In a document Enter is only a new line, so the rest goes where the start went.
            if (k > 0 && segments[k - 1][^1] == '\n' && into?.Role == "document")
            {
                if (!KeysStayPut(job, batch, out var front)) return Stop(Intruder(front));
            }
            else if (k > 0)
            {
                await Task.Delay(FocusMoveMs, job.Ct).ConfigureAwait(false);
                Guard(job);
                if (!KeysStayPut(job, batch, out var front)) return Stop(Intruder(front));
                if (Probe is not null)
                {
                    var focus = into = Focused(job);
                    if (focus?.IsPassword == true) job.Auto?.Secret(segment);
                    var risk = RiskGate.Reason(new TypeAction(segment), focus, WithFocus(InFront(batch), focus), job.Typed);
                    if (focus is null && (segment.Contains('\n') || batch.View.Elements.Any(e => e.IsPassword)))
                        risk ??= "Swoop cannot see where the rest of this goes.";
                    // The same reason about the same control was already answered, as with every line typed into a terminal.
                    if (risk is not null && Permissions.NeedsYes(_settings.Permission, risk, null, out var why)
                        && !approved.Contains((risk, focus is null ? null : focus with { Value = null })))
                    {
                        if (job.Auto?.Refused.Contains(Sameness(action, focus, batch.View)) == true) return Stop("it was not approved before; do not retry it");
                        if (!await ApproveAsync(job, batch, what, action, focus, why).ConfigureAwait(false)) return false;
                        approved.Add((risk, focus is null ? null : focus with { Value = null }));
                    }
                }
            }

            // Enter goes on its own when the screen has to be sampled just before it.
            bool enterAlone = Settle is not null && segment.EndsWith('\n');
            foreach (var chunk in Chunks(enterAlone ? segment[..^1] : segment))
            {
                Guard(job);
                if (sent > 0 && !KeysStayPut(job, batch, out var front)) return Stop(Intruder(front));
                _input.TypeText(chunk, job.Ct);
                sent += chunk.Length;
                batch.MayChange = chunk.EndsWith('\n') ? WindowChange.SameApp : WindowChange.None;
                Remember(chunk);
            }
            if (enterAlone)
            {
                if (segment.Length > 1) await Task.Delay(EnterBreathMs, job.Ct).ConfigureAwait(false);
                Guard(job);
                if (sent > 0 && !KeysStayPut(job, batch, out var front)) return Stop(Intruder(front));
                if (k == segments.Count - 1 && into?.Role != "document") MarkScreen(batch);
                _input.TypeText("\n", job.Ct);
                sent++;
                batch.MayChange = WindowChange.SameApp;
                Remember("\n");
            }
            if (segment[^1] is '\t' or '\n') job.Moved = segment[^1] == '\t' ? FocusMove.Traversal : FocusMove.Submit;
        }
        return true;

        void Remember(string chunk)
        {
            var typed = job.Typed + chunk;
            typed = typed[(typed.LastIndexOfAny(['\n', '\t']) + 1)..];
            job.Typed = typed.Length <= 200 ? typed : typed[..200];
        }
    }

    /// <summary>The text cut after every Tab and Enter.</summary>
    static List<string> Segments(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var parts = new List<string>();
        for (int start = 0, i = 0; i < text.Length; i++)
            if (text[i] is '\t' or '\n' || i == text.Length - 1)
            {
                parts.Add(text[start..(i + 1)]);
                start = i + 1;
            }
        return parts.Count > 0 ? parts : [text];
    }

    static IEnumerable<string> Chunks(string text)
    {
        for (int start = 0, length; start < text.Length; start += length)
        {
            length = Math.Min(TypeChunk, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1])) length--;
            yield return text.Substring(start, length);
        }
    }

    // ---- Where keys would go ----

    static bool IsGlobalKey(string combo) =>
        RiskGate.Chord(combo) is var (_, keys) && keys.All(k => k is "volumemute" or "volumedown" or "volumeup" or "media");

    static bool IsSwoopShortcut(string combo)
    {
        var keys = combo.ToLowerInvariant().Split('+', StringSplitOptions.TrimEntries);
        return keys.Any(k => k is "ctrl" or "control") && keys.Contains("alt") && keys.Any(k => k is "space" or "s");
    }

    static bool OpensUi(string combo) => RiskGate.Chord(combo) is var (mods, keys)
        && (keys.Contains("enter") || mods.Contains("win") || keys.Contains("win") || mods == "ctrl" && keys.Any(k => k is "n" or "o" or "s" or "p")
            || mods == "alt" && keys.Contains("f4"));

    static bool IsNewLine(AgentAction action, UiElement? focus) => focus?.Role == "document"
        && (action is TypeAction || action is KeyAction k && RiskGate.Chord(k.Combo) is var (mods, keys) && mods is "" or "shift" && keys.Contains("enter"));

    static bool Commits(AgentAction action) => action switch
    {
        ClickAction c => c.Button != MouseButton.Right,
        DragAction or TypeAction => true,
        KeyAction k => !(RiskGate.Chord(k.Combo) is var (mods, keys) && mods is "" or "shift" or "ctrl"
            && keys.All(x => x is "tab" or "up" or "down" or "left" or "right" or "home" or "end" or "pageup" or "pagedown" or "esc")),
        _ => false,
    };

    /// <summary>Keystrokes that can put text somewhere or press the focused control.</summary>
    static bool Activates(AgentAction action) => action is TypeAction
        || action is KeyAction k && RiskGate.Chord(k.Combo) is var (mods, keys)
            && (keys.Contains("enter") || mods is "" or "shift" && keys.Any(x => x.Length == 1 || x == "space")
                || mods == "ctrl" && keys.Contains("v") || mods == "shift" && keys.Contains("insert"));

    static FocusMove Move(AgentAction action)
    {
        switch (action)
        {
            case ClickAction: return FocusMove.Click;
            case DragAction or OpenAction or FocusAction: return FocusMove.Other;
            case TypeAction t: return t.Text.Contains('\n') ? FocusMove.Submit : t.Text.Contains('\t') ? FocusMove.Traversal : FocusMove.None;
            case KeyAction k:
                if (RiskGate.Chord(k.Combo) is not var (mods, keys)) return FocusMove.Other;
                if (keys.Contains("enter")) return FocusMove.Submit;
                // Editing keys leave the focus where it is.
                if (mods == "ctrl" && keys.All(x => x is "a" or "c" or "v" or "x" or "z" or "y" or "left" or "right" or "backspace" or "delete")) return FocusMove.None;
                if (keys.Any(x => x is "tab" or "up" or "down" or "left" or "right")) return FocusMove.Traversal;
                return mods is "" or "shift" && keys.All(x => x.Length == 1 || x is "backspace" or "delete" or "home" or "end")
                    || IsGlobalKey(k.Combo) ? FocusMove.None : FocusMove.Other;
            default: return FocusMove.None;
        }
    }

    /// <summary>What has the focus now. Once it may have moved, the old view is no guide to where.</summary>
    UiElement? Focused(Job job)
    {
        if (Probe?.Focused() is { } now && !(now.Name.Length == 0 && now.Role is "pane" or "window" or "control")) return now;
        return job.Moved is FocusMove.None or FocusMove.Click ? job.Focus : null;
    }

    static Observation WithFocus(Observation seen, UiElement? focus)
    {
        var elements = seen.Elements.Select(e => e.Focused ? e with { Focused = false } : e).ToList();
        if (focus is not null) elements.Add(focus with { Focused = true });
        return seen with { Elements = elements };
    }

    /// <summary>
    /// False when a window we had no part in has come to the front. One that our last action could have opened
    /// becomes the expected one.
    /// </summary>
    bool KeysStayPut(Job job, Batch batch, out nint front)
    {
        front = _apps.ForegroundWindow;
        if (batch.Expected == 0 || front == batch.Expected || !batch.Adopted && front == batch.Foreground) return true;
        if (front == 0) return false;
        string was = ProcessOf(batch.Expected, batch), now = ProcessOf(front, batch);
        bool ours = batch.MayChange == WindowChange.Anywhere
            || batch.MayChange == WindowChange.SameApp && was.Length > 0 && was.Equals(now, StringComparison.OrdinalIgnoreCase)
            || IsStartSearch(was) && IsStartSearch(now)    // typing into Start hands over to Search
            || batch.MayChange == WindowChange.SameApp && IsStartSearch(was);   // and Enter there starts another app
        if (!ours) return false;
        (batch.Expected, batch.Adopted, job.Focus) = (front, true, null);
        if (job.Moved is FocusMove.None or FocusMove.Click) job.Moved = FocusMove.Other;
        return true;
    }

    static bool IsStartSearch(string process) => process.ToLowerInvariant() is "startmenuexperiencehost" or "searchhost" or "searchapp";

    string ProcessOf(nint window, Batch batch) =>
        window == batch.View.Window && batch.View.ProcessName.Length > 0 ? batch.View.ProcessName
        : WindowProbe?.ProcessName(window) is { Length: > 0 } name ? name : Info(window)?.ProcessName ?? "";

    string Intruder(nint front) => $"another window came to the front: \"{Messages.Clean(Info(front)?.Title ?? "unknown", 60)}\"";

    // ---- After an action ----

    /// <summary>Records what the action means for focus, the front window and the pauses that follow it.</summary>
    static void After(Job job, Batch batch, AgentAction action, UiElement? element)
    {
        bool submits = action is TypeAction t && t.Text.Contains('\n') || action is KeyAction e && RiskGate.Chord(e.Combo) is var (_, sent) && sent.Contains("enter");
        // A new line in a document changes next to nothing, so no visible change is waited for.
        bool opensUi = (submits || action is KeyAction k && OpensUi(k.Combo)) && !IsNewLine(action, element);

        var move = Move(action);
        if (move != FocusMove.None)
        {
            job.Focus = move == FocusMove.Click ? element : null;
            job.Moved = move;
            if (action is not TypeAction) job.Typed = "";
        }
        batch.MayChange = action switch
        {
            KeyAction w when RiskGate.Chord(w.Combo) is var (mods, keys)
                && (mods.Contains("win") || keys.Contains("win") || mods == "alt" && keys.Any(x => x is "tab" or "esc")) => WindowChange.Anywhere,
            ClickAction or DragAction or KeyAction => WindowChange.SameApp,
            TypeAction => submits ? WindowChange.SameApp : WindowChange.None,
            _ => batch.MayChange,
        };

        batch.Gap = opensUi ? (150, 800, true) : action is ClickAction or KeyAction or DragAction ? (60, 400, false) : null;
        batch.ExpectChange = opensUi || action is ClickAction;
        // Clicking into a text field, or on what is already selected, may rightly show nothing, and twice does no harm.
        bool quiet = action is ClickAction { Button: MouseButton.Left, Count: 1, Target.ElementId: not null }
            && element is { Role: "edit" } or { Role: "tab" or "radio", Value: "selected" };
        batch.ChangeStart = quiet ? QuietStartMs : ChangeStartMs;

        var (min, max) = action switch
        {
            _ when submits => (350, 3000),
            ClickAction { Count: 2 } => (300, 3000),
            ClickAction => (150, 2000),
            KeyAction or DragAction => (150, 1500),
            TypeAction => (80, 600),
            ScrollAction => (100, 800),
            HoverAction => (250, 1000),
            _ => (300, 3000)
        };
        batch.Settle(min, max);
    }

    void MarkScreen(Batch batch)
    {
        if (_settings.DryRun || Settle is not { } settle) return;
        try { batch.Mark = settle.Mark(_apps.ForegroundWindow, batch.Mark); }
        catch (InvalidOperationException) { batch.Mark = null; }   // locked or secure desktop
    }

    Task SettleAsync(Job job, Batch batch, int min, int max, bool expectChange)
    {
        // What has passed since the input was sent (the rest of the reply, a "wait" line) is not waited a second time.
        // The screen must still be seen standing still, however long ago that was.
        var gone = batch.Since?.Elapsed ?? TimeSpan.Zero;
        TimeSpan Left(int milliseconds) => Ms(milliseconds) > gone ? Ms(milliseconds) - gone : TimeSpan.Zero;
        return Settle is { } settle && batch.Mark is { } mark
            ? settle.WaitAsync(mark, Left(min), Ms(max), expectChange ? Left(Math.Min(max, batch.ChangeStart)) : TimeSpan.Zero, job.Pointer, job.Ct)
            : _screen.WaitForStableAsync(_apps.ForegroundWindow, Left(min), Ms(max), job.Ct);
    }

    /// <summary>
    /// What the risk check judges keystrokes against. After a change of window they go somewhere the model has not
    /// seen yet, so the check must know that window (a terminal, a chat) rather than the old one.
    /// </summary>
    Observation InFront(Batch batch)
    {
        var view = batch.View;
        var front = _apps.ForegroundWindow;
        if (front == view.Window || !batch.Switched && !batch.Adopted && front == batch.Foreground) return view;
        return view with
        {
            Window = front, WindowTitle = Info(front)?.Title ?? "", ProcessName = ProcessOf(front, batch), Shot = null, Elements = []
        };
    }

    static bool Locate(Observation view, Target target, out Point screen, out UiElement? element, out string why)
    {
        (screen, element, why) = (default, null, "");
        if (target.ElementId is int id)
        {
            element = view.Element(id);
            if (element is null) why = $"no element {id} in that view";
            else screen = element.Center;
            return element is not null;
        }
        if (view.Shot is not { } shot || target.ImagePoint is not { } p) { why = "there is no screenshot to take a point from"; return false; }
        if (p.X < 0 || p.Y < 0 || p.X >= shot.ImageSize.Width || p.Y >= shot.ImageSize.Height) { why = "point is outside the screenshot"; return false; }
        var at = screen = shot.ToScreen(p);
        // The risk check needs to know what a point click would hit.
        element = view.Elements.Where(e => e.Bounds.Contains(at)).MinBy(e => (long)e.Bounds.Width * e.Bounds.Height);
        return true;
    }

    /// <summary>Where an untargeted scroll goes: the middle of the front window, which is the one it is meant for.</summary>
    Point Middle(nint window)
    {
        var monitor = _screen.MonitorBounds(window);
        var area = window != 0 && WindowProbe?.Bounds(window) is { } bounds && Rectangle.Intersect(bounds, monitor) is { Width: > 0, Height: > 0 } shown
            ? shown : monitor;
        return new(area.X + area.Width / 2, area.Y + area.Height / 2);
    }

    // ---- Windows ----

    (Observation, nint) Look(Job job, ObserveOptions? options = null)
    {
        var foreground = _apps.ForegroundWindow;
        var view = _observer.Observe(options);
        (job.Focus, job.Moved) = (view.Elements.FirstOrDefault(e => e.Focused), FocusMove.None);
        return (view, foreground);
    }

    WindowInfo? Info(nint window) => window == 0 ? null : _apps.Windows().FirstOrDefault(w => w.Handle == window);

    async Task<bool> AwaitAppAsync(Job job, (nint Before, string Name, string Result) app)
    {
        var watch = Stopwatch.StartNew();
        var wanted = Letters(app.Name);
        while (true)
        {
            var front = _apps.ForegroundWindow;
            if (Info(front) is { } window)
            {
                var process = Letters(window.ProcessName);
                bool byProcess = wanted.Length > 0 && (process.Contains(wanted) || process.Length >= 4 && wanted.Contains(process));
                bool byTitle = wanted.Length > 0 && Letters(window.Title).Contains(wanted);
                bool late = watch.Elapsed >= AppMatchGrace;
                // IApps may know the app by another name; its report then names the window it brought up.
                bool named = window.Title.Length > 0 && app.Result.Contains(window.Title, StringComparison.Ordinal);
                // The old window's title may mention the name by chance ("mail" in "Gmail"), so it must wait out the grace.
                if (front != app.Before ? named || byProcess || byTitle || late : named || byProcess || byTitle && late) break;
            }
            if (watch.Elapsed >= AppTimeout) return false;
            await Task.Delay(20, job.Ct).ConfigureAwait(false);
        }
        await _screen.WaitForStableAsync(_apps.ForegroundWindow, Ms(200), Ms(1500), job.Ct).ConfigureAwait(false);
        return true;
    }

    static string Letters(string s) => string.Concat(s.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>Brings back the window that was in front before we showed a prompt.</summary>
    async Task<bool> RestoreAsync(Job job, nint window)
    {
        if (window == 0 || await CameBack(150).ConfigureAwait(false)) return true;
        if (Info(window) is not { } info) return false;
        Guard(job);
        _apps.Focus(info.Title, out _);
        return await CameBack(400).ConfigureAwait(false);

        async Task<bool> CameBack(int milliseconds)
        {
            var watch = Stopwatch.StartNew();
            while (_apps.ForegroundWindow != window)
            {
                if (watch.ElapsedMilliseconds >= milliseconds) return false;
                await Task.Delay(20, job.Ct).ConfigureAwait(false);
            }
            return true;
        }
    }

    // ---- Stopping ----

    static bool AtCorner(Point p) => p.X >= 0 && p.Y >= 0 && p.X <= CornerSize && p.Y <= CornerSize;

    /// <summary>True once the owner has moved the pointer into the primary screen's top-left corner.</summary>
    bool CornerHit(Job job)
    {
        var p = _input.CursorPosition;
        if (!AtCorner(p)) job.CornerArmed = true;
        else if (job.CornerArmed && !(job.Pointer is { } own && Math.Abs(own.X - p.X) <= CornerSize && Math.Abs(own.Y - p.Y) <= CornerSize))
            job.Corner = true;
        return job.Corner;
    }

    void Guard(Job job)
    {
        if (CornerHit(job)) job.Cts.Cancel();
        job.Ct.ThrowIfCancellationRequested();
    }

    async Task WatchCornerAsync(Job job, CancellationToken stop)
    {
        try
        {
            while (!CornerHit(job)) await Task.Delay(40, stop).ConfigureAwait(false);
            job.Cts.Cancel();
        }
        catch (OperationCanceledException) { }
    }

    (bool, string) GiveUp(Job job, string why)
    {
        _ui.Say(why);
        job.Ending = why;
        return (false, why);
    }

    // ---- The record that stands in for the conversation ----

    /// <summary>Writes what the latest batch did into the record, once.</summary>
    void Record(Job job)
    {
        if (job.Batch is not { } batch || batch == job.Recorded) return;
        job.Recorded = batch;
        var parts = new List<string>();
        if (batch.Ran.Count > 0) parts.Add("did: " + string.Join("; ", batch.Ran));
        if (job.Request is null)
        {
            if (parts.Count > 0) _history.Aside(Clock(), job.OwnerWords.Length > 0 ? job.OwnerWords : null, "Swoop did this itself, without asking you: " + string.Join("; ", batch.Ran));
            return;
        }
        if (batch.Failed is not null) parts.Add("failed: " + batch.Failed);
        if (batch.Said is not null) parts.Add("you said: " + Messages.Clean(batch.Said, 100));
        if (batch.Question is not null) parts.Add("you asked: " + Messages.Clean(batch.Question, 120));
        if (batch.Reply is not null) parts.Add("owner answered: " + Messages.Clean(batch.Reply, 120));
        if (batch.Answer is { Length: > 0 } answer) parts.Add("you answered: " + Messages.Clean(answer, 200));
        if (parts.Count > 0) _history.Step(string.Join("; ", parts));
    }

    /// <summary>Puts the task in the record, with the app it left in front (unknown while one is still opening).</summary>
    void Close(Job job)
    {
        Record(job);
        var app = job.Batch is { PendingApp: not null } ? ""
            : job.Batch is { } batch ? ProcessOf(_apps.ForegroundWindow, batch) : "";
        if (job.Request is not null) _history.End(job.Ending, app, Clock());
        else if (job.Batch is not null) _history.Where(app);
    }

    string Preferences(string request, Observation view) =>
        Memory?.Relevant(request, view.ProcessName) is { Count: > 0 } facts
            ? "Owner's saved preferences:\n" + string.Concat(facts.Select(f => "- " + f + "\n")) : "";

    static TimeSpan Ms(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
}
