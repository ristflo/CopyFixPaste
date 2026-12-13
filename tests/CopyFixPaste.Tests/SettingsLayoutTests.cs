using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CopyFixPaste.Configuration;

namespace CopyFixPaste.Tests;

/// <summary>
/// The Settings window laid out at its minimum client size (680 × 480 outside, about 664 × 441 inside) with the info
/// bar showing, so warnings, badges and long labels are checked where space is tightest.
/// </summary>
public sealed class SettingsLayoutTests
{
    private const double MinimumClientWidth = 664;
    private const double MinimumClientHeight = 441;

    [Fact]
    public void Mode_editor_keeps_room_for_the_prompt_with_warnings_and_a_badge() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config =>
        {
            config.ChangeNotices = [new("Modes[*].SelectionShortcut", "The level shortcuts were cleared.", SettingsHarness.Now)];
            config.Modes[0].SelectionShortcut = "Ctrl+Alt+W";
            config.Modes[0].ClipboardShortcut = "Win+V";
        });
        var w = h.Window;
        w.lstModes.SelectedIndex = 0;
        LayOut(w, w.tabModes);

        Assert.Equal(Visibility.Visible, w.infoBar.Visibility);
        Assert.NotEqual("", w.warnModeSelection.Text);
        Assert.NotEqual("", w.warnModeClipboard.Text);
        Assert.True(w.txtModePrompt.ActualHeight >= 56, $"the prompt is {w.txtModePrompt.ActualHeight} DIP high");
        Assert.True(Bottom(w.txtModePrompt, w) <= Top(w.cmbModeProvider, w), "the prompt overlaps the provider field");

        // A long warning stays on one line; its full text is the tooltip.
        Assert.Equal(TextWrapping.NoWrap, w.warnModeSelection.TextWrapping);
        Assert.Equal(w.warnModeSelection.Text, w.warnModeSelection.ToolTip);

        var badge = TopBadge(Row(w, "Modes[*].SelectionShortcut"));
        Assert.Equal(Visibility.Visible, badge.Visibility);
        Assert.Null(LayoutInformation.GetLayoutClip(badge));
        Assert.True(Fits(badge), "the Updated badge is cut");
    });

    [Fact]
    public void Main_shortcut_row_fits_with_its_badge() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config =>
            config.ChangeNotices = [new("Shortcuts.MainShortcutBehavior", "\"Default level\" is now …", SettingsHarness.Now)]);
        var w = h.Window;
        LayOut(w, w.tabShortcuts);

        var row = Row(w, "Shortcuts.MainShortcutBehavior");
        Assert.Equal(ShortcutTexts.MainBehaviorLabel, row.Label);
        Assert.True(row.LabelOnTop);
        Assert.True(Fits(w.rdoAskWithPopup), "\"Ask with the popup\" is cut");
        Assert.True(Fits(w.rdoUseDefaultMode));
        Assert.True(Fits(w.rdoWaitForKey));
        Assert.Null(LayoutInformation.GetLayoutClip(TopBadge(row)));
        Assert.True(Fits(TopBadge(row)));
    });

    [Fact]
    public void The_second_key_leaves_room_for_the_prompt_and_the_overview() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config =>
        {
            config.ChangeNotices = [new("Modes[*].SelectionShortcut", "The level shortcuts were cleared.", SettingsHarness.Now)];
            config.Shortcuts.MainShortcutBehavior = MainShortcutBehavior.SecondKey;
            config.Modes[0].SelectionShortcut = "Ctrl+Alt+W";
            config.Modes[0].SecondKey = "Ctrl+Shift+Alt+W";
        });
        var w = h.Window;
        w.lstModes.SelectedIndex = 0;
        LayOut(w, w.tabModes);

        Assert.True(w.txtModePrompt.ActualHeight >= 56, $"the prompt is {w.txtModePrompt.ActualHeight} DIP high");
        Assert.True(Bottom(w.txtModePrompt, w) <= Top(w.cmbModeProvider, w), "the prompt overlaps the provider field");
        Assert.True(Bottom(w.txtModeSecondKey, w) <= Bottom(w.modeEditor, w), "the second key is cut");

        LayOut(w, w.tabShortcuts);
        Assert.True(Fits(w.txtSecondKeyWait));
        Assert.True(w.lstOverview.IsArrangeValid);
        var viewport = (FrameworkElement)VisualTreeHelper.GetParent(w.lstOverview);
        Assert.True(viewport.ActualHeight >= 40, $"the overview is {viewport.ActualHeight} DIP high");
    });

    /// <summary>Lays the window's content out at the given client size with <paramref name="tab"/> showing.</summary>
    internal static void LayOut(SettingsWindow w, TabItem tab, double width = MinimumClientWidth, double height = MinimumClientHeight)
    {
        w.tabs.SelectedItem = tab;
        var root = (FrameworkElement)w.Content;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    /// <summary>The element got at least the width it asked for (DesiredSize includes the margin, ActualWidth doesn't).</summary>
    private static bool Fits(FrameworkElement element) =>
        element.ActualWidth + element.Margin.Left + element.Margin.Right >= element.DesiredSize.Width - 0.5;

    private static Border TopBadge(SettingRow row) => (Border)row.Template.FindName("TopBadge", row);

    private static double Top(FrameworkElement element, SettingsWindow w) =>
        element.TransformToAncestor((Visual)w.Content).Transform(new Point(0, 0)).Y;

    private static double Bottom(FrameworkElement element, SettingsWindow w) => Top(element, w) + element.ActualHeight;

    private static SettingRow Row(DependencyObject root, string key) =>
        Descendants(root).OfType<SettingRow>().Single(row => Help.GetKey(row) == key);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
