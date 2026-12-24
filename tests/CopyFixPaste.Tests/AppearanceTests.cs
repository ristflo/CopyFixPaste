using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

/// <summary>The palettes, how a window gets one, and what the theme's controls show with them.</summary>
public sealed partial class AppearanceTests
{
    [GeneratedRegex(@"\{DynamicResource (\w+)\}")]
    private static partial Regex ColourName();

    /// <summary>Text or a mark, the surface it is on, and the contrast WCAG asks for: 4.5 for text, 3 for the edge of a control.</summary>
    private static readonly (string Front, string Back, double AtLeast)[] Pairs =
    [
        ("Text", "WindowBackground", 4.5), ("Text", "Surface", 4.5), ("Text", "ControlFill", 4.5), ("Text", "ControlFillHover", 4.5),
        ("Text", "ControlFillPressed", 4.5), ("Text", "NavHover", 4.5), ("Text", "NavSelected", 4.5), ("Text", "InfoBarBackground", 4.5),
        ("Text", "AccentSoft", 4.5), ("ItemHoverText", "ItemHover", 4.5), ("ItemSelectedText", "ItemSelected", 4.5),
        ("SubtleText", "WindowBackground", 4.5), ("SubtleText", "Surface", 4.5), ("SubtleText", "ControlFill", 4.5),
        ("SubtleText", "ControlFillHover", 4.5), ("SubtleText", "NavSelected", 4.5),
        ("WarningText", "Surface", 4.5), ("WarningText", "WindowBackground", 4.5), ("ErrorText", "Surface", 4.5), ("SuccessText", "Surface", 4.5),
        ("Link", "Surface", 4.5), ("LinkHover", "Surface", 4.5), ("LinkHover", "InfoBarBackground", 4.5), ("BadgeText", "AccentSoft", 4.5),
        ("OnAccent", "Accent", 4.5), ("OnAccent", "AccentHover", 4.5), ("OnAccent", "AccentPressed", 4.5),
        ("InputBorder", "Surface", 3), ("InputBorder", "WindowBackground", 3), ("InputBorderHover", "Surface", 3), ("FocusBorder", "Surface", 3),
        ("FocusBorder", "WindowBackground", 3), ("Accent", "Surface", 3), ("Accent", "NavSelected", 3), ("ChartBarHover", "ChartSlotHover", 3),
        ("ScrollThumb", "Surface", 3),
    ];

    [Theory]
    [InlineData(nameof(Palette.Light))]
    [InlineData(nameof(Palette.Dark))]
    public void Every_palette_is_readable(string name) => UiThread.Run(() =>
    {
        var palette = Appearance.Load(Enum.Parse<Palette>(name));

        var weak = Pairs.Select(p => (p.Front, p.Back, p.AtLeast, Ratio: NotificationTests.Contrast(Colour(palette, p.Front), Colour(palette, p.Back))))
            .Where(p => p.Ratio < p.AtLeast).Select(p => $"{p.Front} on {p.Back}: {p.Ratio:F2}");
        Assert.Empty(weak);
    });

