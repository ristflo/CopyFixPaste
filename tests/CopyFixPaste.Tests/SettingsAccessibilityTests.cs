using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

/// <summary>What a screen reader gets from the Settings window and the mode popup, and the order Tab follows.</summary>
public sealed class SettingsAccessibilityTests
{
    [Fact]
    public void Every_input_and_button_has_a_spoken_name() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        var unnamed = new List<string>();
        foreach (var tab in w.tabs.Items.Cast<TabItem>())
        {
            SettingsLayoutTests.LayOut(w, tab);
            foreach (var control in VisualDescendants((DependencyObject)w.Content).OfType<Control>())
            {
                // Template parts (a combo box's text box, a scroll bar's buttons) are spoken through their owner.
                if (control is not (Button or TextBox or PasswordBox or ComboBox) || control.TemplatedParent is not null) continue;
                var name = UIElementAutomationPeer.CreatePeerForElement(control).GetName();
                if (!name.Any(char.IsLetter)) unnamed.Add($"{tab.Name}: {control.GetType().Name} {control.Name} \"{name}\"");
            }
        }

        Assert.Empty(unnamed);
    });

    [Fact]
    public void Rows_name_their_input_and_help_texts_are_spoken() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        Assert.Equal("Model", AutomationProperties.GetName(w.cmbModeModel));
        Assert.Equal("Selection shortcut", AutomationProperties.GetName(w.txtModeSelection));
        Assert.Equal("Clear shortcut", AutomationProperties.GetName(ClearButtonOf(w.txtModeSelection)));
        Assert.Equal(HelpTexts.Get("Modes[*].Prompt"), AutomationProperties.GetHelpText(w.txtModePrompt));
        Assert.Equal(HelpTexts.Get("Modes.Add"), AutomationProperties.GetHelpText(w.btnAddMode));
    });

    [Fact]
    public void List_items_are_spoken_by_name() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        var modes = w.lstModes.Items.Cast<ModeListItem>().ToList();
        Assert.Equal(modes.Select(item => item.Mode.Name), modes.Select(item => item.ToString().Split(", ")[0]));
        Assert.Contains(modes, item => item.ToString().EndsWith(", default mode", StringComparison.Ordinal));
        var providers = w.lstProviders.Items.Cast<ProviderListItem>().ToList();
        Assert.Equal("Local model, default", providers.Single(p => p.Badge.Length > 0).ToString());
        Assert.Equal("Claude API", providers.Single(p => p.Name == "Claude API").ToString());
    });

    [Fact]
    public void Statistics_chart_is_an_image_with_its_current_name() => UiThread.Run(() =>
    {
        var chart = new StatisticsChart();
        chart.SetData([new ChartBar(3, "Mon", "Monday" + Environment.NewLine + "3 rewrites")], "No rewrites yet.");

        var peer = UIElementAutomationPeer.CreatePeerForElement(chart);
        Assert.NotNull(peer);
        Assert.Equal(AutomationControlType.Image, peer.GetAutomationControlType());
        Assert.Equal("Chart. Use the arrow keys to read each column.", peer.GetName());

        chart.SetHover(0);
        Assert.Equal("Monday. 3 rewrites", peer.GetName());
    });

    [Fact]
    public void Mode_popup_buttons_say_the_key_the_mode_and_the_provider() => UiThread.Run(() =>
    {
        var window = new PromptSelectionWindow(new SendPreview("Some text.", "Local model", "notepad", SourceUncertain: false),
            [new ModeChoice("grammar", "Grammar only", "Local model · running model"), new ModeChoice("gloss", "Gloss", "Gemini")]);

        var names = window.ModeButtons.Children.OfType<Button>().Select(AutomationProperties.GetName);
        Assert.Equal(["1 Grammar only, Local model · running model", "2 Gloss, Gemini"], names);
    });

    [Fact]
    public void Tab_follows_the_visual_order_in_the_mode_editor() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        w.lstModes.SelectedIndex = 0;
        w.txtModePrompt.Text = "Fix the typos."; // so that "Restore default prompt" is enabled

        var order = TabOrder(w, w.tabModes, w.txtModeName, 7);

        Assert.Equal([w.txtModeName, w.chkDefaultMode, w.txtModePrompt, w.btnRestorePrompt, w.cmbModeProvider, w.cmbModeModel, w.cmbModeThinking], order);
    });

    [Fact]
    public void Tab_reaches_a_recorder_before_its_clear_button_and_the_page_before_save() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        var order = TabOrder(w, w.tabShortcuts, w.txtSelectionHotkey, 3);
        Assert.Equal([w.txtSelectionHotkey, ClearButtonOf(w.txtSelectionHotkey), w.txtClipboardHotkey], order);

        // After the provider's fields, Tab goes to Check connection, then to Close while nothing changed, and to Save
        // once something did.
        w.lstProviders.SelectedIndex = 0;
        order = TabOrder(w, w.tabProviders, w.txtLocalUrl, 4);
        Assert.Equal([w.txtLocalUrl, w.cmbLocalModel, w.btnCheck, w.btnCancel], order);

        w.txtLocalUrl.Text = "http://127.0.0.1:8081/v1";
        w.RefreshSaveButton();
        order = TabOrder(w, w.tabProviders, w.txtLocalUrl, 4);
        Assert.Equal([w.txtLocalUrl, w.cmbLocalModel, w.btnCheck, w.btnSave], order);
    });

    // ---------------- Helpers ----------------

    /// <summary>
    /// The elements Tab visits from <paramref name="start"/>, found with WPF's own tab navigation without moving the
    /// keyboard focus: the window's content is hosted in a hidden HwndSource (never shown or activated, so no other
    /// window loses focus), and each step asks KeyboardNavigation's internal GetNextTab what Navigate would for Tab.
    /// An editable combo box's text box is reported as the combo box.
    /// </summary>
    private static List<DependencyObject> TabOrder(SettingsWindow w, TabItem tab, DependencyObject start, int count)
    {
        w.tabs.SelectedItem = tab;
        var content = (FrameworkElement)w.Content;
        w.Content = null;
        var host = new Border { Child = content, Width = 744, Height = 501 };
        host.Resources.MergedDictionaries.Add(w.Resources);
        using var source = new HwndSource(new HwndSourceParameters("CopyFixPaste tab order test") { WindowStyle = 0, Width = 744, Height = 501 })
        {
            RootVisual = host,
        };
        try
        {
            host.UpdateLayout();
            const BindingFlags Internal = BindingFlags.NonPublic | BindingFlags.Instance;
            var type = typeof(KeyboardNavigation);
            var navigation = type.GetProperty("Current", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            type.GetField("_navigationProperty", Internal)!.SetValue(navigation, KeyboardNavigation.TabNavigationProperty);
            var groupParent = type.GetMethod("GetGroupParent", Internal, [typeof(DependencyObject), typeof(bool)])!;
            var next = type.GetMethod("GetNextTab", Internal, [typeof(DependencyObject), typeof(DependencyObject), typeof(bool)])!;
            var order = new List<DependencyObject> { start };
            var current = start;
            while (order.Count < count)
            {
                current = (DependencyObject)next.Invoke(navigation, [current, groupParent.Invoke(navigation, [current, true]), false])!;
                order.Add(current is TextBox { TemplatedParent: ComboBox combo } ? combo : current);
            }
            return order;
        }
        finally
        {
            source.RootVisual = null;
            host.Child = null;
            w.Content = content;
        }
    }

    private static Button ClearButtonOf(TextBox recorder) => ((DockPanel)recorder.Parent).Children.OfType<Button>().Single();

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in VisualDescendants(child)) yield return nested;
        }
    }
}
