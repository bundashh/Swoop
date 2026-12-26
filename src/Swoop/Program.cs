using System.Diagnostics;
using System.Runtime.InteropServices;
using Swoop.Agent;
using Swoop.Claude;
using Swoop.Desktop;
using Swoop.Ui;
using Swoop.Voice;

namespace Swoop;

internal static class Program
{
    const string Usage = """
        swoop                     the overlay (Ctrl+Alt+Space type, Ctrl+Alt+Q stop)
          --once "task"           run one task in this console, then exit
          --observe ["task"]      print what would be sent to Claude; save the screenshot to logs/
          --check                 verify the Claude login and the speech files
          --dry-run               decide actions but perform none
          --model <id>            claude-sonnet-5-6 (default), claude-haiku-5-5, claude-opus-5-6,
                                  or auto (picks one per request)
        """;

    [STAThread]
    static int Main(string[] args)
    {
        // Before anything asks Windows for a coordinate.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string? once = null, model = null, observeTask = null;
        bool dryRun = false, observe = false, check = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--once" when i + 1 < args.Length: once = args[++i]; break;
                case "--model" when i + 1 < args.Length: model = args[++i]; break;
                case "--dry-run": dryRun = true; break;
                case "--observe":
                    observe = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) observeTask = args[++i];
                    break;
                case "--check": check = true; break;
                default:
                    Console.Error.WriteLine(Usage);
                    return args[i] is "--help" or "-h" or "/?" ? 0 : 2;
            }
        }

        var log = new FileLog(Path.Combine(FileLog.Folder, "swoop.log"));
        var overlayMode = once == null && !observe && !check;
        if (overlayMode) DetachOwnConsole(log);

        var settings = Settings.Load();
        if (model != null) settings.Model = model;
        if (dryRun) settings.DryRun = true;

        try
        {
            if (observe) return Observe(settings, observeTask);
            if (check) return End(CheckAsync(settings).GetAwaiter().GetResult());
            if (once != null) return OnceAsync(settings, once, log).GetAwaiter().GetResult();
            return End(RunOverlay(settings, log));
        }
        catch (Exception e)
        {
            log.Write("fatal " + e);
            Console.Error.WriteLine(e.Message);
            if (overlayMode) MessageBox.Show(e.Message, "Swoop could not start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return End(1);
        }
    }

    /// <summary>
    /// Ends the process without unloading its libraries: one, probably the speech one, can spin a CPU core
    /// there and keep a closed Swoop alive. Call only once everything is disposed and saved. Claude processes
    /// still running die with the job object.
    /// </summary>
    static int End(int code)
    {
        TerminateProcess(GetCurrentProcess(), code);
        return code;   // only if Windows refused
    }

    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(nint process, int code);

    /// <summary>Started by double-click, the exe owns a console window nobody needs.</summary>
    static void DetachOwnConsole(FileLog log)
    {
        if (UiNative.GetConsoleProcessList(new uint[2], 2) != 1) return;   // run from a terminal: keep it
        UiNative.FreeConsole();
        Console.SetOut(TextWriter.Null);
        Console.SetError(new LogWriter(log));
    }

    sealed class LogWriter(FileLog log) : StringWriter
    {
        public override void WriteLine(string? value) => log.Write("stderr " + value);
    }

    /// <summary>A request goes to the local fast path first, else to Claude.</summary>
    static Func<string, CancellationToken, Task<TaskOutcome>> Router(AgentRunner runner, bool autonomy = false) => (text, ct) =>
        // Before everything else: a request to be shown must never reach anything that acts.
        Guide.Goal(text) is { } lesson ? runner.RunGuideAsync(lesson, ct) :
        autonomy && Autonomy.Goal(text) is { } goal ? runner.RunAutonomyAsync(goal, ct) :
        FastPath.TryParse(text) is { } actions ? runner.RunDirectAsync(actions, ct, text) : runner.RunAsync(text, ct);

    static (AgentRunner Runner, Observer Observer) Compose(IModel model, IAgentUi ui, Settings settings, IPainter painter)
    {
        var screen = new ScreenCapture();
        var apps = new AppControl();
        var observer = new Observer(screen, new UiTree(), apps, settings);
        return (new AgentRunner(model, observer, screen, new InputDriver(), apps, ui, settings) { Painter = painter }, observer);
    }

    // ---- overlay ----

    static int RunOverlay(Settings settings, FileLog log)
    {
        // Set only when testing, to run a second copy beside the owner's.
        var instance = Environment.GetEnvironmentVariable("SWOOP_INSTANCE");
        using var single = new Mutex(true, @"Local\Swoop.Overlay" + instance, out var first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Swoop.Show" + instance);
        if (!first) { show.Set(); return 0; }     // the running copy opens its text box

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => log.Write("ui error " + e.Exception);

        using var overlay = new Overlay(settings);
        var model = new ClaudeModel(settings);
        using var painter = new Painter(settings);
        var (runner, observer) = Compose(model, overlay, settings, painter);
        observer.Prefetch();   // the first capture in a process costs about 100 ms; pay it now
        using var recogniser = new SherpaListener(settings) { IsClosed = FastPath.IsClosed };
        using var speaker = new Speaker(settings, log.Write);
        // Everything that acts on what is heard goes through this, so Swoop never obeys its own voice.
        var listener = new EchoGuard(recogniser, speaker);
        runner.Aloud += speaker.Say;
        runner.Hush += speaker.Silence;
        using var usage = new UsageTracker(settings, overlay.ShowUsage, log.Write);
        runner.Usage = async ct =>
        {
            var read = await UsageMeter.ReadAsync(settings, ct);
            if (read is not null) overlay.ShowUsage(read);
            return read;
        };
        runner.KeepAwake = () => new KeepAwake();
        runner.ReportFolder = FileLog.Folder;
        runner.AutonomyChanged += overlay.ShowAutonomy;
        var loop = new RequestLoop(Router(runner, autonomy: true), busy =>
        {
            overlay.SetBusy(busy);
            if (!busy) usage.Refresh();
        }, overlay.Say, log, () => settings.Model);
        overlay.UsageWanted += usage.Refresh;
        runner.ModelPicked += overlay.ShowModel;
        runner.SavingsChanged += overlay.ShowSavings;
        if (runner.Meter is { } meter) overlay.ShowSavings(meter.Total);
        if (runner.Tokens is { } tokens) overlay.TokenUse = () => tokens.Report(DateTime.Now);
        runner.TokensChanged += overlay.RefreshTokens;
        overlay.MemoryFileWanted += () => OpenMemoryFile(runner.Memory, overlay, log);

        overlay.Logged += log.Write;
        overlay.Attach(listener);
        // Look at the screen while the owner is still talking, so it is ready when they stop.
        listener.Partial += text => { if (!loop.Busy && (!settings.NeedSwoopFirst || SpokenRules.AfterName(text) != null)) observer.Prefetch(); };
        overlay.VoiceChanged += () =>
        {
            log.Write($"need_swoop_first={settings.NeedSwoopFirst}");
            try { settings.SaveVoice(); }
            catch (Exception e) { log.Write("voice choice not saved: " + e.Message); }
        };
        loop.Hush = speaker.Silence;
        overlay.Guiding = () => runner.Guiding;
        void SetSpeaking(bool on)
        {
            settings.SpeakReplies = on;
            log.Write($"speak_replies={on}");
            try { settings.SaveSpeak(); }
            catch (Exception e) { log.Write("speech choice not saved: " + e.Message); }
            if (!on) speaker.Silence();
            overlay.Brief(on ? "Speaking my replies." : "Spoken replies are off.");
            if (on) speaker.Say("Okay, I will speak my replies.");
        }
        overlay.Submitted += text =>
        {
            if (IsQuit(text)) Quit();
            else if (SpokenRules.VoiceSwitch(text) is { } speak) SetSpeaking(speak);
            else if (runner.Guiding && Guide.IsNext(text)) runner.AddInstruction(text);
            else loop.Submit(text);
        };
        // Spoken words wait their turn, or steer a running long task; a typed command replaces what runs.
        overlay.Spoken += text =>
        {
            if (IsQuit(text)) Quit();
            else if (SpokenRules.VoiceSwitch(text) is { } speak) SetSpeaking(speak);
            else if (!loop.Busy && runner.GuidedRecently && Guide.IsNext(text)) return;   // the guide has just ended
            else loop.SubmitSpoken(text);
        };
        loop.Steer = text =>
        {
            if (runner.GuidedRecently && Guide.IsNext(text))
            {
                runner.AddInstruction(text);
                return true;
            }
            // Asking to be shown is a request of its own: it must not join a task that clicks.
            if (Guide.Goal(text) != null) return false;
            var taken = runner.AddInstruction(text);
            if (taken) overlay.Brief("Added: " + text);
            return taken;
        };
        loop.Queued += text => overlay.Brief("Queued: " + text);
        runner.Unheard += loop.SubmitSpoken;
        // Nothing is done while the owner is mid-sentence. Words make the start of one; its Final the end, passed on
        // from the UI thread so that it comes after the sentence itself has been added to the task.
        listener.Partial += text =>
        {
            if (settings.NeedSwoopFirst && SpokenRules.AfterName(text) == null) return;
            runner.OwnerSpeaking(true);
            if (loop.Busy && overlay.MicLive && !SpokenRules.HasStop(text))
                overlay.Status("Listening: " + (text.Length > 40 ? "…" + text[^40..] : text));
        };
        listener.Final += _ =>
        {
            try
            {
                overlay.BeginInvoke(() =>
                {
                    runner.OwnerSpeaking(false);
                    if (loop.Busy) overlay.Status("Thinking");
                });
            }
            catch (InvalidOperationException) { runner.OwnerSpeaking(false); } // closing
        };
        overlay.StopRequested += () =>
        {
            loop.Stop();
            painter.HidePointer();
            painter.Erase();
        };
        overlay.PermissionChosen += level =>
        {
            settings.Permission = level;
            log.Write($"permission={level}");
            try { settings.SavePermission(); }
            catch (Exception e) { log.Write("permission not saved: " + e.Message); }
        };
        loop.Forget = () =>
        {
            runner.NewConversation();
            painter.HidePointer();
            painter.Erase();
            overlay.Say("Context cleared.");
        };
        overlay.NewConversationRequested += () => loop.ClearContext();
        overlay.ModelChosen += id =>
        {
            // The next turn picks this up; a running task is not interrupted.
            settings.Model = id;
            log.Write($"model={id}");
            try { settings.SaveModel(); }
            catch (Exception e) { log.Write("model not saved: " + e.Message); }
            overlay.Say(id == ModelRouter.Auto ? "Auto: I pick a model for each request." : $"Now using {Overlay.ShortName(id)}.");
        };
        overlay.TeamChosen += on =>
        {
            settings.TeamMode = on;
            log.Write($"team_mode={on}");
            try { settings.SaveTeam(); }
            catch (Exception e) { log.Write("team mode not saved: " + e.Message); }
            overlay.Say(on ? "Team mode on: with Sonnet or Auto, Haiku can do the clicking." : "Team mode off.");
        };
        overlay.EffortChosen += level =>
        {
            settings.Effort = level;
            log.Write($"effort={level}");
            try { settings.SaveEffort(); }
            catch (Exception e) { log.Write("reasoning level not saved: " + e.Message); }
            model.Relaunch();              // warm processes were started with the old level
        };
        overlay.QuitRequested += Quit;
        overlay.FormClosed += (_, _) => Application.ExitThread();

        void Quit()
        {
            // Whatever is stuck, the process is gone a few seconds after this. Its Claude processes die with it.
            new Thread(() =>
            {
                Thread.Sleep(4000);
                log.Write("forced exit");
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }) { IsBackground = true }.Start();
            log.Write("quit");
            loop.Stop();                 // first, so no further action is taken
            painter.HidePointer();
            painter.Erase();
            try { overlay.BeginInvoke(overlay.Close); }   // after the menu or click that asked has finished
            catch (InvalidOperationException) { }
        }

        overlay.Activate_Global();
        overlay.Show();
        var waiting = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => overlay.OpenTyping(), null, Timeout.Infinite, false);
        _ = Guard(Task.Run(() => model.WarmAsync()), "Claude start-up", overlay, log);
        if (!listener.Available) log.Write("voice unavailable: " + listener.Problem);
        // Loaded either way, so turning the microphone on is instant; it opens now only with MicOnStart.
        _ = recogniser.Loaded.ContinueWith(loaded =>
        {
            if (loaded.Result) overlay.BeginListening();
            else overlay.Say("Voice input is not available: " + listener.Problem);
        }, TaskScheduler.Default);
        log.Write($"started model={settings.Model} dry_run={settings.DryRun}");

        Application.Run();

        waiting.Unregister(null);
        loop.Stop().Wait(2000);
        model.DisposeAsync().AsTask().Wait(3000);
        return 0;
    }

    /// <summary>In Notepad, for the owner to read or edit. Only the menu calls this.</summary>
    static void OpenMemoryFile(Memory? memory, IAgentUi ui, FileLog log)
    {
        if (memory is null) return;
        try
        {
            if (!File.Exists(memory.FilePath))
                File.WriteAllText(memory.FilePath, "# Swoop's memory: one fact per line, edit freely. Lines starting \"always:\" go with every request.\n");
            var notepad = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
            notepad.ArgumentList.Add(memory.FilePath);
            Process.Start(notepad)?.Dispose();
        }
        catch (Exception e)
        {
            log.Write("memory file not opened: " + e.Message);
            ui.Say("I could not open the memory file: " + e.Message);
        }
    }

    static bool IsQuit(string text) => text.Trim().TrimEnd('.', '!').ToLowerInvariant()
        is "quit" or "quit swoop" or "close swoop" or "exit swoop" or "shut down swoop";

    static async Task Guard(Task task, string what, IAgentUi ui, FileLog log)
    {
        try { await task; }
        catch (Exception e)
        {
            log.Write($"{what} failed: {e}");
            ui.Say($"{what} failed: {e.Message}");
        }
    }

    // ---- console modes ----

    static async Task<int> OnceAsync(Settings settings, string task, FileLog log)
    {
        var ui = new ConsoleUi();
        await using var model = new ClaudeModel(settings);
        using var painter = new Painter(settings);
        var runner = Compose(model, ui, settings, painter).Runner;
        string? picked = null;
        SavingsReport? saved = null;
        runner.ModelPicked += id => { if (id != picked) Console.WriteLine("model: " + Overlay.ShortName(picked = id)); };
        runner.SavingsChanged += report => saved = report;
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

        var clock = Stopwatch.StartNew();
        var outcome = await Task.Run(() => Router(runner)(task, stop.Token));
        var line = RequestLoop.Describe(task, settings.Model, outcome, clock.Elapsed, stop.IsCancellationRequested);
        log.Write(line);
        Console.WriteLine(line);
        if (saved != null) Console.WriteLine(saved.Summary());
        // Drawings live as long as the process, so give them a moment to be looked at.
        if (painter.HasDrawings) await Task.Delay(TimeSpan.FromSeconds(10));
        return outcome.Success ? 0 : 1;
    }

    static int Observe(Settings settings, string? task)
    {
        var screen = new ScreenCapture();
        var observer = new Observer(screen, new UiTree(), new AppControl(), settings);
        var view = observer.Observe();
        Console.WriteLine($"Owner: {task ?? "(your request)"}\n");
        Console.WriteLine(Messages.Screen(view));
        Console.WriteLine($"\nobserved in {view.Took.TotalMilliseconds:0} ms, {view.Elements.Count} elements");
        if (view.Shot is not { } shot) return 1;
        Directory.CreateDirectory(FileLog.Folder);
        var path = Path.Combine(FileLog.Folder, $"observe-{DateTime.Now:yyyyMMdd-HHmmss}.jpg");
        File.WriteAllBytes(path, shot.Jpeg);
        Console.WriteLine($"screenshot {shot.ImageSize.Width}x{shot.ImageSize.Height}, {shot.Jpeg.Length / 1024} KB: {path}");
        return 0;
    }

    static async Task<int> CheckAsync(Settings settings)
    {
        var ok = true;
        using (var listener = new SherpaListener(settings))
        {
            var loaded = await Task.WhenAny(listener.Loaded, Task.Delay(30000)) == listener.Loaded && listener.Loaded.Result;
            var good = loaded && listener.Available;
            // Voice is optional, so it does not fail the check.
            Console.WriteLine(good ? $"speech: ok ({settings.SpeechDir})" : $"speech: {listener.Problem ?? "did not load in 30 s"}");
        }

        await using var model = new ClaudeModel(settings);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var reply = await model.SendAsync(new UserTurn("Connection check. Nothing to do on the PC. Reply with exactly: done ok", null), _ => { }, limit.Token);
        new TokenMeter(TokenMeter.DefaultPath).Add(reply.Stats, DateTime.Now);
        if (reply.Error != null || reply.Cancelled)
        {
            Console.WriteLine($"claude: {reply.Error ?? "no answer within 60 s"}");
            ok = false;
        }
        else Console.WriteLine($"claude: ok, {ModelRouter.Concrete(settings.Model)}, first token {reply.Stats.FirstToken.TotalMilliseconds:0} ms, " +
            $"total {reply.Stats.Total.TotalMilliseconds:0} ms, replied \"{reply.Text.Trim()}\"");
        return ok ? 0 : 1;
    }
}
