using System.Net;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

/// <summary>
/// Builds each window without showing it. Building one loads its XAML, so a wrong resource, style or
/// control name fails here instead of when the window is first opened.
/// </summary>
public class WindowTests
{
    private static readonly SendPreview Preview = new("Some text.", "Local model (running model)", "notepad", SourceUncertain: true);

    [Fact]
    public void Settings_window_lists_every_level_and_provider() => OnUiThread(() =>
    {
        using var http = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var credentials = new MemoryCredentialStore();
        using var registry = new TestRegistry();
        var window = new SettingsWindow(credentials, new ProviderRouter(credentials, http), _ => [],
            new StartupRegistration(registry.Root, @"C:\Apps\CopyFixPaste.exe"));

        Assert.Equal(PromptLevels.All.Select(level => level.Label), Texts(window.cmbDefaultLevel));
        Assert.Equal(PromptLevels.All.Select(level => level.Label),
            new[] { window.lblPromptA, window.lblPromptB, window.lblPromptC, window.lblPromptD }.Select(label => (string)label.Content));
        Assert.Equal([Providers.Local, Providers.ClaudeCli, Providers.AntigravityCli, Providers.Gemini, Providers.Anthropic], Tags(window.cmbProvider));
        Assert.Equal(SelectionModes.All.Order(), Tags(window.cmbSelectionMode).Order());

        // A new install starts with the documented defaults selected.
        Assert.Equal(Settings.DefaultProvider, ((ComboBoxItem)window.cmbProvider.SelectedItem).Tag);
        Assert.Equal(Settings.DefaultLevel, ((ComboBoxItem)window.cmbDefaultLevel.SelectedItem).Tag);
        Assert.NotNull(window.Icon);
        Assert.False(window.chkStartWithWindows.IsChecked);
        Assert.Equal($"CopyFixPaste {AppInfo.Version}. Copyright © 2026 ristflo. Free software under the MIT License.", window.txtAbout.Text);
        Assert.Equal(new Uri("https://github.com/ristflo/CopyFixPaste"), window.lnkRepository.NavigateUri);
    });

    [Fact]
    public void Level_popup_has_one_button_per_level() => OnUiThread(() =>
    {
        var window = new PromptSelectionWindow(Preview);

        var buttons = window.LevelButtons.Children.OfType<Button>().ToList();
        Assert.Equal(PromptLevels.All.Select(level => level.Id), buttons.Select(button => (string)button.Tag));
        Assert.Equal(PromptLevels.All.Select(level => "_" + level.Label), buttons.Select(button => (string)button.Content));
        Assert.Equal(Visibility.Visible, window.UncertainText.Visibility);
    });

    [Fact]
    public void Confirm_window_names_the_length_the_source_and_the_provider() => OnUiThread(() =>
    {
        var window = new ConfirmSendWindow(Preview);

        Assert.Equal("Send 10 characters from notepad to Local model (running model)?", window.HeaderText.Text);
        Assert.Equal(Visibility.Visible, window.WarningText.Visibility);
        Assert.Equal(Preview.Text, window.PreviewBox.Text);
        Assert.NotNull(window.Icon);
    });

    private static IEnumerable<string> Texts(ComboBox box) => box.Items.Cast<ComboBoxItem>().Select(item => (string)item.Content);

    private static IEnumerable<string> Tags(ComboBox box) => box.Items.Cast<ComboBoxItem>().Select(item => (string)item.Tag);

    /// <summary>WPF controls need a single-threaded apartment; xunit's own threads are not one.</summary>
    private static void OnUiThread(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                test();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
