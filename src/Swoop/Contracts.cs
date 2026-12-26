// Shared contracts. Every module builds against this file; change it only during integration.
// All screen coordinates everywhere are PHYSICAL pixels in virtual-desktop space (the process is per-monitor DPI aware).
using System.Drawing;

namespace Swoop;

public enum MouseButton { Left, Right, Middle }
public enum ScrollDirection { Up, Down, Left, Right }

/// <summary>A JPEG of one monitor. Bounds = the physical screen area it shows; ImageSize = the (downscaled) picture size.</summary>
public sealed record ScreenShot(byte[] Jpeg, Rectangle Bounds, Size ImageSize)
{
    public Point ToScreen(Point image) => new(
        Bounds.X + (int)Math.Round(image.X * (double)Bounds.Width / ImageSize.Width),
        Bounds.Y + (int)Math.Round(image.Y * (double)Bounds.Height / ImageSize.Height));

    public Point ToImage(Point screen) => new(
        (int)Math.Round((screen.X - Bounds.X) * (double)ImageSize.Width / Bounds.Width),
        (int)Math.Round((screen.Y - Bounds.Y) * (double)ImageSize.Height / Bounds.Height));
}

/// <summary>One accessibility element. Id is 1-based and only valid for the observation that produced it.</summary>
public sealed record UiElement(int Id, string Role, string Name, string? Value, Rectangle Bounds,
    bool Enabled = true, bool Focused = false, bool IsPassword = false)
{
    public Point Center => new(Bounds.X + Bounds.Width / 2, Bounds.Y + Bounds.Height / 2);
}

public sealed record WindowInfo(nint Handle, string Title, string ProcessName, bool IsForeground, bool IsMinimized);

public sealed record Observation(nint Window, string WindowTitle, string ProcessName, ScreenShot? Shot,
    IReadOnlyList<UiElement> Elements, IReadOnlyList<WindowInfo> Windows, TimeSpan Took)
{
    public UiElement? Element(int id) => Elements.FirstOrDefault(e => e.Id == id);
}

public interface IScreen
{
    /// <summary>Captures the monitor that holds <paramref name="window"/> (primary if 0), downscaled so the long edge is at most maxEdge.</summary>
    ScreenShot Capture(nint window, int maxEdge, int jpegQuality);
    Rectangle MonitorBounds(nint window);
    /// <summary>Returns as soon as the window's monitor stops changing. Never returns before min; gives up at max.</summary>
    Task WaitForStableAsync(nint window, TimeSpan min, TimeSpan max, CancellationToken ct);
}

public interface IUiTree
{
    /// <summary>On-screen, actionable or labelled elements of the window (and its popups/menus), numbered from 1, within a time budget.</summary>
    IReadOnlyList<UiElement> Read(nint window, Rectangle monitor, int maxElements, TimeSpan budget);
}

public interface IInput
{
    Point CursorPosition { get; }
    void Move(Point screen);
    void Click(Point screen, MouseButton button = MouseButton.Left, int count = 1);
    void Drag(Point from, Point to);
    void Scroll(Point at, ScrollDirection direction, int notches);
    /// <summary>Types Unicode text. '\n' presses Enter, '\t' presses Tab.</summary>
    void TypeText(string text, CancellationToken ct);
    /// <summary>A chord such as "ctrl+shift+t", "enter", "win+d", "alt+f4". Throws ArgumentException for unknown key names.</summary>
    void Key(string combo);
}

public interface IApps
{
    IReadOnlyList<WindowInfo> Windows();
    nint ForegroundWindow { get; }
    /// <summary>Focus a running app matching the name, else launch it from the Start menu. Never runs a command line.</summary>
    bool Open(string name, out string result);
    bool Focus(string titleOrApp, out string result);
}

public sealed record ObserveOptions(bool Screenshot = true, bool Elements = true);

public interface IObserver
{
    Observation Observe(ObserveOptions? options = null);
}

/// <param name="Model">A concrete model id for this turn; null leaves the process on the one it has.</param>
public sealed record UserTurn(string Text, byte[]? Jpeg, string? Model = null);

public sealed record TurnStats(TimeSpan FirstToken, TimeSpan Total, int InputTokens, int CacheReadTokens, int CacheWriteTokens, int OutputTokens);

