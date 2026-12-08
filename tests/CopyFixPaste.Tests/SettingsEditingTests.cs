using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

/// <summary>The recorder's life cycle, import and reset, deleting and moving modes, and hover help on every control.</summary>
public sealed class SettingsEditingTests
{
    [Fact]
    public void A_recorder_suspends_the_shortcuts_only_while_it_has_the_focus() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        Focus(w.txtSelectionHotkey, got: true);
        Assert.True(h.Hotkeys.IsSuspended);
        Assert.Empty(h.Registrar.Registered); // so the keys pressed reach the recorder
        Focus(w.txtSelectionHotkey, got: false);
        Assert.False(h.Hotkeys.IsSuspended);
        Assert.Equal(ShortcutSettings.DefaultRewriteSelection, w.txtSelectionHotkey.Text); // the old keys are shown again

        Focus(w.txtSelectionHotkey, got: true);
        typeof(Window).GetMethod("OnDeactivated", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, [EventArgs.Empty]);
        Assert.False(h.Hotkeys.IsSuspended); // another window took over

        Focus(w.txtClipboardHotkey, got: true);
        Assert.True(h.Hotkeys.IsSuspended);
        w.Close();
        Assert.False(h.Hotkeys.IsSuspended);
        Assert.Equal(2, h.Registrar.Registered.Count);
    });

    [Fact]
    public void Import_keeps_the_files_history_and_merges_the_notices() => UiThread.Run(() =>
    {
        var created = SettingsHarness.Now.AddDays(-100);
        var upgrade = new UpgradeRecord(3, 4, SettingsHarness.Now.AddDays(-1), "2.0");
        var ownNotice = new ChangeNotice("Shortcuts.RewriteSelection", "Own notice.", SettingsHarness.Now.AddHours(-1));
        using var h = new SettingsHarness(config =>
        {
            config.CreatedAt = created;
            config.CreatedWithApp = "1.1";
            config.UpgradeHistory = [upgrade];
            config.ChangeNotices = [ownNotice];
        });
        var w = h.Window;
        using var temp = new TempFolder();
        var file = Path.Combine(temp.Path, "exported.jsonc");
        var other = AppConfig.CreateDefault();
        other.Modes[0].Name = "Imported grammar";
        other.CreatedAt = SettingsHarness.Now.AddDays(-5);
        other.UpgradeHistory = [new UpgradeRecord(1, 2, SettingsHarness.Now.AddDays(-5), "1.9")];
        other.ChangeNotices = [new ChangeNotice("Providers.Default", "Imported notice.", SettingsHarness.Now.AddHours(-2))];
        File.WriteAllText(file, ConfigFormat.Serialize(other, programPath: null));

        w.ImportFrom(file);

        Assert.Equal("Imported grammar", w.lstModes.Items.Cast<ModeListItem>().First().Name);
        Assert.Contains("Imported exported.jsonc", w.txtStatus.Text, StringComparison.Ordinal);
        w.btnSave.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var saved = h.Reload();
        Assert.Equal("Imported grammar", saved.Modes[0].Name);
        Assert.Equal(created, saved.CreatedAt);
        Assert.Equal("1.1", saved.CreatedWithApp);
        Assert.Equal([upgrade], saved.UpgradeHistory);
        Assert.Equal(["Own notice.", "Imported notice."], saved.ChangeNotices.Select(n => n.Message));
    });

    [Fact]
    public void An_unreadable_import_changes_nothing() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        using var temp = new TempFolder();
        var file = Path.Combine(temp.Path, "broken.jsonc");
        File.WriteAllText(file, "{ not json");

        w.ImportFrom(file);

        Assert.Contains("could not be read", w.txtStatus.Text, StringComparison.Ordinal);
        Assert.False(w.HasAnyChange());
    });

    [Fact]
    public void Reset_loads_the_defaults_and_keeps_the_files_history() => UiThread.Run(() =>
    {
        var created = SettingsHarness.Now.AddDays(-100);
        using var h = new SettingsHarness(config =>
        {
            config.CreatedAt = created;
            config.Modes[0].Name = "My grammar";
        });
        var w = h.Window;

        w.LoadDefaults();

        Assert.Equal(DefaultModes.Create().Select(m => m.Name), w.lstModes.Items.Cast<ModeListItem>().Select(i => i.Name));
        w.btnSave.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var saved = h.Reload();
        Assert.Equal(created, saved.CreatedAt);
        Assert.Equal(DefaultModes.Create()[0].Name, saved.Modes[0].Name);
    });

    [Fact]
    public void Deleting_a_mode_asks_first_and_the_default_mode_moves_to_the_first() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        var defaultIndex = w.lstModes.Items.Cast<ModeListItem>().ToList().FindIndex(i => i.Mode.Id == DefaultModes.ImproveId);
        w.lstModes.SelectedIndex = defaultIndex;

        h.DeleteAnswer = false;
        w.btnDeleteMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal("Delete the mode \"Improve text\"? Nothing changes until you save. \"Grammar only\" becomes the default mode.",
            Assert.Single(h.DeleteQuestions));
        Assert.Equal(4, w.lstModes.Items.Count);

        h.DeleteAnswer = true;
        w.btnDeleteMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(3, w.lstModes.Items.Count);
        Assert.Equal(defaultIndex, w.lstModes.SelectedIndex); // the next mode
        Assert.Equal("Grammar only, default mode", w.lstModes.Items[0].ToString());

        w.btnSave.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var saved = h.Reload();
        Assert.DoesNotContain(saved.Modes, m => m.Id == DefaultModes.ImproveId);
        Assert.Equal(DefaultModes.GrammarId, saved.Shortcuts.DefaultModeId);
    });

    [Fact]
    public void Deleting_another_mode_does_not_mention_the_default() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        w.lstModes.SelectedIndex = 0; // Grammar only; Improve text is the default

        w.btnDeleteMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.Equal("Delete the mode \"Grammar only\"? Nothing changes until you save.", Assert.Single(h.DeleteQuestions));
    });

    [Fact]
    public void The_chart_follows_the_statistics_switch_at_once() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(c => c.Statistics.Enabled = false);
        h.Statistics.LoadAsync().GetAwaiter().GetResult();
        var w = h.Window;
        w.tabs.SelectedItem = w.tabStatistics;
        var chart = (StatisticsChart)w.statisticsHost.Children[0];
        Assert.Contains("Statistics are off", System.Windows.Automation.AutomationProperties.GetName(chart), StringComparison.Ordinal);

        w.chkStatistics.IsChecked = true;

        Assert.Contains("No rewrites in this period yet", System.Windows.Automation.AutomationProperties.GetName(chart), StringComparison.Ordinal);
    });

    [Fact]
    public void The_last_mode_cant_be_deleted() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.Modes = [config.Modes[0]]);
        var w = h.Window;
        w.lstModes.SelectedIndex = 0;

        Assert.False(w.btnDeleteMode.IsEnabled);
        w.btnDeleteMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Empty(h.DeleteQuestions);
        Assert.Single(w.lstModes.Items);
    });

    [Fact]
    public void Dragging_a_mode_moves_it_and_keeps_it_selected() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        w.MoveModeTo(3, 0);

        Assert.Equal(0, w.lstModes.SelectedIndex);
        Assert.Equal("Generate prompt", w.txtModeName.Text);
        Assert.False(w.btnModeUp.IsEnabled);
        w.btnSave.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(["Generate prompt", "Grammar only", "Improve text", "Professional rewrite"], h.Reload().Modes.Select(m => m.Name));
    });

    [Fact]
    public void Every_control_on_a_page_has_hover_help() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        var missing = new List<string>();
        foreach (var tab in w.tabs.Items.Cast<TabItem>())
        {
            foreach (var control in LogicalDescendants(tab).OfType<Control>())
            {
                if (control is not (ButtonBase or ComboBox or TextBox or PasswordBox)) continue;
                if (!HasHelp(control, tab)) missing.Add($"{tab.Name}: {control.GetType().Name} {control.Name}");
            }
        }

        Assert.Empty(missing);
    });

    // ---------------- Helpers ----------------

    /// <summary>Raises the keyboard focus events the recorder listens to, without moving the real focus.</summary>
    private static void Focus(TextBox box, bool got) => box.RaiseEvent(
        new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, got ? null : box, got ? box : null)
        {
            RoutedEvent = got ? Keyboard.GotKeyboardFocusEvent : Keyboard.LostKeyboardFocusEvent,
        });

    private static bool HasHelp(DependencyObject element, TabItem tab)
    {
        for (var current = element; current is not null && current != tab; current = LogicalTreeHelper.GetParent(current))
            if (Help.GetKey(current) is not null || Help.GetText(current) is not null) return true;
        return false;
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in LogicalDescendants(child)) yield return nested;
        }
    }
}
