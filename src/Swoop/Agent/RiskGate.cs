using System.Drawing;
using System.Text.RegularExpressions;
using Swoop.Desktop;

namespace Swoop.Agent;

/// <summary>Decides which actions need the owner's yes. Returns a short reason, or null to go ahead.</summary>
public static class RiskGate
{
    const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    const string Password = "This is a password field; Swoop should not type passwords.";
    const string Terminal = "This goes into a terminal, where it can run commands.";
    const string RunBox = "This goes into the Run box, which can start any command.";
    const string ShellCommand = "Enter here would run a command.";

    // What a control's label commits to. Checked in order.
    static readonly (Regex Label, string Effect)[] Rules =
    [
        (new(@"\bsend\b", Opt), "sends something"),
        (new(@"\bsubmit\b", Opt), "submits something"),
        (new(@"^post\b(?![\s\-]*(?:it\b|options|settings|details|history|office))|\band post\b", Opt), "posts something publicly"),
        (new(@"\bpublish\b", Opt), "publishes something"),
        (new(@"\bdelete\b|\bremove\b(?!\s+(?:filters?|format|highlight))|\bmove to (?:the )?(?:trash|bin|recycle bin)\b|\bclear (?:all )?(?:browsing data|history|data)\b", Opt), "deletes something"),
        (new(@"\bempty (?:the )?(?:recycle|trash|bin|folder|junk|spam|deleted)", Opt), "empties it for good"),
        (new(@"\bdiscard\b|\bdon['’]t save\b", Opt), "throws away unsaved work"),
        (new(@"^format(?:\.\.\.|…)$|\bformat (?:disk|drive|volume|usb|sd)\b|\berase (?:disk|drive|all|everything)\b|\bfactory reset\b|\breset this pc\b", Opt), "erases data"),
        (new(@"\buninstall\b", Opt), "uninstalls software"),
        (new(@"\binstall\b", Opt), "installs software"),
        (new(@"(?<!best )\bbuy\b|\bpurchase\b(?!\s+history)|\bpay\b|\bplace (?:your |my )?order\b|\border now\b|^order$|\b(?:submit|complete|confirm) (?:your )?order\b|\bdonate\b|\bsubscribe (?:and|&) pay\b", Opt), "spends money"),
        (new(@"\btransfer\b(?!\s+(?:history|status))", Opt), "transfers something"),
        (new(@"\b(?:sign|log)[ \-]?(?:out|off)\b", Opt), "signs you out"),
        (new(@"\bshut ?down\b|\bpower off\b|\brestart\b", Opt), "shuts down or restarts"),
    ];

