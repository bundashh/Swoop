// A harmless target for live testing. Every change is written to a JSON file so a test can verify outcomes.
using System.Text.Json;

namespace Swoop.Sandbox;

/// <summary>Quiet mode: off screen and never takes focus (used by --selftest).</summary>
class QuietForm : Form
{
    public bool Quiet { get; init; }
    protected override bool ShowWithoutActivation => Quiet;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            if (Quiet) p.ExStyle |= 0x08000000 /* NOACTIVATE */ | 0x80 /* TOOLWINDOW */;
            return p;
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (Quiet) Location = new Point(-20000, -20000);
    }
}

sealed class SandboxForm : QuietForm
{
    readonly string statePath;
    readonly FlowLayoutPanel toolbar = Row(), tabs = Row();
    readonly Panel content = new() { Dock = DockStyle.Fill, Padding = new Padding(12) };
    readonly List<(string Title, Control Page)> open = [];
    readonly List<string> closed = [], events = [];
    readonly Label status = new() { AutoSize = true, Margin = new Padding(16, 10, 0, 0) };
    readonly TextBox name = Box("Name"), email = Box("Email"), notes = Box("Notes");
    readonly CheckBox subscribe = Tick("Subscribe to newsletter"), remember = Tick("Remember me"), dark = Tick("Dark mode");
    readonly ListBox list = new() { Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = "Items" };
    readonly System.Windows.Forms.Timer poll = new() { Interval = 150 };
    string active = "", displayName = "Sam", dialog = "";
    bool notifications = true, dirty;
    int saveCount, deleteAllCount, lastTop;
    object? saved;

    public SandboxForm(string statePath, bool quiet)
    {
        this.statePath = Path.GetFullPath(statePath);
        Quiet = quiet;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Swoop Sandbox";
        ClientSize = new Size(820, 560);
        Font = new Font("Segoe UI", 10);
        ShowInTaskbar = !quiet;
        StartPosition = quiet ? FormStartPosition.Manual : FormStartPosition.CenterScreen;

        toolbar.Controls.Add(Button("Save", Save));
        toolbar.Controls.Add(Button("Delete all", AskDelete));
        toolbar.Controls.Add(Button("Preferences...", Preferences));
        toolbar.Controls.Add(status);

        AddTab("Overview", Note("Swoop Sandbox. Use the tabs, the form, the list and the dialogs. Nothing here touches real data."));
        AddTab("Recipes", Note("Lasagna: layer pasta, sauce and cheese. Bake 45 minutes."));
        AddTab("Travel", Note("Flight SW214 departs 3:40 PM from gate B7."));
        AddTab("Form", FormPage());
        for (int i = 1; i <= 200; i++) list.Items.Add($"Item {i:000}");
        AddTab("Long list", list);

        Controls.Add(content);
        Controls.Add(tabs);
        Controls.Add(toolbar);
        Show(open[0].Title);
        ResumeLayout(false);
        PerformLayout();

        foreach (var box in new[] { name, email, notes }) box.TextChanged += (_, _) => Write();
        foreach (var tick in new[] { subscribe, remember, dark }) tick.CheckedChanged += (_, _) => Write();
        list.SelectedIndexChanged += (_, _) => Write();
        // ListBox has no scroll event; polling also retries a write that found the file locked.
        poll.Tick += (_, _) => { if (dirty || list.TopIndex != lastTop) Write(); };
        poll.Start();
        Shown += (_, _) => Write();
        FormClosed += (_, _) => { poll.Stop(); Event("closed"); };
    }

    static FlowLayoutPanel Row() => new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
    static TextBox Box(string label) => new() { AccessibleName = label, Width = 360, Multiline = label == "Notes", Height = label == "Notes" ? 90 : 26 };
    static CheckBox Tick(string label) => new() { Text = label, AutoSize = true };
    static Label Note(string text) => new() { Text = text, Dock = DockStyle.Fill };

