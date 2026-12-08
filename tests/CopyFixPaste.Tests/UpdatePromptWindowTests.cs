using System.Windows;
using System.Windows.Controls.Primitives;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste.Tests;

/// <summary>The question that offers a new version. Nothing here opens the release page.</summary>
public sealed class UpdatePromptWindowTests : IDisposable
{
    private readonly TempFolder _temp = new("prompt-");
    private readonly ReleaseInfo _release;

    public UpdatePromptWindowTests()
    {
        using var github = new FakeGitHub(_temp);
        _release = ReleaseParser.Parse(github.ReleaseJson())!;
    }

    public void Dispose() => _temp.Dispose();

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void It_names_both_versions_and_offers_install_skip_and_later() => UiThread.Run(() =>
    {
        var prompt = new UpdatePromptWindow(_release, "2.0", null, owner: null);

        Assert.Equal($"CopyFixPaste {_release.DisplayVersion} is available", prompt.HeadingText.Text);
        Assert.StartsWith("You have version 2.0.", prompt.DetailText.Text, StringComparison.Ordinal);
        // No access keys: a bare letter typed into the wrong window must not install or skip.
        Assert.Equal("Download and install", prompt.InstallButton.Content);
        Assert.Equal("Skip this version", prompt.SkipButton.Content);
        Assert.Equal("Remind me later", prompt.LaterButton.Content);
        // An automatic check's question must not take the focus from the app the user types in.
        Assert.False(prompt.ShowActivated);
        Assert.True(prompt.Topmost);
        Assert.Null(prompt.Owner);
        Assert.True(prompt.LaterButton.IsCancel);
        Assert.False(prompt.InstallButton.IsDefault);
        Assert.False(prompt.SkipButton.IsDefault);
    });

    [Fact]
    public void A_copy_that_cannot_install_offers_the_download_page_and_says_why() => UiThread.Run(() =>
    {
        var prompt = new UpdatePromptWindow(_release, "2.0", "A development build doesn't update itself.", owner: null);

        Assert.Equal("Open download page", prompt.InstallButton.Content);
        Assert.Contains("A development build doesn't update itself.", prompt.DetailText.Text, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData("Install")]
    [InlineData("Skip")]
    [InlineData("Later")]
    public void Each_button_answers_and_closes(string button) => UiThread.Run(() =>
    {
        var prompt = new UpdatePromptWindow(_release, "2.0", null, owner: null);
        bool closed = false;
        prompt.Closed += (_, _) => closed = true;
        prompt.Show();

        Click(button switch
        {
            "Install" => prompt.InstallButton,
            "Skip" => prompt.SkipButton,
            _ => prompt.LaterButton,
        });

        Assert.True(prompt.Answer.IsCompleted);
        Assert.Equal(button, prompt.Answer.Result.ToString());
        Assert.True(closed);
    });

    [Fact]
    public void Without_daily_checks_later_is_not_now() => UiThread.Run(() =>
    {
        var prompt = new UpdatePromptWindow(_release, "2.0", null, owner: null, remindsLater: false);

        Assert.Equal("Not now", prompt.LaterButton.Content);
    });

    [Fact]
    public void After_a_check_in_Settings_it_opens_in_front_of_Settings_and_closes_with_it() => UiThread.Run(() =>
    {
        var settings = new Window { Width = 300, Height = 200, ShowActivated = false };
        settings.Show();
        var prompt = new UpdatePromptWindow(_release, "2.0", null, settings);
        prompt.Show();

        Assert.Same(settings, prompt.Owner);
        Assert.True(prompt.ShowActivated);
        Assert.False(prompt.Topmost); // not above the browser that "What's new" opens
        Assert.Equal(WindowStartupLocation.CenterOwner, prompt.WindowStartupLocation);

        settings.Close();

        Assert.Equal(UpdateChoice.Later, prompt.Answer.Result);
    });

    [Fact]
    public void Closing_it_otherwise_means_later() => UiThread.Run(() =>
    {
        var prompt = new UpdatePromptWindow(_release, "2.0", null, owner: null);
        prompt.Show();

        prompt.Close();

        Assert.Equal(UpdateChoice.Later, prompt.Answer.Result);
    });
}