    static readonly Regex Terminals = new(@"^(?:windowsterminal|wt|cmd|powershell|pwsh|conhost|openconsole|mintty|bash|git-bash|wsl|ubuntu|alacritty|wezterm-gui|hyper|tabby|putty)$", Opt);
    static readonly Regex Browsers = new(@"^(?:chrome|msedge|firefox|brave|opera|vivaldi|arc|zen)$", Opt);
    static readonly Regex Messengers = new(@"^(?:slack|discord|teams|ms-teams|msteams|whatsapp|whatsapp\.root|telegram|signal|messenger|phoneexperiencehost)$", Opt);
    static readonly Regex MailOrChatTitle = new(@"\b(?:gmail|outlook|mail|compose|new message|slack|discord|teams|whatsapp|messenger)\b", Opt);
    static readonly Regex WorkApps = new(@"^(?:winword|excel|powerpnt|onenote|mspaint|notepad|notepad\+\+|wordpad|code|devenv|rider64|idea64|pycharm64|blender|photoshop|illustrator|gimp.*|krita|audacity|resolve|adobe premiere pro|robloxstudiobeta|unity|unrealeditor|obs64)$", Opt);
    static readonly Regex Unsaved = new(@"^\s*[*●•]|[*●•]\s+[\-–—]\s|\w\*\s*$|\bunsaved\b|\[modified\]", Opt);
    static readonly Regex MessageField = new(@"\b(?:message|reply|comment|chat|tweet|what['’]?s happening)\b", Opt);
    static readonly Regex SecretName = new(@"\b(?:password|passcode|passphrase|pin|cvv|cvc|card number|security code)\b", Opt);
    static readonly Regex RiskyDialog = new(@"^(?:(?:confirm )?(?:file |folder )?(?:permanently )?delet(?:e|ion)\b|empty\b|format .*\([a-z]:\)|uninstall\b|shut ?down\b|restart\b|sign out\b|discard\b)(?!.* - )", Opt);
    static readonly Regex SearchHosts = new(@"^(?:searchhost|searchapp|startmenuexperiencehost)$", Opt);
    // Programs that do as they are told by their arguments, and the few that do harm with none.
    static readonly Regex CommandHost = new(@"^(?:cmd|powershell|pwsh|wscript|cscript|mshta|reg|regsvr32|rundll32|msiexec|net|netsh|sc|schtasks|taskkill|wmic|bitsadmin|certutil|curl|format|del|erase|rd|rmdir|wsl|bash|python|node|conhost|wt|forfiles|vssadmin|bcdedit|cipher|takeown|icacls|fsutil)$", Opt);
    static readonly Regex HarmfulAlone = new(@"^(?:shutdown|logoff|tsdiscon|diskpart)$", Opt);
    static readonly Regex Switches = new(@"\s(?:/[a-z?]{1,4}(?![\w/\\])|--?[a-z]{1,}\b)|&&|\s[|&]\s", Opt);
    static readonly Regex RunnableFile = new(@"\\.*\.(?:exe|com|bat|cmd|ps1|vbs|vbe|js|jse|wsf|hta|msi|scr|reg|lnk)[""']?\s*$", Opt);
    static readonly Regex RiskyQuestion = new(@"(?:are you sure|do you want to|permanently).*\b(?:delet|remov|eras|format|uninstall|discard|send|shut ?down|restart|empty)|\bpermanently delet", Opt);

    /// <param name="typed">What has already been typed where the focus is, for an Enter that runs it.</param>
    public static string? Reason(AgentAction action, UiElement? target, Observation observation, string typed = "") => action switch
    {
        ClickAction { Button: MouseButton.Left } c => Click(c.Target, target, observation),
        DragAction d => Drop(d.To, observation),
        KeyAction k => Key(k.Combo, target, observation, typed),
        TypeAction t => Typing(t.Text, target, observation, typed),
        OpenAction o => Regex.IsMatch(o.App, @"\b(?:uninstall|shut ?down|restart|sign out|log off|format)\b", RegexOptions.IgnoreCase)
            ? $"Opening \"{Short(o.App)}\" could change or shut down the PC." : null,
        _ => null,
    };

    /// <summary>
    /// For a point click with nothing listed under it: asks what is really there, and if that cannot be told in an app
    /// where one click sends or buys, the owner is asked.
    /// </summary>
    public static string? Unseen(Point screen, Observation o, Func<Point, IReadOnlyList<UiElement>>? hitTest)
    {
        if (o.Elements.Any(e => e.Bounds.Contains(screen) && !IsContainer(e))) return null;
        var found = hitTest?.Invoke(screen) ?? [];
        foreach (var e in found)
            if (ElementReason(e, o) is { } reason) return reason;
        if (found.Any(e => !IsContainer(e) && (e.Name.Length > 0 || IsTextField(e) || Role(e) is "checkbox" or "radio" or "slider" or "tab" or "listitem")))
            return null;
        var process = o.ProcessName;
        bool commits = Browsers.IsMatch(process) || Messengers.IsMatch(process) || MailApp(process) || MailOrChatTitle.IsMatch(o.WindowTitle);
        return commits ? $"Swoop cannot tell what is at that point in \"{Short(o.WindowTitle)}\"; the click could send, buy or delete something." : null;
    }

    static bool IsContainer(UiElement e) => Role(e) is "document" or "pane" or "window" || Role(e) == "control" && e.Name.Length == 0;

    static bool MailApp(string process) => process.ToLowerInvariant() is "outlook" or "olk" or "thunderbird" or "hxoutlook";