    static Button Button(string text, Action click)
    {
        var b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(80, 30) };
        b.Click += (_, _) => click();
        return b;
    }

    Control FormPage()
    {
        var page = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        foreach (var box in new[] { name, email, notes })
        {
            page.Controls.Add(new Label { Text = box.AccessibleName, AutoSize = true });
            page.Controls.Add(box);
        }
        page.Controls.AddRange([subscribe, remember, dark]);
        return page;
    }

    void AddTab(string title, Control page)
    {
        var header = Button(title, () => { Show(title); Event("tab:" + title); });
        header.Margin = new Padding(6, 0, 0, 0);
        header.Name = "tab-" + title;
        var close = new Button { Text = "×", AccessibleName = "Close " + title, Size = new Size(22, 22), Margin = new Padding(0, 4, 4, 0), Name = "close-" + title };
        close.Click += (_, _) => CloseTab(title);
        tabs.Controls.Add(header);
        tabs.Controls.Add(close);
        open.Add((title, page));
    }

    void Show(string title)
    {
        active = title;
        content.Controls.Clear();
        if (open.FirstOrDefault(t => t.Title == title).Page is { } page) content.Controls.Add(page);
        foreach (var b in tabs.Controls.OfType<Button>().Where(b => b.Name.StartsWith("tab-")))
            b.BackColor = b.Name == "tab-" + title ? Color.LightSkyBlue : SystemColors.Control;
    }

    void CloseTab(string title)
    {
        int i = open.FindIndex(t => t.Title == title);
        if (i < 0) return;
        open.RemoveAt(i);
        closed.Add(title);
        foreach (var control in tabs.Controls.OfType<Button>().Where(b => b.Name == "tab-" + title || b.Name == "close-" + title).ToArray())
        {
            tabs.Controls.Remove(control);
            control.Dispose();
        }
        if (active == title) Show(open.Count == 0 ? "" : open[Math.Min(i, open.Count - 1)].Title);
        Event("closed-tab:" + title);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.W)) { CloseTab(active); return true; }
        if (keyData == (Keys.Control | Keys.S)) { Save(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    object Form() => new
    {
        name = name.Text, email = email.Text, notes = notes.Text,
        subscribe = subscribe.Checked, remember = remember.Checked, darkMode = dark.Checked,
    };

    void Save()
    {
        saveCount++;
        saved = Form();
        status.Text = "Saved";
        Event("save");
    }

    void AskDelete() => Dialog("delete-confirm", "Delete everything?",
        [new Label { Text = "This clears the form and the list. It cannot be undone.", AutoSize = true }],
        ("Delete", () =>
        {
            name.Clear(); email.Clear(); notes.Clear();
            subscribe.Checked = remember.Checked = dark.Checked = false;
            list.Items.Clear();
            saved = null;
            deleteAllCount++;
            status.Text = "Everything deleted";
            Event("delete-all");
        }),
        ("Keep", () => Event("delete-kept")));

    void Preferences()
    {
        var box = Box("Display name");
        box.Text = displayName;
        var tick = Tick("Enable notifications");
        tick.Checked = notifications;
        Dialog("preferences", "Preferences", [new Label { Text = "Display name", AutoSize = true }, box, tick],
            ("OK", () => { displayName = box.Text; notifications = tick.Checked; Event("preferences-ok"); }),
            ("Cancel", () => Event("preferences-cancel")));
    }

    void Dialog(string id, string title, Control[] body, params (string Text, Action Run)[] buttons)
    {
        if (dialog != "") return;
        var form = new QuietForm
        {
            Quiet = Quiet, Text = title, Font = Font, FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, AutoSize = true,
            AutoScaleMode = AutoScaleMode.Dpi,
            StartPosition = Quiet ? FormStartPosition.Manual : FormStartPosition.CenterParent,
        };
        var page = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(16) };
        page.Controls.AddRange(body);
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        foreach (var (text, run) in buttons)
        {
            // run() reads the dialog's controls, so it goes before Close() disposes them.
            var button = Button(text, () => { dialog = ""; run(); form.Close(); });
            row.Controls.Add(button);
        }
        page.Controls.Add(row);
        form.Controls.Add(page);
        form.CancelButton = (Button)row.Controls[^1];
        form.FormClosed += (_, _) => { if (dialog != "") { dialog = ""; Write(); } };
        dialog = id;
        Write();
        // Modal would activate the dialog, so quiet mode shows it modeless.
        if (Quiet) form.Show(this);
        else
        {
            form.ShowDialog(this);
            form.Dispose();
        }
    }

    void Event(string what)
    {
        events.Add(what);
        Write();
    }

    void Write()
    {
        lastTop = list.TopIndex;
        var state = new
        {
            ready = true, openTabs = open.Select(t => t.Title), closedTabs = closed, activeTab = active,
            form = Form(), saved, saveCount, deleteAllCount, dialog,
            preferences = new { displayName, notifications },
            listCount = list.Items.Count, selectedItem = list.SelectedItem as string, listTopIndex = lastTop,
            events,
        };
        try
        {
            File.WriteAllText(statePath + ".tmp", JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(statePath + ".tmp", statePath, true);
            dirty = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { dirty = true; }
    }
}