public sealed record TurnResult(string Text, TurnStats Stats, bool Cancelled = false, string? Error = null, string? Model = null);

/// <summary>A conversation with Claude. The agent resets it after every turn, to keep each one small.</summary>
public interface IModel : IAsyncDisposable
{
    /// <summary>Start the process early so the first request does not pay the startup cost. Safe to call repeatedly.</summary>
    Task WarmAsync(CancellationToken ct = default);
    /// <summary>Sends one user turn. onLine is called for every complete line as it streams (and for the last partial line at the end).</summary>
    Task<TurnResult> SendAsync(UserTurn turn, Action<string> onLine, CancellationToken ct);
    /// <summary>Forget the conversation and pre-start a fresh process in the background.</summary>
    void Reset();
    /// <summary>Turns sent since the last Reset.</summary>
    int Turns { get; }
}

// ---- Actions the model (or the local fast path) can ask for. Text grammar is defined in Agent/Prompt.cs. ----

/// <summary>Either an element id or a point in screenshot-image pixels.</summary>
public readonly record struct Target(int? ElementId, Point? ImagePoint)
{
    public static Target Id(int id) => new(id, null);
    public static Target At(int x, int y) => new(null, new Point(x, y));
    public override string ToString() => ElementId is int i ? i.ToString() : ImagePoint is Point p ? $"{p.X},{p.Y}" : "?";
}

public abstract record AgentAction;
public sealed record ClickAction(Target Target, MouseButton Button = MouseButton.Left, int Count = 1) : AgentAction;
public sealed record HoverAction(Target Target) : AgentAction;
public sealed record DragAction(Target From, Target To) : AgentAction;
public sealed record ScrollAction(ScrollDirection Direction, int Notches = 3, Target? At = null) : AgentAction;
public sealed record TypeAction(string Text) : AgentAction;
public sealed record KeyAction(string Combo) : AgentAction;
public sealed record OpenAction(string App) : AgentAction;
public sealed record FocusAction(string Window) : AgentAction;
public sealed record WaitAction(int Milliseconds) : AgentAction;
public sealed record LookAction : AgentAction;
public sealed record SayAction(string Text) : AgentAction;
public sealed record ConfirmAction(string Reason) : AgentAction;
public sealed record AskAction(string Question) : AgentAction;
public sealed record DoneAction(string Answer) : AgentAction;
/// <summary>Mark something on the owner's screen. Radius is in screenshot pixels.</summary>
public sealed record DrawAction(ShapeKind Kind, IReadOnlyList<Target> Points, int? Radius = null, string? Text = null, string? Color = null) : AgentAction;
public sealed record EraseAction : AgentAction;
/// <summary>Something seen now that a later turn of the task needs.</summary>
public sealed record NoteAction(string Text) : AgentAction;
/// <summary>A lasting fact for the memory file; saved only when the owner's own words allow it.</summary>
public sealed record RememberAction(string Fact) : AgentAction;
/// <summary>Team mode: the planner gives the next steps to the quick helper model.</summary>
public sealed record HandoffAction(string Brief) : AgentAction;
/// <summary>Team mode: the quick helper gives the screen back, finished or stuck.</summary>
public sealed record HandBackAction(string Why) : AgentAction;

// ---- What Swoop shows on the screen: its pointer and its drawings. ----

public enum ShapeKind { Circle, Box, Highlight, Arrow, Line, Path, Text }

/// <summary>In screen pixels. Circle, Box and Highlight span two corners; Text starts at its one point.</summary>
public sealed record Shape(ShapeKind Kind, Point[] Points, Color Color, string? Text = null);

public interface IPainter : IDisposable
{
    bool HasDrawings { get; }
    /// <summary>Moves Swoop's own on-screen pointer to a point; returns when it arrives (well under half a second).</summary>
    Task GlideAsync(Point to, CancellationToken ct);
    /// <summary>A ripple where a click landed.</summary>
    void Pulse(Point at);
    void Draw(Shape shape);
    /// <summary>Removes all drawings before returning.</summary>
    void Erase();
    void HidePointer();
}

/// <summary>How often the owner wants to be asked before Swoop does something.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum PermissionLevel { EveryAction, Normal, AskLess, ClaudeDecides, Never }

