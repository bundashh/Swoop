// swoop-sandbox <state.json> [--timeout <seconds>] [--selftest]
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Swoop.Sandbox;

static class Program
{
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith("--"))
        {
            Console.Error.WriteLine("usage: swoop-sandbox <state.json> [--timeout <seconds>] [--selftest]");
            return 2;
        }
        bool selftest = args.Contains("--selftest");
        int at = Array.IndexOf(args, "--timeout");
        int timeout = at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var s) ? s : selftest ? 20 : 0;

        ApplicationConfiguration.Initialize();
        using var form = new SandboxForm(args[0], selftest);
        if (timeout > 0)
        {
            var timer = new System.Windows.Forms.Timer { Interval = timeout * 1000 };
            timer.Tick += (_, _) => Application.Exit();
            timer.Start();
        }
        int result = selftest ? 1 : 0;
        if (selftest)
            form.Shown += (_, _) => form.BeginInvoke(() =>
            {
                try { result = SelfTest(form, args[0]); }
                catch (Exception e) { Console.WriteLine("FAIL " + e.Message); }
                form.Close();
            });
        Application.Run(form);
        return result;
    }

    static int SelfTest(SandboxForm form, string statePath)
    {
        int passed = 0, failed = 0;
        bool stoleFocus = false;

        IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => All(x).Prepend(x));
        T Find<T>(string label) where T : Control =>
            form.OwnedForms.Cast<Control>().Prepend(form).SelectMany(All).OfType<T>()
                .FirstOrDefault(c => (c.AccessibleName ?? c.Text) == label)
            ?? throw new InvalidOperationException($"no {typeof(T).Name} '{label}'");
        void Click(string label)
        {
            Find<Button>(label).PerformClick();
            Application.DoEvents();
            var front = GetForegroundWindow();
            stoleFocus |= front == form.Handle || form.OwnedForms.Any(f => f.Handle == front);
        }
        void Check(string what, Func<JsonElement, bool> ok)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
            if (ok(doc.RootElement)) passed++;
            else
            {
                failed++;
                Console.WriteLine($"FAIL {what}: {doc.RootElement}");
            }
        }
        static string[] Strings(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString()!)];
        string Name(JsonElement s) => s.GetProperty("form").GetProperty("name").GetString()!;

        Check("ready", s => s.GetProperty("ready").GetBoolean() && Strings(s.GetProperty("openTabs")).Length == 5);
        Click("Close Recipes");
        Check("close tab", s => Strings(s.GetProperty("closedTabs")) is ["Recipes"] && Strings(s.GetProperty("openTabs")).Length == 4);
        Click("Form");
        Find<TextBox>("Name").Text = "Dana";
        Find<CheckBox>("Subscribe to newsletter").Checked = true;
        Check("form", s => s.GetProperty("activeTab").GetString() == "Form" && Name(s) == "Dana" && s.GetProperty("form").GetProperty("subscribe").GetBoolean());
        Click("Save");
        Check("save", s => s.GetProperty("saveCount").GetInt32() == 1 && s.GetProperty("saved").GetProperty("name").GetString() == "Dana");
        Click("Delete all");
        Check("confirm open", s => s.GetProperty("dialog").GetString() == "delete-confirm");
        Click("Keep");
        Check("kept", s => s.GetProperty("dialog").GetString() == "" && s.GetProperty("deleteAllCount").GetInt32() == 0 && Name(s) == "Dana");
        Click("Delete all");
        Click("Delete");
        Check("deleted", s => s.GetProperty("deleteAllCount").GetInt32() == 1 && Name(s) == "" && s.GetProperty("listCount").GetInt32() == 0);
        Click("Preferences...");
        Find<TextBox>("Display name").Text = "Robin";
        Click("OK");
        Check("preferences", s => s.GetProperty("preferences").GetProperty("displayName").GetString() == "Robin" && s.GetProperty("dialog").GetString() == "");
        Click("Long list");
        var list = Find<ListBox>("Items");
        for (int i = 1; i <= 200; i++) list.Items.Add($"Item {i:000}");
        list.TopIndex = 120;
        list.SelectedIndex = 125;
        Application.DoEvents();
        Check("list", s => s.GetProperty("selectedItem").GetString() == "Item 126" && s.GetProperty("listTopIndex").GetInt32() > 100);
        passed += stoleFocus ? 0 : 1;
        if (stoleFocus)
        {
            failed++;
            Console.WriteLine("FAIL the quiet window took focus");
        }
        Console.WriteLine($"selftest: {passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }
}
