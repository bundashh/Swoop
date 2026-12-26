using System.Drawing.Drawing2D;
using Swoop.Agent;

namespace Swoop.Ui;

// Layout, painting, mouse. Everything is drawn here (no child buttons), so there is nothing for UI Automation to invoke.
public sealed partial class Overlay
{
    static readonly Color Back = Color.FromArgb(22, 23, 27), Field = Color.FromArgb(38, 40, 47), Edge = Color.FromArgb(56, 58, 68),
        Ink = Color.FromArgb(226, 227, 232), Muted = Color.FromArgb(139, 143, 154), Accent = Color.FromArgb(104, 142, 204),
        Red = Color.FromArgb(214, 98, 110), Amber = Color.FromArgb(208, 168, 98), Live = Color.FromArgb(166, 68, 80);

    // The gear and the usage ring each open a panel under the bar; only the text box makes it wider.
    const int SlimWidth = 400, TypingWidth = 540, BarHeight = 44, PanelHeight = 44, UsageLine = 18;
    const TextFormatFlags Line = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
    const TextFormatFlags Wrap = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

    enum Hit { None, Text, Mic, Broom, Settings, Ring, Permissions, Model, Effort, Level, Report, Close, No, Yes }

    float _scale;
    Font _font = null!, _bold = null!, _small = null!, _tiny = null!, _icons = null!;
    Rectangle _dot, _text, _chip, _shield, _info, _gear, _broom, _mic, _close, _body, _bodyText, _field, _no, _yes, _ring, _effort, _hint;
    readonly Rectangle[] _levels = new Rectangle[Efforts.Length];
    int _hoverLevel = -1, _pressedLevel = -1;
    Hit _hover, _pressed;
    Point _grab;
    bool _dragging;
    PointF? _spot;                          // where the owner dragged it, as a fraction of the monitor's work area

    // What is open under the bar. None of it is saved, so every launch starts collapsed.
    bool _expanded, _effortOpen, _usageOpen;   // settings; the reasoning selector inside them; or the usage numbers

    int S(float v) => (int)Math.Round(v * _scale);
    int BarWidth => _mode == Mode.Typing ? TypingWidth : SlimWidth;

    public bool Expanded => _expanded;
    public Rectangle SettingsButton => _gear;
    public Rectangle PermissionsButton => _shield;
    public Rectangle ClearButton => _broom;
    public Rectangle UsageRing => _ring;
    public Rectangle UsagePanel => _info;
    public bool UsageOpen => _usageOpen;
    public Rectangle EffortChip => _effort;
    /// <summary>The five reasoning levels of the open selector; empty while it is closed.</summary>
    public IReadOnlyList<Rectangle> EffortLevels => _levels;

    void ToggleSettings()
    {
        _expanded = !_expanded;
        _effortOpen = _usageOpen = false;
        Arrange();
    }

    void ToggleUsage()
    {
        _usageOpen = !_usageOpen;
        _expanded = _effortOpen = false;
        if (_usageOpen) UsageWanted?.Invoke();
        Arrange();
    }

    internal void ToggleEffort()
    {
        if (!_expanded) return;
        _effortOpen = !_effortOpen;
        Arrange();
    }

    void SetScale(float scale)
    {
        if (scale == _scale) return;
        _scale = scale;
        DisposeFonts();
        _font = new Font("Segoe UI", S(14), GraphicsUnit.Pixel);
        _small = new Font("Segoe UI", S(11), GraphicsUnit.Pixel);
        _tiny = new Font("Segoe UI", S(10), GraphicsUnit.Pixel);
        _bold = new Font("Segoe UI Semibold", S(14), GraphicsUnit.Pixel);
        _icons = new Font("Segoe Fluent Icons", S(16), GraphicsUnit.Pixel);
        if (_icons.Name != "Segoe Fluent Icons") { _icons.Dispose(); _icons = new Font("Segoe MDL2 Assets", S(16), GraphicsUnit.Pixel); }
        _box.Font = _font;
    }

    void DisposeFonts()
    {
        _font?.Dispose();
        _bold?.Dispose();
        _small?.Dispose();
        _tiny?.Dispose();
        _icons?.Dispose();
    }