    static string? Click(Target where, UiElement? target, Observation o)
    {
        var hits = Hits(where, target, o);
        foreach (var e in hits)
            if (ElementReason(e, o) is { } reason) return reason;
        return hits.Count == 0 && IsRiskyDialog(o) ? $"Clicking in \"{Short(o.WindowTitle)}\" may confirm it." : null;
    }

    /// <summary>The clicked element. For an image point: the smallest element under it, plus any button or link around it.</summary>
    static List<UiElement> Hits(Target where, UiElement? target, Observation o)
    {
        if (target != null) return [target];
        if (where.ElementId is int id) return o.Element(id) is { } found ? [found] : [];
        if (where.ImagePoint is not Point p || o.Shot == null) return [];
        var screen = o.Shot.ToScreen(p);
        var under = o.Elements.Where(e => e.Bounds.Contains(screen)).OrderBy(e => (long)e.Bounds.Width * e.Bounds.Height).ToList();
        return under.Where((e, i) => i == 0 || Role(e) is "button" or "splitbutton" or "menuitem" or "link" or "hyperlink").ToList();
    }

    static string? ElementReason(UiElement e, Observation o)
    {
        var role = Role(e);
        // Focusing a field, switching tabs or ticking a box commits nothing.
        if (role is "edit" or "textbox" or "combobox" or "document" or "tab" or "tabitem" or "checkbox" or "radio" or "radiobutton" or "slider" or "window" or "pane") return null;

        var name = Regex.Replace(e.Name, @"\s+", " ").Trim();
        if (name.Length == 0) return null;

        if (Regex.IsMatch(name, @"^(?:yes|ok|okay|confirm|continue|start|proceed|yes to all)$", RegexOptions.IgnoreCase))
            return IsRiskyDialog(o) ? $"\"{name}\" confirms: {Short(o.WindowTitle)}." : null;

        if (role == "button" && name.Equals("Format", StringComparison.OrdinalIgnoreCase) && o.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            return "Clicking \"Format\" erases data.";
        if (name.Equals("Get", StringComparison.OrdinalIgnoreCase) && o.WindowTitle.Contains("Microsoft Store", StringComparison.OrdinalIgnoreCase))
            return "Clicking \"Get\" installs software.";
        if (role == "menuitem" && name.StartsWith("Send to", StringComparison.OrdinalIgnoreCase)) return null;   // opens a submenu

        // Links, rows and plain text often carry headlines; only a short label counts there.
        var words = name.Split(' ').Length;
        var isControl = role is "button" or "splitbutton" or "menuitem";
        if (words > (isControl ? 8 : 4))
        {
            if (!isControl) return null;
            name = string.Join(' ', name.Split(' ').Take(3));
        }
        foreach (var (label, effect) in Rules)
            if (label.Match(name) is { Success: true } m && (isControl || m.Index == 0))
                return $"Clicking \"{Short(name)}\" {effect}.";
        return null;
    }

    static string? Drop(Target to, Observation o) =>
        Hits(to, null, o).Any(e => Regex.IsMatch(e.Name, @"\b(?:recycle bin|trash)\b", RegexOptions.IgnoreCase))
            ? "Dropping onto the Recycle Bin deletes it." : null;

    /// <summary>The field that will receive keystrokes: the caller's target if it takes text, else whatever has focus.</summary>
    static UiElement? Field(UiElement? target, Observation o) =>
        target != null && (IsTextField(target) || target.IsPassword) ? target : o.Elements.FirstOrDefault(e => e.Focused) ?? target;

    static bool IsTextField(UiElement e) => Role(e) is "edit" or "textbox" or "combobox" or "document";

    static bool IsSecret(UiElement? e) =>
        e != null && (e.IsPassword || IsTextField(e) && SecretName.IsMatch(e.Name) && !e.Name.Contains("search", StringComparison.OrdinalIgnoreCase));

    static string? CommandPlace(UiElement? field, Observation o)
    {
        if (Terminals.IsMatch(o.ProcessName) || field != null && IsTextField(field) && Regex.IsMatch(field.Name, @"^terminal\b", RegexOptions.IgnoreCase))
            return Terminal;
        return o.WindowTitle == "Run" && o.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ? RunBox : null;
    }

    /// <summary>Address bars and Start search run what is typed into them, though they look like search boxes.</summary>
    static bool RunsCommands(UiElement? field, Observation o) => SearchHosts.IsMatch(o.ProcessName)
        || o.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)
            && (field == null || IsTextField(field) && Regex.IsMatch(field.Name, @"\baddress\b", RegexOptions.IgnoreCase));