    [Fact]
    public void All_palettes_have_the_same_colours_and_the_windows_use_no_others() => UiThread.Run(() =>
    {
        var light = Names(Palette.Light);
        Assert.Equal(light, Names(Palette.Dark));
        Assert.Equal(light, Names(Palette.HighContrast));

        var used = Directory.EnumerateFiles(Path.Combine(TestPaths.SourceFolder(), "UI"), "*.xaml")
            .SelectMany(file => ColourName().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value)).Distinct().ToList();
        Assert.True(used.Count > 20, $"only {used.Count} colours found");
        Assert.Empty(used.Except(light));

        static List<string> Names(Palette palette) => [.. Appearance.Load(palette).Keys.Cast<string>().Order(StringComparer.Ordinal)];
    });

    [Fact]
    public void A_contrast_theme_comes_before_the_app_mode()
    {
        Assert.Equal(Palette.HighContrast, Appearance.Choose(highContrast: true, dark: true));
        Assert.Equal(Palette.HighContrast, Appearance.Choose(highContrast: true, dark: false));
        Assert.Equal(Palette.Dark, Appearance.Choose(highContrast: false, dark: true));
        Assert.Equal(Palette.Light, Appearance.Choose(highContrast: false, dark: false));
    }

    [Fact]
    public void The_contrast_palette_takes_the_colours_of_Windows() => UiThread.Run(() =>
    {
        var palette = Appearance.Load(Palette.HighContrast);

        Assert.Equal(SystemColors.WindowTextColor, Colour(palette, "Text"));
        Assert.Equal(SystemColors.WindowColor, Colour(palette, "Surface"));
        Assert.Equal(SystemColors.HighlightColor, Colour(palette, "Accent"));
        Assert.Equal(SystemColors.HighlightTextColor, Colour(palette, "OnAccent"));
    });

    [Fact]
    public void An_open_window_changes_its_colours() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        foreach (var palette in new[] { Palette.Dark, Palette.HighContrast, Palette.Light, Palette.Dark })
        {
            int before = w.Resources.MergedDictionaries.Count;
            Appearance.Apply(w, palette);
            SettingsLayoutTests.LayOut(w, w.tabModes);

            Assert.Equal(before, w.Resources.MergedDictionaries.Count); // exchanged, not added
            var colours = Appearance.Load(palette);
            Assert.Equal(Colour(colours, "WindowBackground"), ((SolidColorBrush)w.pnlWindow.Background).Color);
            Assert.Equal(Colour(colours, "Text"), ((SolidColorBrush)w.txtModeName.Foreground).Color);
            Assert.Equal(Colour(colours, "InputBorder"), ((SolidColorBrush)w.txtModeName.BorderBrush).Color);
        }
    });

    [Fact]
    public void The_windows_at_the_pointer_are_dark_and_mark_the_answer_of_Enter() => UiThread.Run(() =>
    {
        var question = new PointerPromptWindow("Send it anyway?", ["Send anyway", "Cancel"], defaultButton: 1, activate: true);
        var popup = new PromptSelectionWindow(new SendPreview("Some text.", "Local model", "notepad", SourceUncertain: false),
            [new ModeChoice("grammar", "Grammar only", "Local model")]);
        Appearance.Apply(question, Palette.Dark); // whatever this computer is set to
        Appearance.Apply(popup, Palette.Dark);
        var dark = Appearance.Load(Palette.Dark);

        var buttons = question.Buttons.Children.OfType<Button>().ToList();
        Assert.Equal(Colour(dark, "ControlFill"), ((SolidColorBrush)buttons[0].Background).Color);
        Assert.Equal(Colour(dark, "Accent"), ((SolidColorBrush)buttons[1].Background).Color);
        Assert.Equal(Colour(dark, "Text"), ((SolidColorBrush)buttons[0].Foreground).Color);
        var mode = Assert.Single(popup.ModeButtons.Children.OfType<Button>());
        Assert.Equal(Colour(dark, "ControlFill"), ((SolidColorBrush)mode.Background).Color);
    });

    [Fact]
    public void The_send_question_has_one_accent_button() => UiThread.Run(() =>
    {
        var window = new ConfirmSendWindow(new SendPreview("Some text.", "Local model", "notepad", SourceUncertain: false));

        var buttons = Descendants((DependencyObject)window.Content).OfType<Button>().ToList();
        Assert.Equal(["_Send", "Cancel"], buttons.Select(b => (string)b.Content));
        Assert.Same(window.FindResource("AccentButton"), buttons[0].Style);
        Assert.Same(window.FindResource(typeof(Button)), buttons[1].Style);
    });

    [Fact]
    public void A_list_row_shows_the_keyboard_focus() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        SettingsLayoutTests.LayOut(w, w.tabModes);

        var row = (ListBoxItem)w.lstModes.ItemContainerGenerator.ContainerFromIndex(0);

        Assert.Same(w.FindResource("FocusRingInside"), row.FocusVisualStyle);
    });

    [Fact]
    public void A_cut_choice_ends_with_an_ellipsis_and_its_tooltip_has_all_of_it() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        w.lstModes.SelectedIndex = 0;
        w.cmbModeModel.Text = "a-model-with-a-name-that-is-much-too-long-for-half-a-column";
        SettingsLayoutTests.LayOut(w, w.tabModes);

        // The editable list shows a text block until it is edited, since a text box can't trim.
        var shown = (TextBlock)w.cmbModeModel.Template.FindName("Shown", w.cmbModeModel);
        Assert.Equal(Visibility.Visible, shown.Visibility);
        Assert.Equal(TextTrimming.CharacterEllipsis, shown.TextTrimming);
        Assert.Equal(w.cmbModeModel.Text, shown.Text);

        FullValueTip.Refresh(w.cmbModeModel);
        Assert.StartsWith(w.cmbModeModel.Text, (string)w.cmbModeModel.ToolTip, StringComparison.Ordinal);
        Assert.EndsWith(HelpTexts.Get("Modes[*].Model")!, (string)w.cmbModeModel.ToolTip, StringComparison.Ordinal);

        Help.SetIsOn(w, false); // the value stays, the help goes
        FullValueTip.Refresh(w.cmbModeModel);
        Assert.Equal(w.cmbModeModel.Text, w.cmbModeModel.ToolTip);

        // A value that fits leaves the tooltip to its row.
        w.cmbModeModel.Text = "short";
        FullValueTip.Refresh(w.cmbModeModel);
        Assert.Null(w.cmbModeModel.ToolTip);

        // A list that can't be edited trims the chosen entry.
        Assert.Equal(TextTrimming.CharacterEllipsis,
            VisualDescendants(w.cmbModeLength).OfType<TextBlock>().Single(t => t.Name != "Shown" && t.Text == "About the same as the text").TextTrimming);
    });

    [Fact]
    public void Page_names_fit_when_selected_and_marked() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        foreach (var tab in w.tabs.Items.Cast<TabItem>())
        {
            SettingRow.SetHasNotice(tab, true);
            SettingsLayoutTests.LayOut(w, tab);
            var name = VisualDescendants(tab).OfType<TextBlock>().Single(t => t.Text == (string)tab.Header);
            var needed = new TextBlock { Text = name.Text, FontFamily = name.FontFamily, FontSize = name.FontSize, FontWeight = name.FontWeight };
            needed.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            Assert.Equal(FontWeights.SemiBold, name.FontWeight);
            var room = ((FrameworkElement)VisualTreeHelper.GetParent(name)).ActualWidth;
            Assert.True(room >= needed.DesiredSize.Width, $"\"{name.Text}\" needs {needed.DesiredSize.Width} DIP and has {room}");
        }
    });

    private static Color Colour(ResourceDictionary palette, string name) => ((SolidColorBrush)palette[name]).Color;

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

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
