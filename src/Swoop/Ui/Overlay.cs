using Swoop.Agent;
using Swoop.Claude;

namespace Swoop.Ui;

public enum UiState { Idle, Listening, Thinking, Acting }

/// <summary>
/// The pill. It never takes focus unless the owner is typing into it, is invisible to screen capture,
/// and lets the agent's synthetic clicks pass through. IAgentUi members may be called from any thread.
/// </summary>
public sealed partial class Overlay : Form, IAgentUi
{
    enum Mode { Bar, Typing, Confirm, Ask }

    const int HotKeyListen = 1, HotKeyStop = 2;
    const int ClickGuardMs = 350;          // a click already on its way when a dialog appears must not answer it

    public event Action<string>? Submitted;
    bool _sticky;                           // the reply is a report that stays
    AutonomyState? _autonomy;
    long _autonomySince;
    public void ShowAutonomy(AutonomyState? state) => Ui(() =>
    {
        _autonomy = state;
        if (state != null) _autonomySince = Environment.TickCount64 - (long)state.Elapsed.TotalMilliseconds;
        Invalidate();
    });

    public void Report(string text) => Ui(() =>
    {
        _replyTimer.Stop();
        _reply = text.Trim() + "\n(Click to dismiss)";
        _sticky = true;
        KeepOnTop();
        Arrange();
    });

    public event Action? StopRequested;
    public event Action<PermissionLevel>? PermissionChosen;
    public event Action? UsageWanted;
    UsageSnapshot? _usage;
    public void ShowUsage(UsageSnapshot usage) => Ui(() =>
    {
        _usage = usage;
        Arrange();                         // an open usage panel may gain a line
    });

    public static readonly (PermissionLevel Level, string Label)[] PermissionChoices =
    {
        (PermissionLevel.EveryAction, "Ask before every action"),
        (PermissionLevel.Normal, "Ask before risky actions (default)"),
        (PermissionLevel.AskLess, "Ask less: only delete, pay, passwords, commands"),
        (PermissionLevel.ClaudeDecides, "Let Claude decide when to ask"),
        (PermissionLevel.Never, "Never ask"),
    };
    public event Action? NewConversationRequested;
    public event Action? QuitRequested;
    public event Action<string>? Logged;

    readonly Settings _settings;
    readonly bool _offscreen;
    readonly GuardedTextBox _box = new() { BorderStyle = BorderStyle.None, AutoSize = false, Visible = false };
    readonly System.Windows.Forms.Timer _pulse = new() { Interval = 80 };
    string _working = "";                   // the long-task line as last invalidated
    readonly System.Windows.Forms.Timer _replyTimer = new();
    readonly System.Windows.Forms.Timer _dialogTimer = new() { Interval = 120000 };
    readonly ContextMenuStrip _menu = new(), _permissions = new();
    InputHooks? _hooks;
    QuitKey? _quitKey;
    string? _quitKeyName;
    NotifyIcon? _tray;
    ToolStripMenuItem? _quitItem;

    Mode _mode;
    UiState _state;
    bool _busy, _hotKeys;
    string _status = "", _reply = "", _prompt = "";
    string _listenKey = "Ctrl+Alt+Space";
    TaskCompletionSource<bool>? _confirm;
    TaskCompletionSource<string?>? _ask;
    long _dialogShownAt;
    nint _previous;
    Rectangle _menuBounds;

    public Overlay(Settings settings, bool offscreen = false, float scale = 0)
    {
        _settings = settings;
        _muted = !settings.MicOnStart;
        _offscreen = offscreen;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        Text = "Swoop";
        BackColor = Back;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);

        _box.BackColor = Field;
        _box.ForeColor = Ink;
        _box.KeyDown += OnBoxKey;
        Controls.Add(_box);

        _pulse.Tick += (_, _) =>
        {
            Invalidate(_dot);
            if (_autonomy is not { } run) return;
            var line = WorkingLine(run);
            if (line == _working) return;
            _working = line;
            Invalidate(_text);
        };
        _replyTimer.Tick += (_, _) => { _replyTimer.Stop(); _reply = ""; Arrange(); };
        _micTimer.Tick += (_, _) => SyncMic();
        _heardTimer.Tick += (_, _) => ClearHeard();
        _dialogTimer.Tick += (_, _) => { CloseConfirm(false); CloseAsk(null); };
        BuildMenu();

