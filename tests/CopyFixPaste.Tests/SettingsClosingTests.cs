using System.Windows;
using System.Windows.Input;
using CopyFixPaste.Configuration;

namespace CopyFixPaste.Tests;

/// <summary>Closing Settings: the question about unsaved changes, and bringing the window back.</summary>
public sealed class SettingsClosingTests
{
    [Fact]
    public void Without_changes_it_closes_without_asking() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(_ => { });
        bool closed = false;
        h.Window.Closed += (_, _) => closed = true;

        Assert.False(h.Window.HasAnyChange());
        h.Window.Close();

        Assert.True(closed);
        Assert.Equal(0, h.DiscardQuestions);
    });

    [Fact]
    public void A_changed_prompt_is_kept_when_the_user_keeps_editing() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(_ => { });
        bool closed = false;
        h.Window.Closed += (_, _) => closed = true;
        h.Window.lstModes.SelectedIndex = 0;
        h.Window.txtModePrompt.Text = "A new prompt.";
        h.DiscardAnswer = false;

        h.Window.Close();

        Assert.False(closed);
        Assert.Equal(1, h.DiscardQuestions);
        Assert.Equal("A new prompt.", h.Window.txtModePrompt.Text);

        h.DiscardAnswer = true;
        h.Window.Close();
        Assert.True(closed);
        Assert.Equal(2, h.DiscardQuestions);
        Assert.NotEqual("A new prompt.", h.Reload().Modes[0].Prompt); // discarded, not saved
    });

    [Fact]
    public void A_typed_key_and_a_changed_windows_box_count_as_changes() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(_ => { });

        h.Window.pwdAnthropic.Password = "sk-ant-typed";
        Assert.True(h.Window.HasAnyChange());
        h.Window.pwdAnthropic.Password = "";
        Assert.False(h.Window.HasAnyChange());

        h.Window.chkStartWithWindows.IsChecked = !h.Window.chkStartWithWindows.IsChecked;
        Assert.True(h.Window.HasAnyChange());
    });

    [Fact]
    public void Closing_without_asking_never_asks() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(_ => { });
        bool closed = false;
        h.Window.Closed += (_, _) => closed = true;
        h.Window.txtModePrompt.Text = "A new prompt.";

        h.Window.CloseWithoutAsking();

        Assert.True(closed);
        Assert.Equal(0, h.DiscardQuestions);
    });

    [Fact]
    public void Saving_closes_without_asking() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(_ => { });
        bool closed = false;
        h.Window.Closed += (_, _) => closed = true;
        h.Window.lstModes.SelectedIndex = 0;
        h.Window.txtModePrompt.Text = "A saved prompt.";

        h.Window.btnSave.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

        Assert.True(closed);
        Assert.Equal(0, h.DiscardQuestions);
        Assert.Equal("A saved prompt.", h.Reload().Modes[0].Prompt);
    });

    [Fact]
    public void Esc_is_the_windows_while_the_changes_list_is_closed_and_the_toggle_follows_the_list() => UiThread.Run(() =>
    {
        // A popup opens only in a shown window, so opening it and Esc while it is open are manual steps (PROGRESS).
        using var h = new SettingsHarness(config => config.ChangeNotices = [new("Interface.HoverHelp", "New.", SettingsHarness.Now)]);

        Assert.False(h.Window.ClosePopupOnEscape(Key.Escape));
        Assert.False(h.Window.ClosePopupOnEscape(Key.Enter));
        var binding = System.Windows.Data.BindingOperations.GetBinding(h.Window.btnShowChanges,
            System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty);
        Assert.Equal("changesPopup", binding.ElementName);
        Assert.Equal("IsOpen", binding.Path.Path);
        Assert.Equal(System.Windows.Data.BindingMode.TwoWay, binding.Mode);
    });

    [Fact]
    public void A_minimized_window_is_brought_back() => UiThread.Run(() =>
    {
        var window = new Window { ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        window.WindowState = WindowState.Minimized;

        App.BringToFront(window);

        Assert.Equal(WindowState.Normal, window.WindowState);
        window.Close();
    });
}
