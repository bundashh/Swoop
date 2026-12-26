using Swoop.Agent;

namespace Swoop.Ui;

// The model chip and its menu, the reasoning levels, and what light context saves.
public sealed partial class Overlay
{
    public static readonly (string Id, string Label)[] Models =
    {
        (ModelRouter.Auto, "Auto (picks per request)"),
        (ModelRouter.Sonnet, "Sonnet 5.6 (balanced, default)"),
        (ModelRouter.Haiku, "Haiku 5.5 (fastest, lightest)"),
        (ModelRouter.Opus, "Opus 5.6 (smartest, heaviest)"),
    };

    /// <summary>The CLI's --effort values, as the selector names them.</summary>
    public static readonly (string Id, string Label)[] Efforts =
    {
        ("low", "Low"), ("medium", "Medium"), ("high", "High"), ("xhigh", "Extra high"), ("max", "Max"),
    };

    public const string EffortHint = "Higher is slower and uses more.";

    public event Action<string>? ModelChosen;
    public event Action<bool>? TeamChosen;
    public event Action<string>? EffortChosen;
    public event Action? MemoryFileWanted;

    readonly ContextMenuStrip _models = new();
    string? _thinking;                 // the model of the latest turn, until the owner picks another
    SavingsReport? _savings;

    public Rectangle ModelChip => _chip;
    public ContextMenuStrip BarMenu => _menu;
    public ContextMenuStrip ModelMenu => _models;

    public static string ShortName(string id) =>
        id.Contains("haiku", StringComparison.OrdinalIgnoreCase) ? "Haiku"
        : id.Contains("sonnet", StringComparison.OrdinalIgnoreCase) ? "Sonnet"
        : id.Contains("opus", StringComparison.OrdinalIgnoreCase) ? "Opus"
        : id.Equals(ModelRouter.Auto, StringComparison.OrdinalIgnoreCase) || id.Length == 0 ? "Auto" : id;

    bool IsAuto => _settings.Model.Equals(ModelRouter.Auto, StringComparison.OrdinalIgnoreCase);

    /// <summary>"Sonnet", or "Auto · Haiku" once a turn has been routed.</summary>
    public string ChipText => !IsAuto ? ShortName(_thinking ?? ModelRouter.Concrete(_settings.Model))
        : _thinking is null ? "Auto" : "Auto · " + ShortName(_thinking);

    /// <summary>The reasoning level Swoop asks Claude for; it is the same for every model.</summary>
    public string EffortText => _settings.Effort.Trim().ToLowerInvariant() switch
    {
        "" => "default",
        "xhigh" => "extra high",
        var level => level,
    } + " reasoning";

    /// <summary>Only the owner's own mouse or keyboard can change the reasoning level.</summary>
    void ChooseEffort(string level)
    {
        if (!InputOrigin.CurrentMessageIsHardware()) return;
        _effortOpen = false;
        if (!level.Equals(_settings.Effort, StringComparison.OrdinalIgnoreCase)) EffortChosen?.Invoke(level);
        Arrange();
    }

    /// <summary>The model a turn is about to use.</summary>
    public void ShowModel(string id) => Ui(() =>
    {
        _thinking = id;
        Invalidate();
    });

    public void ShowSavings(SavingsReport report) => Ui(() =>
    {
        _savings = report;
        Arrange();                         // an open usage panel may gain a line
    });

    /// <summary>Swoop's own token use, read when drawn so that "today" rolls over by itself.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<TokenReport>? TokenUse { get; set; }
    public void RefreshTokens() => Ui(Invalidate);

    /// <summary>The usage panel's token lines; the plan percentages above them are the whole account's.</summary>
    public static string[] TokenLines(TokenReport r) =>
    [
        "Tokens used by Swoop itself (not the whole account)",
        $"This session: {r.Session}",
        $"Today: {r.Today}",
        $"Total: {TokenCount.Short(r.All.Total)} tokens",
        $"   {r.All}",
    ];

    /// <summary>The usage panel's line on what light context saves.</summary>
    public static string SavingsLine(SavingsReport s) =>
        s.Turns == 0 ? "Light context: nothing measured yet"
        : s.TokenPercent <= 0 ? $"Light context: no saving yet, {s.Turns} turns (estimate)"
        : $"Saved ~{s.TokenPercent}% input tokens, ~{Math.Max(0, s.CostPercent)}% by price (estimate)";

    void BuildModelMenu()
    {
        _models.Renderer = new DarkRenderer { RoundedEdges = false };
        _models.BackColor = Back;
        _models.ForeColor = Ink;
        var items = ModelItems();
        _models.Items.AddRange(items);
        var team = new ToolStripMenuItem("Team mode: Haiku clicks, Sonnet checks (Sonnet or Auto)", null, (_, _) => ToggleTeam()) { ForeColor = Ink };
        _models.Items.Add(new ToolStripSeparator());
        _models.Items.Add(team);
        _models.Opening += (_, _) =>
        {
            Check(items);
            team.Checked = _settings.TeamMode;
        };
    }

    /// <summary>Only the owner's own mouse or keyboard can switch team mode.</summary>
    void ToggleTeam()
    {
        if (!InputOrigin.CurrentMessageIsHardware()) return;
        TeamChosen?.Invoke(!_settings.TeamMode);
    }

    ToolStripMenuItem[] ModelItems() =>
        Models.Select(m => new ToolStripMenuItem(m.Label, null, (_, _) => ChooseModel(m.Id)) { Tag = m.Id, ForeColor = Ink }).ToArray();

    void Check(ToolStripMenuItem[] items)
    {
        foreach (var item in items) item.Checked = ((string)item.Tag!).Equals(_settings.Model, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Only the owner's own mouse or keyboard can change the model.</summary>
    void ChooseModel(string id)
    {
        if (!InputOrigin.CurrentMessageIsHardware() || id.Equals(_settings.Model, StringComparison.OrdinalIgnoreCase)) return;
        _thinking = null;
        ModelChosen?.Invoke(id);
        Invalidate();
    }
}