        SetScale(scale > 0 ? scale : 1);
        _ = Handle;                        // BeginInvoke needs a handle before the window is shown
        if (offscreen || scale <= 0) Place();   // an off-screen pill must be moved there before anyone shows it
        else Arrange();
    }

    public UiState State => _state;
    /// <summary>The confirm buttons and the text box, for tests.</summary>
    public (Rectangle No, Rectangle Yes) Choices => (_no, _yes);
    public Rectangle CloseButton => _close;
    public Rectangle MicButton => _mic;
    public Control InputBox => _box;
    public string Reply => _reply;

    // ---- window behaviour ----

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= UiNative.WS_EX_TOPMOST | UiNative.WS_EX_TOOLWINDOW | UiNative.WS_EX_NOACTIVATE | UiNative.WS_EX_LAYERED;
            return p;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UiNative.SetLayeredWindowAttributes(Handle, 0, 248, 2 /* LWA_ALPHA */);
        UiNative.ExcludeFromCapture(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case UiNative.WM_MOUSEACTIVATE when _mode is Mode.Bar or Mode.Confirm:
                m.Result = UiNative.MA_NOACTIVATE;
                return;
            case UiNative.WM_HOTKEY:
                if (m.WParam == HotKeyStop) StopEverything();
                else if (m.WParam == HotKeyListen) ListenOrType();
                return;
            case UiNative.WM_DPICHANGED:   // we lay out in our own units; WinForms must not rescale on top
                if (!_dragging) { SetScale((m.WParam.ToInt32() & 0xFFFF) / 96f); Arrange(); }
                return;
        }
        base.WndProc(ref m);
    }

    /// <summary>Global hotkeys and input hooks. Separate from the constructor so tests stay off the real desktop.</summary>
    public void Activate_Global()
    {
        var mods = UiNative.MOD_CONTROL | UiNative.MOD_ALT | UiNative.MOD_NOREPEAT;
        if (!UiNative.RegisterHotKey(Handle, HotKeyListen, mods, (uint)Keys.Space))
        {
            // Claude's desktop app claims Ctrl+Alt+Space, so keep a second choice.
            _listenKey = UiNative.RegisterHotKey(Handle, HotKeyListen, mods, (uint)Keys.S) ? "Ctrl+Alt+S" : "click to type";
            Log($"Ctrl+Alt+Space is taken by another app; using {_listenKey}");
        }
        if (!UiNative.RegisterHotKey(Handle, HotKeyStop, mods, (uint)Keys.Q)) Log("Ctrl+Alt+Q is taken by another app");
        _hotKeys = true;
        _quitKey = new QuitKey(() => QuitRequested?.Invoke());   // raised on its own thread
        _quitKeyName = _quitKey.Name;
        if (_quitKeyName is null) Log("Ctrl+Alt+X is taken by another app; use the X button or the tray icon to quit");
        if (_quitItem != null) _quitItem.ShortcutKeyDisplayString = _quitKeyName;
        ShowTrayIcon();
        _hooks = new InputHooks(OnHookMouse,
            () => MenuOpen || _mode is Mode.Confirm or Mode.Ask && UiNative.GetForegroundWindow() == Handle,
            // Posted, so the hook returns at once and the key goes on to the app.
            () => BeginInvoke(() => { if (_busy || _autonomy != null) StopEverything(); }));
        Invalidate();
    }

    /// <summary>A guide run is showing the owner something: it sends no keys, so typing need not interrupt it.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<bool>? Guiding { get; set; }

    bool OnHookMouse(Point p, bool injected)
    {
        UiNative.GetWindowRect(Handle, out var r);
        var overPill = p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
        var verdict = InputOrigin.Judge(injected, overPill, MenuOpen && _menuBounds.Contains(p),
            _mode is Mode.Confirm or Mode.Ask, _busy);
        if (verdict is MouseVerdict.Solid or MouseVerdict.ClickThrough)
            UiNative.SetExStyle(Handle, UiNative.WS_EX_TRANSPARENT, verdict == MouseVerdict.ClickThrough);
        return verdict == MouseVerdict.Swallow;
    }

    /// <summary>While one is open, the agent's own clicks and keys must not reach it and change a setting.</summary>
    bool MenuOpen => _menu.Visible || _permissions.Visible || _models.Visible;

    void UpdateGuards()
    {
        var needed = _busy || MenuOpen || _mode is Mode.Confirm or Mode.Ask;
        _hooks?.Set(needed);
        var through = _hooks != null && _busy && _mode is not (Mode.Confirm or Mode.Ask) && !Bounds.Contains(Cursor.Position);
        UiNative.SetExStyle(Handle, UiNative.WS_EX_TRANSPARENT, through);
    }

    void KeepOnTop() => UiNative.SetWindowPos(Handle, -1 /* HWND_TOPMOST */, 0, 0, 0, 0, 0x13 /* NOSIZE|NOMOVE|NOACTIVATE */);

    void TakeFocus()
    {
        var current = UiNative.GetForegroundWindow();
        if (current != Handle) _previous = current;
        UiNative.SetExStyle(Handle, UiNative.WS_EX_NOACTIVATE, false);
        if (_offscreen) return;
        if (!UiNative.SetForegroundWindow(Handle) || UiNative.GetForegroundWindow() != Handle)
        {
            // Windows refuses background processes unless they share the foreground thread's input queue.
            var other = UiNative.GetWindowThreadProcessId(current, out _);
            var mine = UiNative.GetCurrentThreadId();
            UiNative.AttachThreadInput(mine, other, true);
            UiNative.SetForegroundWindow(Handle);
            UiNative.AttachThreadInput(mine, other, false);
        }
        Activate();
    }

    /// <summary>Gives focus back to the app the owner was in, and waits until it really has it.</summary>
    void HandBack()
    {
        UiNative.SetExStyle(Handle, UiNative.WS_EX_NOACTIVATE, true);
        if (_offscreen || UiNative.GetForegroundWindow() != Handle || _previous == 0 || !UiNative.IsWindow(_previous)) return;
        UiNative.SetForegroundWindow(_previous);
        for (var i = 0; i < 30 && UiNative.GetForegroundWindow() != _previous; i++) Thread.Sleep(5);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (_mode == Mode.Typing && !MenuOpen) CloseTyping(handBack: false);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (_hotKeys)
        {
            UiNative.UnregisterHotKey(Handle, HotKeyListen);
            UiNative.UnregisterHotKey(Handle, HotKeyStop);
        }
        CloseConfirm(false);
        CloseAsk(null);
        _micTimer.Stop();                  // quitting: nothing may open the microphone again
        _quitKey?.Dispose();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        _hooks?.Dispose();
        _hooks = null;                     // closing a dialog must not install them again
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hooks?.Dispose();
            _pulse.Dispose(); _replyTimer.Dispose(); _micTimer.Dispose(); _heardTimer.Dispose(); _dialogTimer.Dispose(); _menu.Dispose(); _permissions.Dispose(); _models.Dispose();
            DisposeFonts();
        }
        base.Dispose(disposing);
    }

    // ---- state ----

    void Ui(Action action)
    {
        if (IsDisposed) return;
        if (!InvokeRequired) { action(); return; }
        try { BeginInvoke(action); }
        catch (InvalidOperationException) { }   // closing
    }

    void SetState(UiState state, string status)
    {
        _state = state;
        _status = status;
        _pulse.Enabled = state != UiState.Idle;
        Invalidate();
    }

    public void SetBusy(bool busy) => Ui(() =>
    {
        _busy = busy;
        _heard = "";
        if (busy)
        {
            _reply = "";
            _sticky = false;
            _replyTimer.Stop();
            if (_mode == Mode.Bar) Place();
            KeepOnTop();
        }
        else ExpireReply();
        SetState(busy ? UiState.Thinking : UiState.Idle, busy ? "Thinking…" : "");
        UpdateGuards();
        Arrange();
    });

    public void Status(string text) => Ui(() =>
    {
        if (_heard.Length > 0 && !_busy) return;
        // The runner's own states; anything else is an action it is performing.
        var thinking = text.StartsWith("Thinking", StringComparison.Ordinal) || text.StartsWith("Looking", StringComparison.Ordinal)
            || text.StartsWith("Waiting", StringComparison.Ordinal);
        SetState(!_busy ? UiState.Idle : thinking ? UiState.Thinking : UiState.Acting, thinking ? text + "…" : text);
    });

    public void Say(string text) => Ui(() =>
    {
        _replyTimer.Stop();                // a brief notice must not take this answer away with it
        _reply = text.Trim();
        _sticky = false;
        KeepOnTop();
        if (!_busy) ExpireReply();
        Arrange();
    });

    public void Log(string line) => Logged?.Invoke(line);

    void ExpireReply()
    {
        _replyTimer.Stop();
        if (_reply.Length == 0 || _sticky) return;
        _replyTimer.Interval = Math.Min(15000, 4000 + _reply.Length * 50);
        _replyTimer.Start();
    }

    public void StopEverything() => Ui(() =>
    {
        StopRequested?.Invoke();
        ClearHeard();
        CloseTyping(handBack: true);
        CloseConfirm(false);
        CloseAsk(null);
        _reply = _busy ? "Stopped." : "";
        _sticky = false;
        ExpireReply();
        Arrange();
    });

    // ---- typing ----

    public void OpenTyping(string text = "") => Ui(() =>
    {
        if (_mode == Mode.Ask) { TakeFocus(); _box.Focus(); return; }
        if (_mode == Mode.Confirm) return;
        ClearHeard();
        // The agent's keystrokes would land in this box, so opening it interrupts the task.
        if (_busy && Guiding?.Invoke() != true) StopRequested?.Invoke();
        if (_mode == Mode.Bar) Place();
        _mode = Mode.Typing;
        if (!_sticky) _reply = "";
        _box.PlaceholderText = "Type a command…";
        _box.Text = text;
        _box.Visible = true;
        Arrange();
        TakeFocus();
        _box.Focus();
        _box.SelectionStart = _box.TextLength;
    });

    void CloseTyping(bool handBack)
    {
        if (_mode != Mode.Typing) return;
        _mode = Mode.Bar;
        _ignoreBefore = Environment.TickCount64;   // talk begun while the owner was typing
        _box.Visible = false;
        _box.Clear();
        _box.HardwareOnly = false;
        if (handBack) HandBack();
        else UiNative.SetExStyle(Handle, UiNative.WS_EX_NOACTIVATE, true);
        Arrange();
    }

    void OnBoxKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode is not (Keys.Enter or Keys.Escape)) return;
        e.SuppressKeyPress = true;
        var text = _box.Text.Trim();
        if (_mode == Mode.Ask)
        {
            if (e.KeyCode == Keys.Escape) CloseAsk(null);
            else if (text.Length > 0 && Environment.TickCount64 - _dialogShownAt >= ClickGuardMs) CloseAsk(text);
            return;
        }
        var real = InputOrigin.CurrentMessageIsHardware();
        CloseTyping(handBack: true);
        if (e.KeyCode != Keys.Enter || text.Length == 0) return;
        if (!real && Autonomy.Goal(text) != null) Say("Only your own keyboard can start a long task.");
        else if (!real && RequestLoop.IsClearContext(text)) Say("Only your own keyboard can clear the context.");
        else Submitted?.Invoke(text);
    }

    // ---- confirm and ask ----

    public Task<bool> ConfirmAsync(string what, CancellationToken ct)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ct.IsCancellationRequested || IsDisposed) return Task.FromResult(false);
        Ui(() =>
        {
            CloseConfirm(false);
            CloseAsk(null);
            CloseTyping(handBack: true);
            if (done.Task.IsCompleted) return;
            _confirm = done;
            OpenDialog(Mode.Confirm, what);
        });
        var registration = ct.Register(() => Ui(() => { if (_confirm == done) CloseConfirm(false); else done.TrySetResult(false); }));
        done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        return done.Task;
    }

    public Task<string?> AskAsync(string question, CancellationToken ct)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ct.IsCancellationRequested || IsDisposed) return Task.FromResult<string?>(null);
        Ui(() =>
        {
            CloseConfirm(false);
            CloseAsk(null);
            CloseTyping(handBack: true);
            if (done.Task.IsCompleted) return;
            _ask = done;
            _box.HardwareOnly = true;
            _box.PlaceholderText = "Your answer…";
            _box.Clear();
            _box.Visible = true;
            OpenDialog(Mode.Ask, question);
            TakeFocus();
            _box.Focus();
        });
        var registration = ct.Register(() => Ui(() => { if (_ask == done) CloseAsk(null); else done.TrySetResult(null); }));
        done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        return done.Task;
    }

    void OpenDialog(Mode mode, string prompt)
    {
        _mode = mode;
        _prompt = prompt.Trim();
        _reply = "";
        _dialogShownAt = Environment.TickCount64;
        _dialogTimer.Stop();
        _dialogTimer.Start();
        if (!_offscreen) { Visible = true; System.Media.SystemSounds.Asterisk.Play(); }
        KeepOnTop();
        Arrange();
        UpdateGuards();
    }

    void CloseConfirm(bool answer)
    {
        if (_confirm is not { } done) return;
        _confirm = null;
        CloseDialog();
        done.TrySetResult(answer);
    }

    void CloseAsk(string? answer)
    {
        if (_ask is not { } done) return;
        _ask = null;
        _box.Visible = false;
        _box.Clear();
        _box.HardwareOnly = false;
        CloseDialog();
        HandBack();                        // before the agent resumes
        done.TrySetResult(answer);
    }

    void CloseDialog()
    {
        _dialogTimer.Stop();
        _ignoreBefore = Environment.TickCount64;
        _mode = Mode.Bar;
        _prompt = "";
        Arrange();
        UpdateGuards();
    }

    /// <summary>Only a real click, made after the dialog had time to be seen, may answer it.</summary>
    bool MayAnswer() => Environment.TickCount64 - _dialogShownAt >= ClickGuardMs
        && InputOrigin.CurrentMessageIsHardware();

    /// <summary>The hotkey: turns the microphone on if it is off, else opens or closes the text box.</summary>
    void ListenOrType()
    {
        if (_mode == Mode.Typing) CloseTyping(handBack: true);
        else if (_muted && _listener is { Available: true }) ToggleMic();
        else OpenTyping(_heard);
    }

    // ---- menu ----

    void BuildMenu()
    {
        _menu.Renderer = new DarkRenderer { RoundedEdges = false };
        _menu.BackColor = Back;
        _menu.ForeColor = Ink;
        var name = NameItem();
        _menu.Items.Add(name);
        _menu.Items.Add(new ToolStripMenuItem("Permissions…", null, (_, _) => BeginInvoke(() => OpenUnder(_permissions, _expanded ? _shield : _gear))));
        // Later, so that handing focus back as the menu closes does not cover Notepad.
        _menu.Items.Add(new ToolStripMenuItem("Open memory file", null, (_, _) => BeginInvoke(() => MemoryFileWanted?.Invoke())));
        _menu.Items.Add(new ToolStripSeparator());
        _quitItem = new ToolStripMenuItem("Quit Swoop", null, (_, _) => QuitRequested?.Invoke());
        _menu.Items.Add(_quitItem);
        foreach (ToolStripItem item in _menu.Items) item.ForeColor = Ink;
        _menu.Opening += (_, _) => name.Checked = _settings.NeedSwoopFirst;

        _permissions.Renderer = new DarkRenderer { RoundedEdges = false };
        _permissions.BackColor = Back;
        _permissions.ForeColor = Ink;
        var levels = PermissionChoices.Select(c => new ToolStripMenuItem(c.Label, null, (_, _) => Choose(c.Level)) { Tag = c.Level, ForeColor = Ink }).ToArray();
        _permissions.Items.AddRange(levels);
        _permissions.Opening += (_, _) => { foreach (var item in levels) item.Checked = (PermissionLevel)item.Tag! == _settings.Permission; };

        BuildModelMenu();

        foreach (var menu in new[] { _menu, _permissions, _models })
        {
            menu.Opened += (_, _) =>
            {
                UiNative.ExcludeFromCapture(menu.Handle);
                _menuBounds = menu.Bounds;
                UpdateGuards();
            };
            menu.Closed += (_, _) =>
            {
                if (IsDisposed) return;
                if (_mode == Mode.Bar) HandBack();
                BeginInvoke(UpdateGuards);
            };
        }
    }

    /// <summary>Only the owner's own mouse or keyboard can change how much Swoop asks.</summary>
    void Choose(PermissionLevel level)
    {
        if (!InputOrigin.CurrentMessageIsHardware()) return;
        PermissionChosen?.Invoke(level);
        Invalidate();
        Say(level switch
        {
            PermissionLevel.EveryAction => "I will ask before every action.",
            PermissionLevel.Normal => "I will ask before risky actions.",
            PermissionLevel.AskLess => "I will only ask before deleting, paying, passwords or commands. Sending goes without asking.",
            PermissionLevel.ClaudeDecides => "Claude decides when to ask. My own safety check is off.",
            _ => "Never asking: I can delete, send or buy without checking with you.",
        });
    }

    /// <summary>The menu under a button of the bar: permissions or models.</summary>
    void OpenUnder(ContextMenuStrip menu, Rectangle button)
    {
        if (_mode == Mode.Confirm) return;
        CloseTyping(handBack: true);
        if (_mode == Mode.Bar && !_busy) TakeFocus();
        menu.Show(this, new Point(button.Left, button.Bottom + S(6)));
    }

    /// <summary>An icon by the clock, so Swoop can be quit even if the bar is out of sight.</summary>
    void ShowTrayIcon()
    {
        var menu = new ContextMenuStrip { Renderer = new DarkRenderer { RoundedEdges = false }, BackColor = Back, ForeColor = Ink };
        menu.Items.Add("Show Swoop", null, (_, _) => BeginInvoke(() => { Show(); Place(); KeepOnTop(); }));
        menu.Items.Add("Stop", null, (_, _) => StopEverything());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit Swoop", null, (_, _) => QuitRequested?.Invoke()) { ShortcutKeyDisplayString = _quitKeyName });
        foreach (ToolStripItem item in menu.Items) item.ForeColor = Ink;
        using var art = Painter.PointerImage(1.4f);
        using var square = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(square))
        {
            using var back = new SolidBrush(Painter.Accent);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(back, 0, 0, 31, 31);
            var tip = (int)(Painter.TipOffset * 1.4f);
            g.DrawImage(art, 7 - tip, 7 - tip, art.Width, art.Height);
        }
        _tray = new NotifyIcon { Icon = Icon.FromHandle(square.GetHicon()), Text = "Swoop", ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) => OpenTyping();
    }

    void ShowMenu(Point at)
    {
        if (_mode == Mode.Confirm || !InputOrigin.CurrentMessageIsHardware()) return;
        CloseTyping(handBack: true);
        // With focus the menu closes on an outside click. Mid-task the agent needs focus where it is.
        if (_mode == Mode.Bar && !_busy) TakeFocus();
        _menu.Show(this, at);
    }

    sealed class DarkRenderer() : ToolStripProfessionalRenderer(new DarkColors())
    {
        /// <summary>The stock check mark is black, which does not show on a dark menu.</summary>
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            var r = e.ImageRectangle;
            var saved = g.Save();
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var pen = new Pen(Ink, Math.Max(1.5f, r.Width / 9f)))
                g.DrawLines(pen, [new PointF(r.X + r.Width * .2f, r.Y + r.Height * .52f),
                    new PointF(r.X + r.Width * .42f, r.Y + r.Height * .73f), new PointF(r.X + r.Width * .8f, r.Y + r.Height * .3f)]);
            g.Restore(saved);
        }
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Back;
        public override Color ImageMarginGradientBegin => Back;
        public override Color ImageMarginGradientMiddle => Back;
        public override Color ImageMarginGradientEnd => Back;
        public override Color MenuBorder => Edge;
        public override Color MenuItemBorder => Field;
        public override Color MenuItemSelected => Field;
        public override Color SeparatorDark => Edge;
        public override Color CheckBackground => Field;
        public override Color CheckSelectedBackground => Field;
        public override Color CheckPressedBackground => Field;
    }
}