public interface IAgentUi
{
    void Status(string text);
    /// <summary>Text meant for the user (narration or final answer).</summary>
    void Say(string text);
    void Log(string line);
    Task<bool> ConfirmAsync(string what, CancellationToken ct);
    /// <summary>Null when the user dismisses the question.</summary>
    Task<string?> AskAsync(string question, CancellationToken ct);
    /// <summary>What an Autonomy run ended with; the overlay keeps it up until dismissed or replaced.</summary>
    void Report(string text) => Say(text);
}

public sealed record TaskOutcome(bool Success, string Answer, int ModelTurns, int Actions, TimeSpan Elapsed, TimeSpan? FirstAction);

public interface IListener : IDisposable
{
    bool Available { get; }
    /// <summary>Why it is not available, when it is not.</summary>
    string? Problem { get; }
    bool Listening { get; }
    event Action<string>? Partial;
    event Action<string>? Final;
    void Start();
    void Stop();
}

public sealed class Settings
{
    /// <summary>A model id, or "auto" to choose per request.</summary>
    public string Model { get; set; } = "claude-sonnet-5-6";
    public string Effort { get; set; } = "medium";
    /// <summary>Path to claude.exe; empty = find it on PATH or in ~/.local/bin.</summary>
    public string ClaudePath { get; set; } = "";
    public int ImageMaxEdge { get; set; } = 1366;
    public int JpegQuality { get; set; } = 70;
    public int MaxElements { get; set; } = 120;
    public int ElementBudgetMs { get; set; } = 350;
    public int MaxSteps { get; set; } = 30;
    /// <summary>With Sonnet or Auto, longer work may be handed to Haiku to click and type; Sonnet checks it.</summary>
    public bool TeamMode { get; set; } = true;
    /// <summary>Autonomy runs have their own limits instead of MaxSteps.</summary>
    public int AutonomyMaxSteps { get; set; } = 150;
    public int AutonomyMaxMinutes { get; set; } = 60;
    /// <summary>An Autonomy run stops once any plan limit is this much used.</summary>
    public int AutonomyStopAtPercent { get; set; } = 99;
    public PermissionLevel Permission { get; set; } = PermissionLevel.Normal;
    public bool ConfirmEverything
    {
        get => Permission == PermissionLevel.EveryAction;
        set { if (value) Permission = PermissionLevel.EveryAction; else if (ConfirmEverything) Permission = PermissionLevel.Normal; }
    }
    /// <summary>Show Swoop's own pointer gliding to what it uses.</summary>
    public bool ShowPointer { get; set; } = true;
    public bool DryRun { get; set; } = false;
    public bool SaveShots { get; set; } = false;
    public string SpeechDir { get; set; } = Path.Combine(Agent.Memory.Folder, "vendor", "asr");
    /// <summary>Spoken commands are acted on only when they start with "Swoop". Stop words always are.</summary>
    public bool NeedSwoopFirst { get; set; }
    /// <summary>Open the microphone at launch. Off: it stays closed until the owner turns it on.</summary>
    public bool MicOnStart { get; set; }
    /// <summary>Read short final answers and questions out loud. "talk to me" and "stop talking" change it.</summary>
    public bool SpeakReplies { get; set; }

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "swoop.json");

    /// <summary>Keeps the permission choice for next time, leaving the rest of the file's settings as they are.</summary>
    public void SavePermission(string? path = null)
    {
        path ??= DefaultPath;
        System.Text.Json.Nodes.JsonObject json = [];
        if (File.Exists(path))
            json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path), null,
                new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
        foreach (var old in json.Select(p => p.Key).Where(k => k.Equals("Permission", StringComparison.OrdinalIgnoreCase)
                     || k.Equals("ConfirmEverything", StringComparison.OrdinalIgnoreCase)).ToList())
            json.Remove(old);
        json["Permission"] = Permission.ToString();
        File.WriteAllText(path, json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    public static Settings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path))
                return System.Text.Json.JsonSerializer.Deserialize<Settings>(File.ReadAllText(path),
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) ?? new();
        }
        catch (Exception e) { Console.Error.WriteLine($"swoop.json ignored: {e.Message}"); }
        return new();
    }
}
