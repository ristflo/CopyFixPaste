using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using CopyFixPaste.Configuration;

namespace CopyFixPaste.Tests;

/// <summary>Save is shown only while there is something it can save; Cancel reads Close while nothing would be lost.</summary>
public sealed class SettingsSaveButtonTests
{
    [Fact]
    public void Save_shows_while_something_changed_and_goes_when_the_change_is_undone() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        AssertNothingToSave(w);

        var url = w.txtLocalUrl.Text;
        w.txtLocalUrl.Text = "http://127.0.0.1:8081/v1";
        Idle();
        AssertCanSave(w);

        w.txtLocalUrl.Text = url;
        Idle();
        AssertNothingToSave(w);

        // A typed API key and a Windows setting are changes too.
        w.pwdGemini.Password = "gemini-key";
        Idle();
        AssertCanSave(w);
        w.pwdGemini.Password = "";
        w.chkStartWithWindows.IsChecked = true;
        Idle();
        AssertCanSave(w);
    });

    [Fact]
    public void A_change_that_cannot_be_saved_hides_Save_and_the_status_line_says_why() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        w.txtThreshold.Text = "many";
        Idle();
        Assert.Equal(Visibility.Collapsed, w.btnSave.Visibility);
        Assert.Equal("Cancel", w.btnCancel.Content); // closing would still lose the edit
        Assert.Equal(CaptureSettings.CharacterLimitError, w.txtStatus.Text);

        w.txtThreshold.Text = "2500";
        Idle();
        AssertCanSave(w);
        Assert.Equal("", w.txtStatus.Text);

        // An API provider without a key can't be saved until one is typed.
        Select(w.cmbProvider, ProviderIds.Anthropic);
        Idle();
        Assert.Equal(Visibility.Collapsed, w.btnSave.Visibility);
        Assert.Contains("Enter an API key for Claude API", w.txtStatus.Text, StringComparison.Ordinal);
        w.pwdAnthropic.Password = "sk-ant-test";
        Idle();
        AssertCanSave(w);
        Assert.Equal("", w.txtStatus.Text);
    });

    [Fact]
    public void A_message_of_the_window_stays_until_the_next_change() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(readOnlyWindowsSettings: true);
        var w = h.Window;

        w.chkWindowsHistory.IsChecked = true;
        Idle();
        Click(w.btnSave); // the settings are saved, the Windows setting can't be written
        Idle();
        Assert.Contains("could not be changed", w.txtStatus.Text, StringComparison.Ordinal);

        w.txtLocalUrl.Text = "http://127.0.0.1:8081/v1";
        Idle();
        Assert.Equal("", w.txtStatus.Text);
        AssertCanSave(w);
    });

    [Fact]
    public void State_the_app_writes_while_the_window_is_open_is_no_change() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.Modes[0].Name = "My grammar");
        var w = h.Window;

        h.Clock.Now += TimeSpan.FromMinutes(5);
        h.Store.SaveState(c => c.Updates.LastCheck = h.Clock.GetLocalNow());
        h.Store.SaveState(c => c.Updates.SkippedVersion = "9.9");
        w.RefreshSaveButton();

        AssertNothingToSave(w);
        Assert.False(w.HasAnyChange());
        w.Close();
        Assert.Equal(0, h.DiscardQuestions);
    });

    [Fact]
    public void Settings_that_are_not_in_their_file_yet_can_be_saved_without_a_change() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(beforeOpen: harness => harness.Store.UseDefaultsInMemory());
        var w = h.Window;

        Assert.Equal(Visibility.Visible, w.btnSave.Visibility);
        Assert.Equal("Close", w.btnCancel.Content); // nothing the user changed would be lost
        Click(w.btnSave);
        Assert.True(File.Exists(h.Store.FilePath));
        Assert.False(h.Store.WaitsForSave);
    });

    [Fact]
    public void Ctrl_S_saves_only_when_something_changed() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        ApplicationCommands.Save.Execute(null, w);
        Assert.False(File.Exists(h.Store.FilePath)); // nothing written

        w.txtThreshold.Text = "2500";
        ApplicationCommands.Save.Execute(null, w);
        Assert.Equal(2500, h.Reload().Capture.CharacterLimit);
    });

    /// <summary>Runs what the dispatcher has queued, as the window would when idle.</summary>
    private static void Idle() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static void AssertNothingToSave(SettingsWindow w)
    {
        Assert.Equal(Visibility.Collapsed, w.btnSave.Visibility);
        Assert.Equal("Close", w.btnCancel.Content);
    }

    private static void AssertCanSave(SettingsWindow w)
    {
        Assert.Equal(Visibility.Visible, w.btnSave.Visibility);
        Assert.Equal("Cancel", w.btnCancel.Content);
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Select(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.Cast<ComboBoxItem>().Single(item => (string)item.Tag == tag);
}