    static bool LooksLikeCommand(string? line)
    {
        var s = (line ?? "").Trim();
        if (s.Length == 0) return false;
        var words = s.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var program = words[0].Trim('"', '\'');
        program = program[(program.LastIndexOf('\\') + 1)..];
        if (program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || program.EndsWith(".com", StringComparison.OrdinalIgnoreCase))
            program = program[..^4];
        return HarmfulAlone.IsMatch(program) || words.Length > 1 && CommandHost.IsMatch(program)
            || Switches.IsMatch(s) || RunnableFile.IsMatch(s);
    }

    static string? Typing(string text, UiElement? target, Observation o, string typed)
    {
        var field = Field(target, o);
        if (IsSecret(field)) return Password;
        if (CommandPlace(field, o) is { } place) return place;
        if (text.Contains(' ') && field != null && Role(field) is "button" or "splitbutton" or "menuitem"
            && ElementReason(field, o) is { } pressed) return pressed;   // a space presses a focused button
        if (!text.Contains('\n')) return null;
        if (RunsCommands(field, o))
        {
            var lines = text.Split('\n');
            for (int i = 0; i < lines.Length - 1; i++)
                if (LooksLikeCommand(lines[i]) || i == 0 && (LooksLikeCommand(typed + lines[0]) || lines[0].Length == 0 && LooksLikeCommand(field?.Value)))
                    return ShellCommand;
        }
        return Enter(field, o);
    }

    /// <summary>The keys the input driver would really press, so no alias or spelling slips past.</summary>
    internal static (string Mods, string[] Keys)? Chord(string combo)
    {
        IReadOnlyList<InputDriver.KeyStroke> strokes;
        try { strokes = InputDriver.ParseChord(combo); }
        catch (ArgumentException) { return null; }   // nothing will be pressed
        var mods = string.Join('+', strokes.Where(k => k.Modifier).Select(k => KeyName(k.Vk)).Order(StringComparer.Ordinal));
        var keys = strokes.Where(k => !k.Modifier).Select(k => KeyName(k.Vk)).ToArray();
        if (keys.Length == 0) (mods, keys) = ("", [mods]);   // a lone modifier such as "win"
        return (mods, keys);
    }

    static string KeyName(ushort vk) => vk switch
    {
        0x08 => "backspace", 0x09 => "tab", 0x0D => "enter", 0x10 => "shift", 0x11 => "ctrl", 0x12 => "alt", 0x1B => "esc", 0x20 => "space",
        0x21 => "pageup", 0x22 => "pagedown", 0x23 => "end", 0x24 => "home", 0x25 => "left", 0x26 => "up", 0x27 => "right", 0x28 => "down",
        0x2D => "insert", 0x2E => "delete", 0x5B => "win",
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => char.ToLowerInvariant((char)vk).ToString(),
        >= 0x70 and <= 0x87 => $"f{vk - 0x6F}",
        0xAD => "volumemute", 0xAE => "volumedown", 0xAF => "volumeup", 0xB0 or 0xB1 or 0xB2 or 0xB3 => "media",
        0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "/", 0xC0 => "`",
        0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'",
        _ => $"vk{vk:x}",
    };

    static string? Key(string combo, UiElement? target, Observation o, string typed)
    {
        if (Chord(combo) is not var (mods, keys)) return null;
        foreach (var key in keys)
            if (OneKey(mods, key, target, o, typed) is { } reason) return reason;
        return null;
    }

