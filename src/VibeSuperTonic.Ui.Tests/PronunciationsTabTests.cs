using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;

namespace VibeSuperTonic.Ui.Tests;

public sealed class PronunciationsTabTests
{
    [AvaloniaFact]
    public void PronunciationsTab_ImportFrom_skips_wrong_typed_rule_fields_without_throwing()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("rules.json");
        File.WriteAllText(path, """
            {
              "Rules": [
                { "Match": "kg", "Replace": 123, "Enabled": "yes" },
                { "Match": "Dr.", "Replace": "Doctor", "Notes": 42 },
                { "Match": "cm", "Replace": "centimeters", "WholeWord": 1 },
                { "Match": "Hz", "Replace": "hertz", "CaseSensitive": "no" },
                { "Match": "OK", "Replace": "okay", "Enabled": true, "WholeWord": true, "CaseSensitive": false, "Notes": "good" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        tab.ImportFrom(path);

        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        Assert.Contains("imported 1 rule", status.Text);
        Assert.Contains("skipped 4", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ExportToStream_and_ImportFromStream_round_trip()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var sourceTab = new PronunciationsTab(client);
        sourceTab.RulesForTest.Add(
            new System.Text.Json.Nodes.JsonObject
            {
                ["Match"] = "API",
                ["Replace"] = "A P I",
                ["Enabled"] = true,
                ["WholeWord"] = true,
                ["CaseSensitive"] = true,
                ["Notes"] = "acronym",
            });

        using var ms = new MemoryStream();
        await sourceTab.ExportToStreamAsync(ms, "portal-export.json");

        ms.Position = 0;
        var destTab = new PronunciationsTab(client);
        await destTab.ImportFromStreamAsync(ms, "portal-import.json");

        var rules = destTab.RulesForTest;
        var rule = Assert.Single(rules);
        Assert.Equal("API", PronunciationRuleImport.SafeString(rule, "Match"));
        Assert.Equal("A P I", PronunciationRuleImport.SafeString(rule, "Replace"));
        Assert.False(destTab.IsLoadingForTest);
        Assert.False(destTab.IsRebuildingForTest);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_open_with_existing_rules_does_not_mark_edits_dirty_and_reloads_on_reattach()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "unit" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        Dispatcher.UIThread.RunJobs(null);
        await Task.Yield();
        await TestHelpers.FlushAsync();

        var edits = tab.PendingEditsForTest;
        Assert.False(edits.Touched);
        Assert.True(edits.Load(() => { }));

        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "unit" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "title" }
              ]
            }
            """);

        window.Window.Content = null;
        TestHelpers.FlushUi();
        window.Window.Content = tab;
        Dispatcher.UIThread.RunJobs(null);
        await Task.Yield();
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        Assert.Equal(2, rules.Count);
        Assert.DoesNotContain("YOUR unsaved edits", status.Text);
        Assert.Contains("2 rules in ", status.Text);

        // Genuine user edit still marks _edits dirty and mutates the rule
        var replaceBox = TestHelpers.FindByName<TextBox>(tab, "Replace with");
        replaceBox.Text = "kilograms-edited";
        await TestHelpers.FlushAsync();
        Assert.True(edits.Touched);
        Assert.Equal("kilograms-edited", PronunciationRuleImport.SafeString(rules[0], "Replace"));
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_RefreshAsync_with_wrong_typed_rule_fields_does_not_throw_and_resets_flags()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Match": "kg", "Replace": 123, "Enabled": "yes", "WholeWord": 1, "CaseSensitive": "no", "Notes": 42 }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        Assert.False(tab.IsLoadingForTest);
        Assert.False(tab.IsRebuildingForTest);
        Assert.False(tab.PendingEditsForTest.Touched);

        var rules = tab.RulesForTest;
        Assert.Single(rules);
        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        Assert.Equal("kg  →  ", list.ItemsSource?.Cast<object>().First().ToString());
        Assert.Equal("kg", TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace").Text);
        Assert.Equal("", TestHelpers.FindByName<TextBox>(tab, "Replace with").Text);
        Assert.True(TestHelpers.FindByName<CheckBox>(tab, "Rule enabled").IsChecked);
        Assert.Equal("Dr. Tcl weighs 40 , i.e. not much.", TestHelpers.FindByName<TextBlock>(tab, "Pronunciation preview output").Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_LostFocus_before_deferred_TextChanged_preserves_pending_edit()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });
        // Immediately lose focus without flushing dispatcher (so deferred TextChanged hasn't run yet)
        matchBox.RaiseEvent(new RoutedEventArgs(Control.LostFocusEvent, matchBox));

        await TestHelpers.FlushAsync();

