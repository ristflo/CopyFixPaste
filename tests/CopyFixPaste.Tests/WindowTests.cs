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
    public void Mode_popup_has_one_button_per_mode_with_its_provider() => OnUiThread(() =>
    {
        ModeChoice[] modes =
        [
            new("grammar", "Grammar only", "Local model · running model"),
            new("improve", "Improve text", "Claude API · claude-haiku-5-5 · thinking low"),
            new("m-000001", "Gloss", "Gemini · gemini-3.8-flash"),
        ];
        var window = new PromptSelectionWindow(Preview, modes);

        var buttons = window.ModeButtons.Children.OfType<Button>().ToList();
        Assert.Equal(modes.Select(mode => mode.Id), buttons.Select(button => (string)button.Tag));
        var contents = buttons.Select(button => (StackPanel)button.Content).ToList();
        Assert.Equal(modes.Select(mode => mode.ProviderLabel), contents.Select(panel => ((TextBlock)panel.Children[1]).Text));
        // The digit, then the name with its first free letter underlined: G, I, and L for "Gloss".
        Assert.Equal(["1  Grammar only", "2  Improve text", "3  Gloss"],
            contents.Select(panel => new System.Windows.Documents.TextRange(((TextBlock)panel.Children[0]).ContentStart,
                ((TextBlock)panel.Children[0]).ContentEnd).Text));
        Assert.Equal(Visibility.Visible, window.UncertainText.Visibility);
    });

    [Fact]
    public void Pointer_prompt_shows_its_message_and_buttons() => OnUiThread(() =>
    {
        var window = new PointerPromptWindow("The result is much shorter.", ["Paste anyway", "Copy only", "Discard"]);

        Assert.Equal("The result is much shorter.", window.MessageText.Text);
        Assert.Equal(["Paste anyway", "Copy only", "Discard"], window.Buttons.Children.OfType<Button>().Select(button => (string)button.Content));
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

    [Fact]
    public void The_popup_preview_never_cuts_an_emoji_in_half()
    {
        var text = new string('a', 299) + "😀" + "tail"; // the emoji's two halves are characters 300 and 301

        Assert.Equal(new string('a', 299) + "…", PromptSelectionWindow.Preview(text));
        Assert.Equal(new string('b', 300) + "…", PromptSelectionWindow.Preview(new string('b', 400)));
        Assert.Equal("short", PromptSelectionWindow.Preview("short"));
    }

    private static void OnUiThread(Action test) => UiThread.Run(test);
}

/// <summary>
/// WPF controls need a single-threaded apartment; xunit's own threads are not one. One UI test runs at a time: parts of
/// WPF that the app only ever uses from its one UI thread are not thread-safe, such as reading the compiled XAML in
/// <c>InitializeComponent</c> (<c>Application.LoadComponent</c> shares one resource package), and test classes running
/// in parallel made window tests fail now and then.
/// </summary>
internal static class UiThread
{
    private static readonly Lock OneAtATime = new();

    public static void Run(Action test)
    {
        using var _ = OneAtATime.EnterScope();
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