    static string? OneKey(string mods, string key, UiElement? target, Observation o, string typed)
    {
        var chord = mods.Length == 0 ? key : $"{mods}+{key}";
        if (chord == "win+r") return "Win+R opens the Run box, which can start any command.";

        var field = Field(target, o);
        var typesText = mods is "" or "shift" && (key.Length == 1 || key == "space") || chord is "ctrl+v" or "ctrl+shift+v" or "shift+insert";
        if (IsSecret(field) && typesText) return Password;
        if (CommandPlace(field, o) is { } place && (typesText || key == "enter")) return place;
        if (key == "enter" && RunsCommands(field, o) && (LooksLikeCommand(field?.Value) || LooksLikeCommand(typed))) return ShellCommand;

        var inText = field != null && IsTextField(field);
        var process = o.ProcessName.ToLowerInvariant();
        if (chord == "shift+delete" && !inText) return "Shift+Delete deletes permanently.";
        if ((chord == "delete" || chord == "ctrl+d") && !inText && process is "explorer" or "outlook" or "olk" or "thunderbird")
            return "This deletes the selected item.";
        if (chord == "alt+s" && process is "outlook" or "olk") return "Alt+S sends the email.";

        if (key == "enter")
        {
            if (chord == "ctrl+enter" && (Messengers.IsMatch(process) || process is "outlook" or "olk" or "thunderbird" || MailOrChatTitle.IsMatch(o.WindowTitle)
                    || field != null && MessageField.IsMatch(field.Name)))
                return "Ctrl+Enter sends this.";
            // shift+enter is a new line almost everywhere.
            return mods == "shift" ? null : Enter(field, o);
        }
        if (key == "space" && mods == "" && field != null && Role(field) is "button" or "splitbutton" or "menuitem")
            return ElementReason(field, o);

        var browser = Browsers.IsMatch(process);
        if (chord == "alt+f4")
        {
            if (o.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) && o.WindowTitle is "" or "Program Manager")
                return "Alt+F4 on the desktop opens the shutdown dialog.";
            if (!browser && (Unsaved.IsMatch(o.WindowTitle) || WorkApps.IsMatch(process) || Terminals.IsMatch(process)))
                return $"Closing \"{Short(o.WindowTitle)}\" could lose work.";
        }
        if (chord is "ctrl+w" or "ctrl+f4" or "ctrl+shift+w" && !browser && Unsaved.IsMatch(o.WindowTitle))
            return $"\"{Short(o.WindowTitle)}\" has unsaved changes that could be lost.";
        return null;
    }

    static string? Enter(UiElement? field, Observation o)
    {
        if (field != null && !IsTextField(field))
        {
            if (Regex.IsMatch(field.Name, @"^(?:no|cancel|close)$", RegexOptions.IgnoreCase)) return null;
            if (ElementReason(field, o) is { } reason) return "Enter here: " + reason;
        }
        // In a confirmation dialog focus sits on a button, not in a text field.
        if ((field == null || !IsTextField(field)) && IsRiskyDialog(o)) return $"Enter confirms: {Short(o.WindowTitle)}.";
        // Right after a click in a chat app the focused field may not be known yet.
        if (field == null && Messengers.IsMatch(o.ProcessName)) return "Enter here may send a message.";
        if (field != null && IsTextField(field))
        {
            if (Regex.IsMatch(field.Name, @"\b(?:search|find|address|url|filter)\b", RegexOptions.IgnoreCase)) return null;
            if (MessageField.IsMatch(field.Name) || Messengers.IsMatch(o.ProcessName)) return "Enter here sends the message.";
        }
        return null;
    }

    static bool IsRiskyDialog(Observation o) =>
        !Browsers.IsMatch(o.ProcessName) && RiskyDialog.IsMatch(o.WindowTitle)
        || o.Elements.Any(e => Role(e) is "text" or "statictext" or "label" && RiskyQuestion.IsMatch(e.Name));

    static string Role(UiElement e) => e.Role.Replace("ControlType.", "").Replace(" ", "").ToLowerInvariant();

    static string Short(string s) => s.Length <= 50 ? s : s[..47] + "...";
}