    /// <summary>Moves the pill to the monitor the owner is working on.</summary>
    public void Place()
    {
        if (_offscreen)
        {
            Arrange();
            Location = new Point(-32000, -32000);
            return;
        }
        var foreground = UiNative.GetForegroundWindow();
        var screen = foreground != 0 && foreground != Handle ? Screen.FromHandle(foreground) : Screen.FromPoint(Cursor.Position);
        var area = screen.WorkingArea;
        var monitor = UiNative.MonitorFromPoint(new Point(area.X + area.Width / 2, area.Y + area.Height / 2), 2);
        if (UiNative.GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0) SetScale(dpi / 96f);
        var width = S(BarWidth);
        var x = _spot is { } s ? area.X + (int)(s.X * area.Width) - width / 2 : area.X + (area.Width - width) / 2;
        var y = _spot is { } t ? area.Y + (int)(t.Y * area.Height) : area.Y + S(10);
        x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - width));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - S(BarHeight)));
        Location = new Point(x, y);
        Arrange();
        Location = new Point(x, y);        // a DPI change during the first move may have nudged it
    }

    void Arrange()
    {
        if (_font == null) return;
        int width = S(BarWidth), bar = S(BarHeight), pad = S(16), button = S(32), top = (bar - button) / 2;
        _close = new Rectangle(width - S(7) - button, top, button, button);
        _mic = new Rectangle(_close.X - S(11) - button, top, button, button);    // apart from the X, past the divider
        _gear = new Rectangle(_mic.X - S(2) - button, top, button, button);
        _broom = new Rectangle(_gear.X - S(2) - button, top, button, button);
        _ring = new Rectangle(_broom.X - S(2) - S(28), (bar - S(28)) / 2, S(28), S(28));
        _shield = _chip = _effort = _hint = _info = Rectangle.Empty;
        Array.Clear(_levels);
        var below = bar;                       // where dialogs and replies start
        if (_expanded)
        {
            _chip = new Rectangle(S(12), bar + S(6), S(112), S(32));
            _effort = new Rectangle(_chip.Right + S(6), _chip.Y, S(150), S(32));
            _shield = new Rectangle(_effort.Right + S(6), _chip.Y, button, button);
            below += S(PanelHeight);
            if (_effortOpen)
            {
                int left = S(12), span = width - 2 * left;
                for (var i = 0; i < _levels.Length; i++)
                {
                    var x = left + span * i / _levels.Length;
                    _levels[i] = new Rectangle(x, below, left + span * (i + 1) / _levels.Length - x, S(30));
                }
                _hint = new Rectangle(pad, below + S(34), width - 2 * pad, S(18));
                below = _hint.Bottom + S(8);
            }
        }
        else if (_usageOpen)
        {
            _info = new Rectangle(pad, bar + S(4), width - 2 * pad, PanelLines.Length * S(UsageLine));
            below = _info.Bottom + S(10);
        }
        _dot = new Rectangle(S(12), bar / 2 - S(10), S(20), S(20));
        _text = new Rectangle(S(38), 0, _ring.X - S(44), bar);
        _field = Rectangle.Empty;
        _body = _bodyText = _no = _yes = Rectangle.Empty;
        var height = below;
        var inner = width - 2 * pad;

        if (_mode == Mode.Typing) _field = new Rectangle(_text.X - S(6), S(7), _text.Width + S(6), bar - S(14));
        else if (_mode == Mode.Confirm)
        {
            // Taller than other dialogs: nothing the owner approves may be cut off.
            _bodyText = new Rectangle(pad, below + S(4), inner, TextHeight(_prompt, inner, 24));
            var y = _bodyText.Bottom + S(14);
            _yes = new Rectangle(width - pad - S(108), y, S(108), S(34));
            _no = new Rectangle(_yes.X - S(10) - S(108), y, S(108), S(34));
            height = y + S(34) + S(14);
        }
        else if (_mode == Mode.Ask)
        {
            _bodyText = new Rectangle(pad, below + S(4), inner, TextHeight(_prompt, inner, 12));
            _field = new Rectangle(pad, _bodyText.Bottom + S(10), inner, S(32));
            height = _field.Bottom + S(14);
        }
        else if (_reply.Length > 0)
        {
            _bodyText = new Rectangle(pad, below + S(4), inner, TextHeight(_reply, inner, _sticky ? 24 : 9));
            height = _bodyText.Bottom + S(14);
        }
        if (height > below) _body = new Rectangle(0, below, width, height - below);

        if (!_field.IsEmpty)
        {
            var h = _box.PreferredHeight + S(3);    // room for descenders
            _box.SetBounds(_field.X + S(10), _field.Y + (_field.Height - h) / 2 + 1, _field.Width - S(20), h);
        }
        if (Region != null && Width != width)   // stay centred where it was
        {
            var x = Left + (Width - width) / 2;
            if (!_offscreen)
            {
                var area = Screen.FromControl(this).WorkingArea;
                x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - width));
            }
            Location = new Point(x, Top);
        }
        if (Size != new Size(width, height) || Region == null)
        {
            Size = new Size(width, height);
            using var path = Rounded(new Rectangle(0, 0, width, height), height == bar ? bar / 2 : S(20));
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
        }
        Invalidate();
    }

    int TextHeight(string text, int width, int maxLines)
    {
        var line = TextRenderer.MeasureText("Ag", _font, Size.Empty, TextFormatFlags.NoPadding).Height;
        var full = TextRenderer.MeasureText(text, _font, new Size(width, int.MaxValue), Wrap & ~TextFormatFlags.EndEllipsis).Height;
        return Math.Clamp(full, line, line * maxLines);
    }

    static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var d = Math.Max(2, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    static void Fill(Graphics g, Rectangle r, int radius, Color color)
    {
        using var path = Rounded(r, radius);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Back);
        using (var path = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height == S(BarHeight) ? S(BarHeight) / 2 : S(20)))
        using (var pen = new Pen(Edge))
            g.DrawPath(pen, path);

        var color = _mode is Mode.Confirm or Mode.Ask ? Amber : _state switch
        {
            UiState.Listening => Red,
            UiState.Thinking => Amber,
            UiState.Acting => Accent,
            _ => Muted,
        };
        var beat = _state == UiState.Idle ? 0f : (float)(0.5 + 0.5 * Math.Sin(Environment.TickCount64 / 160.0));
        var centre = new PointF(_dot.X + _dot.Width / 2f, _dot.Y + _dot.Height / 2f);
        if (beat > 0)
        {
            var halo = S(5) + beat * S(4);
            using var glow = new SolidBrush(Color.FromArgb(55, color));
            g.FillEllipse(glow, centre.X - halo, centre.Y - halo, halo * 2, halo * 2);
        }
        using (var brush = new SolidBrush(color)) g.FillEllipse(brush, centre.X - S(4), centre.Y - S(4), S(8), S(8));

        var tip = _mode == Mode.Typing ? null : _hover switch
        {
            Hit.Close => _quitKeyName is null ? "Quit Swoop" : $"Quit  ·  {_quitKeyName}",
            Hit.Settings when _mode == Mode.Bar => "Settings",
            Hit.Ring when _mode == Mode.Bar => _usageOpen ? "Hide usage" : "Show usage",
            Hit.Broom when _mode == Mode.Bar => "Clear context",
            Hit.Permissions when _mode == Mode.Bar => "How often Swoop asks",
            Hit.Mic when _mode == Mode.Bar => _muted ? "Turn microphone on" : "Mute",
            // With the microphone off the hotkey turns it on first, so it is not offered as the way to type.
            Hit.Text when _mode == Mode.Bar && _status.Length == 0 && _autonomy is null => _listenKey.StartsWith("Ctrl", StringComparison.Ordinal)
                && !(_muted && _listener is { Available: true }) ? $"Type  ·  {_listenKey}" : "Click to type",
            _ => null,
        };
        if (tip != null) TextRenderer.DrawText(g, tip, _bold, _text, Ink, Line);
        else if (_mode != Mode.Typing)
        {
            var (text, ink) = _mode switch
            {
                Mode.Confirm => ("Allow this action?", Ink),
                Mode.Ask => ("Swoop has a question", Ink),
                _ when _autonomy is { } run => (WorkingLine(run), Ink),
                _ when _status.Length > 0 => (_status.ReplaceLineEndings(" "), Ink),
                _ => (Title, Muted),
            };
            // Keep the newest words of a long transcript visible.
            var flags = _state == UiState.Listening && TextRenderer.MeasureText(text, _font).Width > _text.Width
                ? Line & ~TextFormatFlags.EndEllipsis | TextFormatFlags.Right : Line;
            TextRenderer.DrawText(g, text, _mode is Mode.Confirm or Mode.Ask ? _bold : _font, _text, ink, flags);
        }
        DrawRing(g);

        if (_expanded) DrawSettings(g);
        else if (_usageOpen) DrawUsage(g);
        // Hidden away, "never ask" still shows on the button that opens the settings.
        if (_expanded) Fill(g, _gear, _gear.Height / 2, Field);
        DrawButton(g, _gear, Hit.Settings, "\uE713", _expanded ? Ink : _settings.Permission == PermissionLevel.Never ? Red : Muted);
        DrawButton(g, _broom, Hit.Broom, "\uEA99", _hover == Hit.Broom ? Ink : Muted);
        DrawMic(g);
        using (var divider = new Pen(Edge)) g.DrawLine(divider, _close.X - S(6), S(12), _close.X - S(6), S(BarHeight) - S(12));
        // A plain cross, on a red disc under the pointer.
        var disc = _close;
        disc.Inflate(-S(3), -S(3));
        if (_hover == Hit.Close)
        {
            using var brush = new SolidBrush(Live);
            g.FillEllipse(brush, disc);
        }
        using (var cross = new Pen(_hover == Hit.Close ? Color.White : Muted, S(2)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            float cx = disc.X + disc.Width / 2f, cy = disc.Y + disc.Height / 2f, arm = S(5);
            g.DrawLine(cross, cx - arm, cy - arm, cx + arm, cy + arm);
            g.DrawLine(cross, cx + arm, cy - arm, cx - arm, cy + arm);
        }

        if (!_field.IsEmpty) Fill(g, _field, S(9), Field);
        if (!_bodyText.IsEmpty)
            TextRenderer.DrawText(g, _mode is Mode.Confirm or Mode.Ask ? _prompt : _reply, _font, _bodyText, Ink, Wrap);
        if (_mode == Mode.Confirm)
        {
            // "No" is the default, so it gets the strong treatment.
            DrawChoice(g, _no, "No", Accent, _hover == Hit.No);
            DrawChoice(g, _yes, "Yes, allow", Field, _hover == Hit.Yes);
        }
    }

    /// <summary>The one line of an idle bar.</summary>
    string Title => "Swoop" + (_settings.DryRun ? " (dry run)" : "")
        + (_muted ? "  ·  mic off" : MicLive && _settings.NeedSwoopFirst ? "  ·  say “Swoop …”" : "");

    static string WorkingLine(AutonomyState run, TimeSpan past) =>
        $"Working  ·  {(run.Step == 0 ? "starting" : $"step {run.Step}")}  ·  {(int)past.TotalMinutes}:{past.Seconds:00}";

    string WorkingLine(AutonomyState run) => WorkingLine(run, TimeSpan.FromMilliseconds(Environment.TickCount64 - _autonomySince));

    /// <summary>What the open usage panel says: the account's plan limits, what light context saves, then Swoop's own tokens.</summary>
    public (string Text, Color Color)[] PanelLines
    {
        get
        {
            if (!_usageOpen) return [];
            var now = DateTimeOffset.Now;
            var lines = (_usage?.Windows ?? [])
                .Select(w => (Claude.UsageSnapshot.Describe(w, now).Replace(" limit:", ":"), w.Percent >= 75 ? UsageColor(w.Percent) : Ink)).ToList();
            if (lines.Count == 0) lines.Add(("Plan usage not read yet", Muted));
            if (_savings is { } saved) lines.Add((SavingsLine(saved), Muted));
            if (TokenUse is { } use) lines.AddRange(TokenLines(use()).Select(t => (t, Muted)));
            return [.. lines];
        }
    }

    /// <summary>Every line of the panel is shown whole.</summary>
    public bool PanelFits => PanelLines.All(l => TextRenderer.MeasureText(l.Text, _small).Width <= _info.Width);

    /// <summary>A filled disc whenever the microphone is open; struck through in red while it is off.</summary>
    void DrawMic(Graphics g)
    {
        if (MicLive)
        {
            var disc = _mic;
            disc.Inflate(-S(3), -S(3));
            using var live = new SolidBrush(Live);
            g.FillEllipse(live, disc);
        }
        else if (_hover == Hit.Mic) Fill(g, _mic, _mic.Height / 2, Field);
        TextRenderer.DrawText(g, "\uE720", _icons, _mic, MicLive ? Color.White : Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        if (!_muted) return;
        using var slash = new Pen(Live, S(2)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(slash, _mic.X + S(9), _mic.Bottom - S(9), _mic.Right - S(9), _mic.Y + S(9));
    }

    void DrawSettings(Graphics g)
    {
        const TextFormatFlags centred = Line | TextFormatFlags.HorizontalCenter;
        Fill(g, _chip, S(12), _hover == Hit.Model ? Edge : Field);
        TextRenderer.DrawText(g, ChipText, _small, _chip, Ink, centred);
        Fill(g, _effort, S(12), _effortOpen || _hover == Hit.Effort ? Edge : Field);
        TextRenderer.DrawText(g, EffortText, _small, _effort, Ink, centred);
        DrawButton(g, _shield, Hit.Permissions, "\uEA18", _settings.Permission == PermissionLevel.Never ? Red : Muted);
        if (!_effortOpen) return;
        Fill(g, Rectangle.Union(_levels[0], _levels[^1]), S(10), Field);
        for (var i = 0; i < _levels.Length; i++)
        {
            var chosen = Efforts[i].Id.Equals(_settings.Effort.Trim(), StringComparison.OrdinalIgnoreCase);
            var part = _levels[i];
            part.Inflate(-S(2), -S(2));
            if (chosen || i == _hoverLevel) Fill(g, part, S(8), chosen ? Accent : Edge);
            TextRenderer.DrawText(g, Efforts[i].Label, _small, _levels[i], chosen ? Color.White : Ink, centred);
        }
        TextRenderer.DrawText(g, EffortHint, _small, _hint, Muted, centred);
    }

    void DrawUsage(Graphics g)
    {
        var row = _info.Y;
        foreach (var (text, color) in PanelLines)
        {
            TextRenderer.DrawText(g, text, _small, new Rectangle(_info.X, row, _info.Width, S(UsageLine)), color, Line);
            row += S(UsageLine);
        }
    }

    static Color UsageColor(double percent) => percent >= 90 ? Red : percent >= 75 ? Amber : Muted;

    /// <summary>The ring's colour: that of the limit closest to running out.</summary>
    public Color RingColor => _usage?.Tightest?.Percent is not { } used || used < 75 ? Accent : UsageColor(used);

    /// <summary>A small ring, as full as the limit closest to running out. The numbers wait for a click.</summary>
    void DrawRing(Graphics g)
    {
        if (_usageOpen || _hover == Hit.Ring) Fill(g, _ring, _ring.Height / 2, Field);
        var circle = new RectangleF(_ring.X + _ring.Width / 2f - 7 * _scale, _ring.Y + _ring.Height / 2f - 7 * _scale, 14 * _scale, 14 * _scale);
        using var track = new Pen(Edge, 2.5f * _scale);
        g.DrawEllipse(track, circle);
        if (_usage?.Tightest is not { Percent: > 0 } limit) return;
        using var used = new Pen(RingColor, 2.5f * _scale);      // flat ends: round ones would close a nearly full ring
        g.DrawArc(used, circle, -90, (float)(3.6 * Math.Min(limit.Percent, 100)));
    }

    void DrawButton(Graphics g, Rectangle r, Hit hit, string glyph, Color color)
    {
        if (_hover == hit) Fill(g, r, r.Height / 2, Field);
        TextRenderer.DrawText(g, glyph, _icons, r, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    void DrawChoice(Graphics g, Rectangle r, string label, Color fill, bool hover)
    {
        Fill(g, r, S(9), hover ? ControlPaint.Light(fill, 0.25f) : fill);
        TextRenderer.DrawText(g, label, _bold, r, Color.White, fill, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    Hit HitTest(Point p)
    {
        if (_close.Contains(p)) return Hit.Close;
        if (_gear.Contains(p)) return Hit.Settings;
        if (_broom.Contains(p)) return Hit.Broom;
        if (_ring.Contains(p)) return Hit.Ring;
        if (_shield.Contains(p)) return Hit.Permissions;
        if (_chip.Contains(p)) return Hit.Model;
        if (_effort.Contains(p)) return Hit.Effort;
        if (LevelAt(p) >= 0) return Hit.Level;
        if (_sticky && _body.Contains(p)) return Hit.Report;
        if (_mic.Contains(p)) return Hit.Mic;
        if (_no.Contains(p)) return Hit.No;
        if (_yes.Contains(p)) return Hit.Yes;
        return _text.Contains(p) ? Hit.Text : Hit.None;
    }

    int LevelAt(Point p) => Array.FindIndex(_levels, r => r.Contains(p));

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _pressed = HitTest(e.Location);
        _pressedLevel = LevelAt(e.Location);
        _grab = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (e.Button == MouseButtons.Left && _pressed is Hit.None or Hit.Text)
        {
            var dx = e.X - _grab.X;
            var dy = e.Y - _grab.Y;
            if (_dragging || Math.Abs(dx) + Math.Abs(dy) > S(5))
            {
                _dragging = true;
                Location = new Point(Left + dx, Top + dy);
            }
            return;
        }
        var hit = HitTest(e.Location);
        Cursor = hit is Hit.None or Hit.Text ? Cursors.Default : Cursors.Hand;
        var level = LevelAt(e.Location);
        if (hit == _hover && level == _hoverLevel) return;
        (_hover, _hoverLevel) = (hit, level);
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        (_hover, _hoverLevel) = (Hit.None, -1);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right) { ShowMenu(e.Location); return; }
        if (e.Button != MouseButtons.Left) return;
        var hit = HitTest(e.Location);
        var pressed = _pressed;
        _pressed = Hit.None;
        if (_dragging)
        {
            _dragging = false;
            var area = Screen.FromControl(this).WorkingArea;
            _spot = new PointF((Left + Width / 2f - area.X) / area.Width, (Top - area.Y) / (float)area.Height);
            var monitor = UiNative.MonitorFromPoint(new Point(Left + Width / 2, Top + S(BarHeight) / 2), 2);
            if (UiNative.GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0) SetScale(dpi / 96f);
            Arrange();
            return;
        }
        if (hit != pressed) return;
        switch (hit)
        {
            case Hit.Close: QuitRequested?.Invoke(); break;
            case Hit.Settings: ToggleSettings(); break;
            case Hit.Broom when InputOrigin.CurrentMessageIsHardware(): NewConversationRequested?.Invoke(); break;
            case Hit.Permissions when InputOrigin.CurrentMessageIsHardware(): OpenUnder(_permissions, _shield); break;
            case Hit.Model when InputOrigin.CurrentMessageIsHardware(): OpenUnder(_models, _chip); break;
            case Hit.Effort when InputOrigin.CurrentMessageIsHardware(): ToggleEffort(); break;
            case Hit.Level when LevelAt(e.Location) == _pressedLevel: ChooseEffort(Efforts[_pressedLevel].Id); break;
            case Hit.Ring: ToggleUsage(); break;
            case Hit.Report: (_reply, _sticky) = ("", false); Arrange(); break;
            case Hit.Mic: ToggleMic(); break;
            case Hit.Text when _mode == Mode.Bar: OpenTyping(); break;
            case Hit.No when _mode == Mode.Confirm: CloseConfirm(false); break;
            case Hit.Yes when _mode == Mode.Confirm && MayAnswer(): CloseConfirm(true); break;
        }
    }
}
