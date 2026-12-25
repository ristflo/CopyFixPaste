using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Linux.Desktop;
using CopyFixPaste.Tests;

namespace CopyFixPaste.Linux.Tests;

public class DesktopTests
{
    [Theory]
    [InlineData("Ctrl+Shift+Alt+F", "CTRL+SHIFT+ALT+f")]
    [InlineData("Win+1", "LOGO+1")]
    [InlineData("F9", "F9")]
    [InlineData("Ctrl+Alt+PageUp", "CTRL+ALT+Page_Up")]
    [InlineData("Ctrl+Alt+NumPad5", "CTRL+ALT+KP_5")]
    [InlineData("Ctrl+Alt+Back", "CTRL+ALT+BackSpace")]
    public void A_shortcut_is_written_the_way_the_portal_wants_it(string shortcut, string trigger)
    {
        Assert.True(HotkeyParser.TryParse(shortcut, out var chord, out _));
        Assert.Equal(trigger, PortalTrigger.From(chord));
    }

    [Fact]
    public void A_key_that_differs_between_layouts_has_no_trigger()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Alt+Oem3", out var chord, out _));
        Assert.Null(PortalTrigger.From(chord));
    }

    [Fact]
    public void The_shortcuts_come_from_the_settings_and_unusable_ones_are_named()
    {
        var config = AppConfig.CreateDefault();
        config.Shortcuts.RewriteSelection = "Ctrl+Alt+Oem3";
        config.Shortcuts.RewriteClipboard = "";
        var mode = config.Modes[1];
        mode.SelectionShortcut = "Ctrl+Alt+G";
        mode.ClipboardShortcut = "nonsense";
        var problems = new List<string>();

        var request = Assert.Single(Shortcuts.FromConfig(config, problems));

        Assert.Equal(HotkeyNames.ForMode(mode.Id, CaptureSource.Selection), request.Name);
        Assert.Equal("CTRL+ALT+g", request.Trigger);
        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void A_changed_shortcut_gets_a_new_id_so_the_desktop_takes_the_new_keys()
    {
        var config = AppConfig.CreateDefault();
        var before = Shortcuts.FromConfig(config, [])[0];
        config.Shortcuts.RewriteSelection = "Ctrl+Alt+J";
        var after = Shortcuts.FromConfig(config, [])[0];

        Assert.Equal(before.Name, after.Name);
        Assert.NotEqual(before.Id, after.Id);
    }

    [Theory]
    [InlineData(new[] { "text/html", "text/plain", "UTF8_STRING" }, "UTF8_STRING")]
    [InlineData(new[] { "TEXT/PLAIN;charset=UTF-8" }, "text/plain;charset=utf-8")]
    [InlineData(new[] { "image/png" }, null)]
    [InlineData(new string[0], null)]
    [InlineData(null, "text/plain;charset=utf-8")]
    public void The_best_text_format_is_read(string[]? offered, string? expected) =>
        Assert.Equal(expected, ClipboardFormats.TextFormat(offered));

    [Fact]
    public void Clipboard_managers_are_asked_to_forget_the_text_only_when_the_settings_say_so()
    {
        Assert.DoesNotContain(ClipboardFormats.HistoryHint, ClipboardFormats.Offered(includeInHistory: true));
        Assert.Contains(ClipboardFormats.HistoryHint, ClipboardFormats.Offered(includeInHistory: false));
    }

    [Theory]
    [InlineData("/home/me/copyfixpaste", "\"/home/me/copyfixpaste\"")]
    [InlineData("/home/me/my $app 100%", "\"/home/me/my \\\\$app 100%%\"")]
    public void The_program_path_is_quoted_in_the_desktop_file(string path, string expected) =>
        Assert.Contains($"\nExec={expected}\n", DesktopEntry.Content(path), StringComparison.Ordinal);

    [Fact]
    public void The_desktop_file_follows_a_moved_program()
    {
        using var folder = new TempFolder();
        var file = Path.Combine(folder.Path, "applications", DesktopEntry.AppId + ".desktop");

        DesktopEntry.Ensure(folder.Path, "/old/copyfixpaste");
        DesktopEntry.Ensure(folder.Path, "/new/copyfixpaste");

        Assert.Equal(DesktopEntry.Content("/new/copyfixpaste"), File.ReadAllText(file));
    }

    [Fact]
    public void A_read_past_its_deadline_closes_even_a_readable_pipe()
    {
        using var folder = new TempFolder();
        using var handle = File.OpenHandle(folder.File("selection", "available"));
        Assert.Throws<TimeoutException>(() => PipeText.Read(handle, TimeSpan.Zero));
        Assert.True(handle.IsClosed);
    }

    [Fact]
    public void Markup_in_a_notification_is_shown_as_text() =>
        Assert.Equal("a &lt;b&gt; &amp; c", Notifier.EscapeMarkup("a <b> & c"));
}