        var edits = tab.PendingEditsForTest;
        var rules = tab.RulesForTest;
        Assert.True(edits.Touched);
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Equal("kgX", matchBox.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_Save_commits_pending_TextBox_edit_without_prior_LostFocus()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });

        var saveBtn = TestHelpers.FindButton(tab, "Save");
        TestHelpers.Click(saveBtn);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));

        string savedJson = File.ReadAllText(path);
        var saved = JsonNode.Parse(savedJson)!.AsObject();
        Assert.Equal("kgX", saved["Rules"]![0]!["Match"]!.GetValue<string>());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_clicking_another_rule_while_Match_has_focus_selects_it_unedited_and_after_TextInput()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var edits = tab.PendingEditsForTest;
        var rules = tab.RulesForTest;

        Assert.Equal(0, list.SelectedIndex);

        // 1. Unedited focus in _match, then click rule 1
        matchBox.Focus();
        await TestHelpers.FlushAsync();

        var item1 = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(1));
        var pt1 = item1.TranslatePoint(new Point(item1.Bounds.Width / 2, item1.Bounds.Height / 2), window.Window)!.Value;
        window.Window.MouseDown(pt1, MouseButton.Left);
        window.Window.MouseUp(pt1, MouseButton.Left);
        await TestHelpers.FlushAsync();

        Assert.Equal(1, list.SelectedIndex);
        Assert.False(edits.Touched);

        // 2. Select rule 0 again, focus _match, type "X", then immediately click rule 1
        list.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        window.Window.KeyTextInput("X");

        item1 = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(1));
        pt1 = item1.TranslatePoint(new Point(item1.Bounds.Width / 2, item1.Bounds.Height / 2), window.Window)!.Value;
        window.Window.MouseDown(pt1, MouseButton.Left);
        window.Window.MouseUp(pt1, MouseButton.Left);
        await TestHelpers.FlushAsync();

        Assert.Equal(1, list.SelectedIndex);
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.True(edits.Touched);
        Assert.Equal("kgX  →  kilograms", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_Add_commits_pending_TextBox_edit_without_prior_LostFocus()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });

        var addBtn = TestHelpers.FindButton(tab, "Add");
        TestHelpers.Click(addBtn);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal(2, rules.Count);
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.True(edits.Touched);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ExportToStream_commits_pending_TextBox_edit_without_prior_LostFocus()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });

        using var ms = new MemoryStream();
        await tab.ExportToStreamAsync(ms, "export.json");
        await TestHelpers.FlushAsync();

        ms.Position = 0;
        var exported = JsonNode.Parse(new StreamReader(ms).ReadToEnd())!.AsObject();
        Assert.Equal("kgX", exported["Rules"]![0]!["Match"]!.GetValue<string>());

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.True(edits.Touched);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_SelectionChanged_commits_pending_TextBox_edit_without_prior_LostFocus()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });

        list.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.True(edits.Touched);
        Assert.Equal("Dr.", matchBox.Text);
        Assert.Equal("kgX  →  kilograms", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_deselect_via_SelectedIndex_minus_one_commits_pending_edit_and_updates_label()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });

        list.SelectedIndex = -1;
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal(-1, list.SelectedIndex);
        Assert.True(edits.Touched);
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Equal("kgX  →  kilograms", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_deselect_via_Selection_Deselect_commits_pending_edit_and_updates_label()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });

        list.Selection.Deselect(0);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal(-1, list.SelectedIndex);
        Assert.True(edits.Touched);
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Equal("kgX  →  kilograms", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_CtrlClick_deselect_on_ListBoxItem_commits_pending_edit_and_updates_label()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Text = "kgX";

        var item0 = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(0));
        var pt0 = item0.TranslatePoint(new Point(item0.Bounds.Width / 2, item0.Bounds.Height / 2), window.Window)!.Value;
        window.Window.MouseDown(pt0, MouseButton.Left, RawInputModifiers.Control);
        window.Window.MouseUp(pt0, MouseButton.Left, RawInputModifiers.Control);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal(-1, list.SelectedIndex);
        Assert.True(edits.Touched);
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Equal("kgX  →  kilograms", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_Revert_with_async_Config_discards_pending_deferred_TextChanged()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateAsyncFakeClient(async (req, _) =>
        {
            await Task.Yield();
            return req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true };
        });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });

        var revertBtn = TestHelpers.FindButton(tab, "Revert");
        TestHelpers.Click(revertBtn);
        await TestHelpers.FlushAsync();

        var edits = tab.PendingEditsForTest;
        var rules = tab.RulesForTest;
        Assert.False(edits.Touched);
        Assert.Equal("kg", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Equal("kg", matchBox.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ImportFromStream_duplicate_only_with_pending_edit_updates_list_label()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });

        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
            {
              "Rules": [
                { "Enabled": true, "Match": "kgX", "Replace": "kilograms" }
              ]
            }
            """));
        await tab.ImportFromStreamAsync(ms, "dup.json");
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        Assert.Single(rules);
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Equal("kgX  →  kilograms", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_CtrlClick_deselect_on_item0_while_Match_focused_with_KeyTextInput_commits_and_deselects()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        window.Window.KeyTextInput("F");

        var item0 = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(0));
        var pt0 = item0.TranslatePoint(new Point(item0.Bounds.Width / 2, item0.Bounds.Height / 2), window.Window)!.Value;
        window.Window.MouseDown(pt0, MouseButton.Left, RawInputModifiers.Control);
        window.Window.MouseUp(pt0, MouseButton.Left, RawInputModifiers.Control);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal(-1, list.SelectedIndex);
        Assert.Equal("kgF", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.True(edits.Touched);
        Assert.Equal("kgF  →  kilograms", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_CtrlClick_deselect_on_item0_while_Replace_focused_with_KeyTextInput_commits_and_deselects()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var replaceBox = TestHelpers.FindByName<TextBox>(tab, "Replace with");
        replaceBox.Focus();
        await TestHelpers.FlushAsync();
        replaceBox.CaretIndex = replaceBox.Text?.Length ?? 0;

        window.Window.KeyTextInput("X");

        var item0 = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(0));
        var pt0 = item0.TranslatePoint(new Point(item0.Bounds.Width / 2, item0.Bounds.Height / 2), window.Window)!.Value;
        window.Window.MouseDown(pt0, MouseButton.Left, RawInputModifiers.Control);
        window.Window.MouseUp(pt0, MouseButton.Left, RawInputModifiers.Control);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal(-1, list.SelectedIndex);
        Assert.Equal("kilogramsX", PronunciationRuleImport.SafeString(rules[0], "Replace"));
        Assert.True(edits.Touched);
        Assert.Equal("kg  →  kilogramsX", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_CtrlClick_deselect_on_item0_while_Match_focused_with_TextInputEventArgs_commits_and_deselects()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;

        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "Q",
            Source = matchBox,
        });

        var item0 = Assert.IsAssignableFrom<Control>(list.ContainerFromIndex(0));
        var pt0 = item0.TranslatePoint(new Point(item0.Bounds.Width / 2, item0.Bounds.Height / 2), window.Window)!.Value;
        window.Window.MouseDown(pt0, MouseButton.Left, RawInputModifiers.Control);
        window.Window.MouseUp(pt0, MouseButton.Left, RawInputModifiers.Control);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal(-1, list.SelectedIndex);
        Assert.Equal("kgQ", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.True(edits.Touched);
        Assert.Equal("kgQ  →  kilograms", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_Revert_when_daemon_returns_null_or_not_ok_reverts_from_disk_and_clears_touched()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        Response? nextConfigReply = new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) };
        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? nextConfigReply
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var enabledAll = TestHelpers.FindByName<CheckBox>(tab, "Apply pronunciation rules");
        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;

        // 1. Daemon returns null on Revert after committed edit, Add, and _enabledAll toggle
        nextConfigReply = null;
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;
        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });
        await TestHelpers.FlushAsync();
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));

        TestHelpers.Click(TestHelpers.FindButton(tab, "Add"));
        await TestHelpers.FlushAsync();
        Assert.Equal(3, rules.Count);

        enabledAll.IsChecked = false;
        await TestHelpers.FlushAsync();
        Assert.True(edits.Touched);

        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();

        Assert.Equal(2, rules.Count);
        Assert.Equal("kg", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.True(enabledAll.IsChecked);
        Assert.Equal("kg", matchBox.Text);
        Assert.False(edits.Touched);

        // 2. Daemon returns !Ok on Revert after another committed edit
        nextConfigReply = new Response { Ok = false, Error = "daemon offline" };
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;
        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "Y",
            Source = matchBox,
        });
        await TestHelpers.FlushAsync();
        Assert.Equal("kgY", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.True(edits.Touched);

        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();

        Assert.Equal(2, rules.Count);
        Assert.Equal("kg", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.True(enabledAll.IsChecked);
        Assert.Equal("kg", matchBox.Text);
        Assert.False(edits.Touched);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_Revert_when_path_is_null_and_daemon_returns_null_preserves_edits_touched()
    {
        var client = TestHelpers.CreateFakeClient(_ => null);
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Null(tab.LoadedPathForTest);

        TestHelpers.Click(TestHelpers.FindButton(tab, "Add"));
        await TestHelpers.FlushAsync();
        Assert.Single(rules);
        Assert.True(edits.Touched);

        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();

        Assert.Single(rules);
        Assert.True(edits.Touched);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_Revert_when_disk_json_is_malformed_preserves_edits_touched()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        matchBox.Text = "kgX";
        await TestHelpers.FlushAsync();
        Assert.True(edits.Touched);

        File.WriteAllText(path, "{ broken json");
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();

        Assert.True(edits.Touched);
        Assert.Equal("kgX", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Null(tab.LoadedPathForTest);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_Revert_with_multiturn_async_Config_when_WriteBack_runs_mid_await_reverts_cleanly()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        bool slowConfig = false;
        var client = TestHelpers.CreateAsyncFakeClient(async (req, _) =>
        {
            if (slowConfig)
            {
                await Task.Yield();
                await Task.Delay(20);
            }
            return req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true };
        });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var replaceBox = TestHelpers.FindByName<TextBox>(tab, "Replace with");
        var notesBox = TestHelpers.FindByName<TextBox>(tab, "Notes");
        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;

        slowConfig = true;
        matchBox.Focus();
        await TestHelpers.FlushAsync();
        matchBox.CaretIndex = matchBox.Text?.Length ?? 0;
        matchBox.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = "X",
            Source = matchBox,
        });
        replaceBox.Text = "kilosX";
        notesBox.Text = "edited-note";

        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await Task.Delay(60);
        await TestHelpers.FlushAsync();

        Assert.False(edits.Touched);
        Assert.Equal("kg", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Equal("kilograms", PronunciationRuleImport.SafeString(rules[0], "Replace"));
        Assert.Equal("", PronunciationRuleImport.SafeString(rules[0], "Notes"));
        Assert.Equal("kg", matchBox.Text);
        Assert.Equal("kilograms", replaceBox.Text);
        Assert.Equal("", notesBox.Text);
        Assert.Equal("kg  →  kilograms", list.ItemsSource?.Cast<object>().First().ToString());
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_DoubleClickRevert_older_revert_resolving_after_newer_revert_and_edit_preserves_edit()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        bool queueConfig = false;
        var pendingConfigs = new List<TaskCompletionSource<Response?>>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && queueConfig)
            {
                var tcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingConfigs.Add(tcs);
                return tcs.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        Assert.Equal("kg", matchBox.Text);
        Assert.False(edits.Touched);

        queueConfig = true;
        var revertBtn = TestHelpers.FindButton(tab, "Revert");
        TestHelpers.Click(revertBtn);
        TestHelpers.Click(revertBtn);
        Assert.Equal(2, pendingConfigs.Count);

        // Newer Revert (tcs2) finishes first
        pendingConfigs[1].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        await TestHelpers.FlushAsync();
        Assert.False(edits.Touched);
        Assert.Equal("kg", matchBox.Text);

        // User edits after newer Revert completed
        matchBox.Text = "kg2";
        await TestHelpers.FlushAsync();
        Assert.True(edits.Touched);
        Assert.Equal("kg2", PronunciationRuleImport.SafeString(rules[0], "Match"));

        // Stale Revert (tcs1) resolves later: must NOT discard "kg2"
        pendingConfigs[0].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        await TestHelpers.FlushAsync();

        Assert.True(edits.Touched);
        Assert.Equal("kg2", matchBox.Text);
        Assert.Equal("kg2", PronunciationRuleImport.SafeString(rules[0], "Match"));
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_OverlappingRefreshAsync_slow_tab_visit_null_after_Revert_does_not_clobber_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        TaskCompletionSource<Response?>? slowVisitTcs = null;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && slowVisitTcs is { } pending)
            {
                slowVisitTcs = null;
                return pending.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        Assert.Contains("2 rules in ", status.Text);

        // Start a slow tab-visit RefreshAsync()
        var visitTcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slowVisitTcs = visitTcs;
        var visitTask = tab.RefreshAsync();
        Assert.Null(slowVisitTcs);

        // While tab-visit RefreshAsync is in flight, Revert completes cleanly
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();
        Assert.Contains("2 rules in ", status.Text);

        // Now the stale tab-visit RefreshAsync resolves null: must NOT clobber Revert status
        visitTcs.SetResult(null);
        await visitTask;
        await TestHelpers.FlushAsync();

        Assert.Contains("2 rules in ", status.Text);
        Assert.DoesNotContain("no daemon is running", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_SaveAsync_overlapping_slow_tab_visit_null_does_not_clobber_saved_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        TaskCompletionSource<Response?>? slowVisitTcs = null;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && slowVisitTcs is { } pending)
            {
                slowVisitTcs = null;
                return pending.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");

        // Start a slow tab-visit RefreshAsync()
        var visitTcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slowVisitTcs = visitTcs;
        var visitTask = tab.RefreshAsync();
        Assert.Null(slowVisitTcs);

        // Edit and Save while tab-visit RefreshAsync is still awaiting Config
        matchBox.Text = "kg2";
        await TestHelpers.FlushAsync();
        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();
        Assert.StartsWith("saved.", status.Text);

        // Now the stale tab-visit RefreshAsync resolves null: must NOT clobber "saved." status
        visitTcs.SetResult(null);
        await visitTask;
        await TestHelpers.FlushAsync();

        Assert.StartsWith("saved.", status.Text);
        Assert.DoesNotContain("no daemon is running", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_SaveAsync_slow_Reload_does_not_clobber_newer_Revert_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" },
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        TaskCompletionSource<Response?>? slowReloadTcs = null;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Reload && slowReloadTcs is { } pending)
            {
                slowReloadTcs = null;
                return pending.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        var reloadTcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slowReloadTcs = reloadTcs;

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        Assert.Null(slowReloadTcs);

        // While SaveAsync is awaiting Reload, user clicks Revert
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();
        Assert.Contains("2 rules in ", status.Text);

        // Stale SaveAsync Reload completes: must NOT overwrite Revert status with "saved."
        reloadTcs.SetResult(new Response { Ok = true });
        await TestHelpers.FlushAsync();

        Assert.Contains("2 rules in ", status.Text);
        Assert.DoesNotContain("saved.", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ImportFromStream_overlapping_slow_RefreshAsync_null_does_not_clobber_import_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        TaskCompletionSource<Response?>? slowVisitTcs = null;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && slowVisitTcs is { } pending)
            {
                slowVisitTcs = null;
                return pending.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        var visitTcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slowVisitTcs = visitTcs;
        var visitTask = tab.RefreshAsync();
        Assert.Null(slowVisitTcs);

        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
            {
              "Rules": [
                { "Enabled": true, "Match": "cm", "Replace": "centimeters" }
              ]
            }
            """));
        await tab.ImportFromStreamAsync(ms, "extra.json");
        await TestHelpers.FlushAsync();
        Assert.Contains("imported 1 rule", status.Text);

        visitTcs.SetResult(null);
        await visitTask;
        await TestHelpers.FlushAsync();

        Assert.Contains("imported 1 rule", status.Text);
        Assert.DoesNotContain("no daemon is running", status.Text);
    }

    // ------------------------------------------------------------------
    // Iteration 8 regression tests (Challenger R7 Bugs 1-4)
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task PronunciationsTab_Revert_followed_by_nonforced_RefreshAsync_does_not_cancel_revert()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        bool queueConfig = false;
        var pendingConfigs = new List<TaskCompletionSource<Response?>>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && queueConfig)
            {
                var tcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingConfigs.Add(tcs);
                return tcs.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");

        matchBox.Text = "kg_dirty";
        await TestHelpers.FlushAsync();
        Assert.True(edits.Touched);

        queueConfig = true;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        Assert.Single(pendingConfigs);

        // Non-forced RefreshAsync while Revert is in flight must not cancel Revert
        var visitTask = tab.RefreshAsync();

        // Order A: Revert resolves first, then any extra Config resolves
        pendingConfigs[0].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        for (int i = 1; i < pendingConfigs.Count; i++)
            pendingConfigs[i].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        await visitTask;
        await TestHelpers.FlushAsync();

        Assert.False(edits.Touched);
        Assert.Equal("kg", matchBox.Text);
        Assert.Equal("kg", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Contains("1 rule in ", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_Revert_followed_by_nonforced_RefreshAsync_visit_completes_first_still_completes_revert()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        bool queueConfig = false;
        var pendingConfigs = new List<TaskCompletionSource<Response?>>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && queueConfig)
            {
                var tcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingConfigs.Add(tcs);
                return tcs.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");

        matchBox.Text = "kg_dirty";
        await TestHelpers.FlushAsync();
        Assert.True(edits.Touched);

        queueConfig = true;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        Assert.Single(pendingConfigs);

        var visitTask = tab.RefreshAsync();

        // Order B: non-forced visit resolves/completes before Revert's Config resolves
        for (int i = 1; i < pendingConfigs.Count; i++)
            pendingConfigs[i].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        await visitTask;
        await TestHelpers.FlushAsync();

        pendingConfigs[0].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        await TestHelpers.FlushAsync();

        Assert.False(edits.Touched);
        Assert.Equal("kg", matchBox.Text);
        Assert.Equal("kg", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Contains("1 rule in ", status.Text);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PronunciationsTab_TabControl_switch_during_slow_Revert_discards_edits_in_both_orders(bool revertResolvesFirst)
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        bool queueConfig = false;
        var pendingConfigs = new List<TaskCompletionSource<Response?>>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && queueConfig)
            {
                var tcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingConfigs.Add(tcs);
                return tcs.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Pronunciations", Content = tab },
                new TabItem { Header = "Other", Content = new TextBlock { Text = "other" } },
            },
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");

        matchBox.Text = "kg_dirty";
        await TestHelpers.FlushAsync();
        Assert.True(edits.Touched);

        queueConfig = true;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        Assert.Single(pendingConfigs);

        // Switch away and back in TabControl: triggers DetachedFromVisualTree then AttachedToVisualTree -> RefreshAsync()
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();

        if (revertResolvesFirst)
        {
            pendingConfigs[0].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
            await TestHelpers.FlushAsync();
            for (int i = 1; i < pendingConfigs.Count; i++)
                pendingConfigs[i].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        }
        else
        {
            for (int i = 1; i < pendingConfigs.Count; i++)
                pendingConfigs[i].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
            await TestHelpers.FlushAsync();
            pendingConfigs[0].SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        }
        await TestHelpers.FlushAsync();

        Assert.False(edits.Touched);
        Assert.Equal("kg", matchBox.Text);
        Assert.Equal("kg", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Contains("1 rule in ", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ImportFromStreamAsync_slow_read_cancelled_by_Revert_does_not_resurrect_import()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var edits = tab.PendingEditsForTest;
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");

        using var slowStream = new BlockingReadStream(System.Text.Encoding.UTF8.GetBytes("""
            {
              "Rules": [
                { "Enabled": true, "Match": "cm", "Replace": "centimeters" }
              ]
            }
            """));

        var importTask = tab.ImportFromStreamAsync(slowStream, "slow.json");
        await slowStream.WaitUntilReadStartedAsync();

        // User clicks Revert while ImportFromStreamAsync is awaiting ReadToEndAsync
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();
        Assert.False(edits.Touched);
        Assert.Single(rules);

        // Unblock the slow stream read: cancelled import must not resurrect
        slowStream.Release();
        await importTask;
        await TestHelpers.FlushAsync();

        Assert.False(edits.Touched);
        Assert.Single(rules);
        Assert.Equal("kg", PronunciationRuleImport.SafeString(rules[0], "Match"));
        Assert.Contains("1 rule in ", status.Text);
        Assert.DoesNotContain("imported", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ImportFromStreamAsync_slow_read_superseded_by_newer_Import_does_not_clobber_status_or_rules()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");

        using var slowFirst = new BlockingReadStream(System.Text.Encoding.UTF8.GetBytes("""
            {
              "Rules": [
                { "Enabled": true, "Match": "mm", "Replace": "millimeters" }
              ]
            }
            """));
        using var fastSecond = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
            {
              "Rules": [
                { "Enabled": true, "Match": "cm", "Replace": "centimeters" }
              ]
            }
            """));

        var firstTask = tab.ImportFromStreamAsync(slowFirst, "first.json");
        await slowFirst.WaitUntilReadStartedAsync();

        await tab.ImportFromStreamAsync(fastSecond, "second.json");
        await TestHelpers.FlushAsync();
        Assert.Contains("second.json", status.Text);

        slowFirst.Release();
        await firstTask;
        await TestHelpers.FlushAsync();

        Assert.Equal(2, rules.Count);
        Assert.DoesNotContain(rules, r => PronunciationRuleImport.SafeString(r, "Match") == "mm");
        Assert.Contains("second.json", status.Text);
        Assert.DoesNotContain("first.json", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ExportToStreamAsync_overlapping_slow_RefreshAsync_does_not_clobber_export_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        TaskCompletionSource<Response?>? slowVisitTcs = null;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && slowVisitTcs is { } pending)
            {
                slowVisitTcs = null;
                return pending.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        var visitTcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slowVisitTcs = visitTcs;
        var visitTask = tab.RefreshAsync();
        Assert.Null(slowVisitTcs);

        using var ms = new MemoryStream();
        await tab.ExportToStreamAsync(ms, "exported.json");
        await TestHelpers.FlushAsync();
        Assert.StartsWith("exported 1 rule to exported.json", status.Text);

        visitTcs.SetResult(null);
        await visitTask;
        await TestHelpers.FlushAsync();

        Assert.StartsWith("exported 1 rule to exported.json", status.Text);
        Assert.DoesNotContain("no daemon is running", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ExportToStreamAsync_slow_write_superseded_by_Revert_does_not_clobber_revert_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        using var slowWrite = new BlockingWriteStream();

        var exportTask = tab.ExportToStreamAsync(slowWrite, "exported.json");
        await slowWrite.WaitUntilWriteStartedAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();
        Assert.Contains("1 rule in ", status.Text);

        slowWrite.Release();
        await exportTask;
        await TestHelpers.FlushAsync();

        Assert.Contains("1 rule in ", status.Text);
        Assert.DoesNotContain("exported 1 rule", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ExportToStreamAsync_slow_write_overlapping_with_Add_reports_exported_count()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var rules = tab.RulesForTest;
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        using var slowWrite = new BlockingWriteStream();

        var exportTask = tab.ExportToStreamAsync(slowWrite, "exported.json");
        await slowWrite.WaitUntilWriteStartedAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Add"));
        await TestHelpers.FlushAsync();
        Assert.Equal(2, rules.Count);

        slowWrite.Release();
        await exportTask;
        await TestHelpers.FlushAsync();

        Assert.StartsWith("exported 1 rule to exported.json", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ExportToStreamAsync_started_during_slow_Revert_does_not_cancel_Revert()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        TaskCompletionSource<Response?>? slowRevertTcs = null;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && slowRevertTcs is { } pending)
            {
                slowRevertTcs = null;
                return pending.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var edits = tab.PendingEditsForTest;
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");

        matchBox.Text = "kg_dirty";
        await TestHelpers.FlushAsync();
        Assert.True(edits.Touched);

        var revertTcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slowRevertTcs = revertTcs;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        Assert.Null(slowRevertTcs);

        // Export completes while Revert is awaiting Config
        using var ms = new MemoryStream();
        await tab.ExportToStreamAsync(ms, "exported.json");
        await TestHelpers.FlushAsync();
        Assert.StartsWith("exported 1 rule to exported.json", status.Text);

        // Revert resolves: must NOT have been cancelled by ExportToStreamAsync
        revertTcs.SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        await TestHelpers.FlushAsync();

        Assert.False(edits.Touched);
        Assert.Equal("kg", matchBox.Text);
        Assert.Contains("1 rule in ", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ExportToStreamAsync_slow_write_started_during_slow_Revert_when_Revert_finishes_first_does_not_clobber_Revert()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        TaskCompletionSource<Response?>? slowRevertTcs = null;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && slowRevertTcs is { } pending)
            {
                slowRevertTcs = null;
                return pending.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var edits = tab.PendingEditsForTest;
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");

        matchBox.Text = "kg_dirty";
        await TestHelpers.FlushAsync();

        var revertTcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slowRevertTcs = revertTcs;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));

        using var slowWrite = new BlockingWriteStream();
        var exportTask = tab.ExportToStreamAsync(slowWrite, "exported.json");
        await slowWrite.WaitUntilWriteStartedAsync();

        // Revert finishes while Export is still writing
        revertTcs.SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        await TestHelpers.FlushAsync();
        Assert.False(edits.Touched);
        Assert.Contains("1 rule in ", status.Text);

        // Export finishes writing later: must not clobber Revert status
        slowWrite.Release();
        await exportTask;
        await TestHelpers.FlushAsync();

        Assert.Contains("1 rule in ", status.Text);
        Assert.DoesNotContain("exported 1 rule", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_SaveAsync_when_path_null_overlapping_with_slow_RefreshAsync_preserves_error_status()
    {
        TaskCompletionSource<Response?>? slowVisitTcs = null;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && slowVisitTcs is { } pending)
            {
                slowVisitTcs = null;
                return pending.Task;
            }
            return Task.FromResult<Response?>(null);
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        Assert.Null(tab.LoadedPathForTest);
        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");

        var visitTcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slowVisitTcs = visitTcs;
        var visitTask = tab.RefreshAsync();
        Assert.Null(slowVisitTcs);

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();
        Assert.Equal("nothing to save to.", status.Text);

        visitTcs.SetResult(null);
        await visitTask;
        await TestHelpers.FlushAsync();

        Assert.Equal("nothing to save to.", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ImportFrom_nonexistent_file_overlapping_with_slow_RefreshAsync_preserves_error_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        TaskCompletionSource<Response?>? slowVisitTcs = null;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && slowVisitTcs is { } pending)
            {
                slowVisitTcs = null;
                return pending.Task;
            }
            return Task.FromResult<Response?>(req.Verb == RequestVerb.Config
                ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
                : new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        var visitTcs = new TaskCompletionSource<Response?>(TaskCreationOptions.RunContinuationsAsynchronously);
        slowVisitTcs = visitTcs;
        var visitTask = tab.RefreshAsync();
        Assert.Null(slowVisitTcs);

        tab.ImportFrom(tmp.File("does-not-exist.json"));
        Assert.Contains("could not be read", status.Text);

        visitTcs.SetResult(null);
        await visitTask;
        await TestHelpers.FlushAsync();

        Assert.Contains("could not be read", status.Text);
        Assert.DoesNotContain("no daemon is running", status.Text);
    }

    private sealed class BlockingReadStream(byte[] payload) : Stream
    {
        private readonly TaskCompletionSource _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _offset;

        public Task WaitUntilReadStartedAsync() => _readStarted.Task;
        public void Release() => _release.TrySetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _readStarted.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            int remaining = payload.Length - _offset;
            if (remaining <= 0) return 0;
            int toCopy = Math.Min(remaining, buffer.Length);
            payload.AsMemory(_offset, toCopy).CopyTo(buffer);
            _offset += toCopy;
            return toCopy;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
    }

    private sealed class BlockingWriteStream : Stream
    {
        private readonly TaskCompletionSource _writeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitUntilWriteStartedAsync() => _writeStarted.Task;
        public void Release() => _release.TrySetResult();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _writeStarted.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => await WriteAsync(buffer.AsMemory(offset, count), cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ImportFromFileAsync_failing_OpenReadAsync_does_not_overwrite_newer_Export_status()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject());

        var client = TestHelpers.CreateAsyncFakeClient((req, _) => req.Verb switch
        {
            RequestVerb.Config => Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }),
            _ => Task.FromResult<Response?>(new Response { Ok = true }),
        });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var openGate = new TaskCompletionSource<Stream>();
        var failingImportFile = FakeStorageFileProxy.Create(
            "broken.json",
            [],
            openRead: () => openGate.Task);

        var importTask = tab.ImportFromFileAsync(failingImportFile);
        await TestHelpers.FlushAsync();

        using var exportMs = new MemoryStream();
        await tab.ExportToStreamAsync(exportMs, "out.json");

        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        Assert.StartsWith("exported ", status.Text);

        openGate.SetException(new IOException("portal read failed"));
        await importTask;

        Assert.StartsWith("exported ", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_SaveAsync_slow_Reload_overlapped_with_TabControl_switch_preserves_saved_status_and_Notes()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var reloadGate = new TaskCompletionSource<Response?>();
        bool gateNextReload = false;
        int tabSwitchConfigCalls = 0;
        bool saving = false;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Reload && gateNextReload)
            {
                gateNextReload = false;
                return reloadGate.Task;
            }
            if (req.Verb == RequestVerb.Config)
            {
                if (saving) tabSwitchConfigCalls++;
                return Task.FromResult<Response?>(new Response
                {
                    Ok = true,
                    Config = TestHelpers.MakeConfig(tmp.Path) with
                    {
                        RuleCount = 1,
                        RulesEnabled = true,
                        Notes = ["Rule 1 regex warning"],
                    },
                });
            }
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new PronunciationsTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Pronunciations", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        gateNextReload = true;
        saving = true;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        // Tab switch during Reload must be blocked by _pendingForceSeq
        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();
        Assert.Equal(0, tabSwitchConfigCalls);

        saving = false;
        reloadGate.SetResult(new Response { Ok = true });
        await TestHelpers.FlushAsync();

        var status = TestHelpers.FindByName<TextBlock>(tab, "Pronunciations status");
        Assert.StartsWith("saved.", status.Text);
        Assert.Contains("Rule 1 regex warning", status.Text);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_ExportToFile_writes_JSON_even_if_statusSeq_advances_during_OpenWriteAsync()
    {
        // #158: OpenWriteAsync opens an existing file with FileMode.Create (truncating it
        // to 0 bytes). Returning early when _statusSeq advances leaves the file empty.
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        tab.RulesForTest.Add(new JsonObject
        {
            ["Match"] = "Tcl",
            ["Replace"] = "tickle",
            ["Enabled"] = true,
            ["WholeWord"] = true,
            ["CaseSensitive"] = true,
            ["Notes"] = "",
        });

        using var ms = new NonClosingMemoryStream();
        await tab.ExportWithOpenWriteAsync(async () =>
        {
            await Task.Yield();
            ms.SetLength(0);
            // Simulate a concurrent Refresh/status update advancing _statusSeq while OpenWriteAsync awaits.
            tab.AdvanceStatusSequenceForTest();
            return ms;
        }, "pronunciations.json");

        Assert.True(ms.Length > 0, "ExportWithOpenWriteAsync must not leave an opened/truncated file at 0 bytes.");
        string json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("\"Tcl\"", json);
        Assert.Contains("\"tickle\"", json);
    }

    private sealed class NonClosingMemoryStream : MemoryStream
    {
        protected override void Dispose(bool disposing) { }
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [AvaloniaFact]
    public void PronunciationsTab_match_hint_explains_literal_default_and_optional_regex()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        string allText = string.Join("\n", TestHelpers.Descendants<TextBlock>(tab).Select(t => t.Text ?? ""));
        Assert.DoesNotContain("Always a regular expression", allText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Literal text by default", allText, StringComparison.Ordinal);
        Assert.Contains("Regular expression", allText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_regex_mode_disables_whole_word_previews_errors_and_round_trips_export_import()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "\\s*\\([^)]*\\)", "Replace": "", "WholeWord": true, "CaseSensitive": true, "IsRegex": true, "Notes": "skip parens" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });
        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var isRegex = TestHelpers.FindByName<CheckBox>(tab, "Regular expression");
        var wholeWord = TestHelpers.Descendants<CheckBox>(tab).Single(c => c.Content?.ToString() == "Whole word");
        var matchBox = TestHelpers.FindByName<TextBox>(tab, "Match: the text to replace");
        var sampleBox = TestHelpers.FindByName<TextBox>(tab, "Sample text to preview the rules on");
        var preview = TestHelpers.FindByName<TextBlock>(tab, "Pronunciation preview output");
        var list = TestHelpers.FindByName<ListBox>(tab, "Pronunciation rules");

        Assert.True(isRegex.IsChecked);
        Assert.False(wholeWord.IsEnabled);
        Assert.Contains("[regex]", list.Items[0]?.ToString() ?? "");

        sampleBox.Text = "Read this (not this) aloud.";
        tab.FlushPreviewDebounceForTest();
        await TestHelpers.FlushAsync();
        Assert.Equal("Read this aloud.", preview.Text);

        // Broken regex surfaces a clear error in the preview instead of silently skipping.
        matchBox.Text = "[unclosed";
        await TestHelpers.FlushAsync();
        tab.FlushPreviewDebounceForTest();
        await TestHelpers.FlushAsync();
        Assert.Contains("cannot apply yet", preview.Text ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("invalid regex", preview.Text ?? "", StringComparison.OrdinalIgnoreCase);

        // Restoring a valid pattern recovers the preview; unchecking regex re-enables Whole word.
        matchBox.Text = @"\s*\([^)]*\)";
        await TestHelpers.FlushAsync();
        tab.FlushPreviewDebounceForTest();
        await TestHelpers.FlushAsync();
        Assert.Equal("Read this aloud.", preview.Text);

        // Export + import preserves IsRegex: true.
        using var ms = new MemoryStream();
        await tab.ExportToStreamAsync(ms, "regex-export.json");
        ms.Position = 0;

        var destTab = new PronunciationsTab(client);
        await destTab.ImportFromStreamAsync(ms, "regex-import.json");
        var imported = Assert.Single(destTab.RulesForTest);
        Assert.True(PronunciationRuleImport.SafeBool(imported, "IsRegex", false));

        isRegex.IsChecked = false;
        await TestHelpers.FlushAsync();
        Assert.True(wholeWord.IsEnabled);
        Assert.False(PronunciationRuleImport.SafeBool(tab.RulesForTest[0], "IsRegex", false));
    }
}
