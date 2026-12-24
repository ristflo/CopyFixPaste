using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public class HotkeyConflictsTests
{
    private static HotkeyChord Chord(string text) => TestChords.Parse(text);

    [Fact]
    public void The_default_shortcuts_have_no_conflict()
    {
        Assert.Empty(HotkeyConflicts.CheckAll(AppConfig.CreateDefault(), warn: true, inUseElsewhere: _ => false));
    }

    [Fact]
    public void Duplicates_name_the_other_shortcut_even_with_the_warnings_off()
    {
        var config = AppConfig.CreateDefault();
        config.Modes[0].ClipboardShortcut = ShortcutSettings.DefaultRewriteSelection;

        var conflicts = HotkeyConflicts.CheckAll(config, warn: false, inUseElsewhere: null);

        var main = Assert.Single(conflicts[HotkeyNames.Selection]);
        Assert.Equal(ConflictKind.Duplicate, main.Kind);
        Assert.True(main.IsError);
        Assert.Equal("Grammar only: rewrite clipboard uses the same keys.", main.Message);
        Assert.Equal("Rewrite selection uses the same keys.",
            Assert.Single(conflicts[HotkeyNames.ForMode(DefaultModes.GrammarId, CaptureSource.Clipboard)]).Message);
    }

    [Theory]
    [InlineData("Ctrl+Shift+P", nameof(ConflictKind.KnownApp), "Command Palette")]
    [InlineData("Win+V", nameof(ConflictKind.Windows), "clipboard history")]
    [InlineData("Win+Shift+S", nameof(ConflictKind.Windows), "Snipping Tool")]
    [InlineData("Win+OemPeriod", nameof(ConflictKind.Windows), "emoji")]
    [InlineData("Ctrl+Shift+Escape", nameof(ConflictKind.Windows), "Task Manager")]
    [InlineData("Alt+F4", nameof(ConflictKind.Windows), "close the active window")]
    [InlineData("Alt+Space", nameof(ConflictKind.Windows), "window menu")]
    [InlineData("Alt+Escape", nameof(ConflictKind.Windows), "switch between windows")]
    [InlineData("Ctrl+Escape", nameof(ConflictKind.Windows), "Start menu")]
    public void Keys_that_apps_or_Windows_use_are_named(string keys, string kind, string reason)
    {
        var known = HotkeyConflicts.KnownUse(Chord(keys));

        Assert.NotNull(known);
        Assert.Equal(kind, known.Value.Kind.ToString());
        Assert.Contains(reason, known.Value.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_main_shortcut_on_Alt_Space_warns_about_the_window_menu_but_stays_valid()
    {
        var config = AppConfig.CreateDefault();
        config.Shortcuts.RewriteSelection = "Alt+Space";

        var conflict = Assert.Single(HotkeyConflicts.CheckAll(config, warn: true, inUseElsewhere: _ => false)[HotkeyNames.Selection]);

        Assert.Equal(ConflictKind.Windows, conflict.Kind);
        Assert.False(conflict.IsError);
        Assert.Contains("window menu", conflict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Ctrl_Alt_warns_about_AltGr_and_warnings_off_hides_it()
    {
        var config = AppConfig.CreateDefault();
        config.Shortcuts.RewriteSelection = "Ctrl+Alt+Q";

        var warned = HotkeyConflicts.Check(HotkeyNames.Selection, Chord("Ctrl+Alt+Q"), config, warn: true, inUseElsewhere: null);
        Assert.Equal([ConflictKind.AltGr], warned.Select(c => c.Kind));
        Assert.False(warned[0].IsError);

        Assert.Empty(HotkeyConflicts.Check(HotkeyNames.Selection, Chord("Ctrl+Alt+Q"), config, warn: false, inUseElsewhere: null));
    }

    [Fact]
    public void Keys_held_elsewhere_are_asked_only_when_no_known_use_explains_them()
    {
        var config = AppConfig.CreateDefault();
        config.Shortcuts.RewriteSelection = "Ctrl+Shift+P";
        config.Shortcuts.RewriteClipboard = "Ctrl+Shift+Alt+Q";
        var asked = new List<HotkeyChord>();

        var conflicts = HotkeyConflicts.CheckAll(config, warn: true, chord =>
        {
            asked.Add(chord);
            return true;
        });

        Assert.Equal([Chord("Ctrl+Shift+Alt+Q")], asked);
        Assert.Equal(HotkeyConflicts.InUseMessage, Assert.Single(conflicts[HotkeyNames.Clipboard]).Message);
        Assert.Equal(ConflictKind.KnownApp, Assert.Single(conflicts[HotkeyNames.Selection]).Kind);
    }

    [Fact]
    public void Empty_and_unreadable_shortcuts_are_left_out()
    {
        var config = AppConfig.CreateDefault();
        config.Shortcuts.RewriteSelection = "";
        config.Shortcuts.RewriteClipboard = "Ctrl+Nonsense";
        config.Modes[1].SelectionShortcut = "Ctrl+Shift+2";

        Assert.Empty(HotkeyConflicts.CheckAll(config, warn: true, inUseElsewhere: _ => false));
    }

    [Fact]
    public void A_chord_is_checked_against_the_others_under_its_own_name()
    {
        var config = AppConfig.CreateDefault();
        var conflicts = HotkeyConflicts.Check(HotkeyNames.ForMode(DefaultModes.PromptId, CaptureSource.Selection),
            Chord(ShortcutSettings.DefaultRewriteClipboard), config, warn: true, inUseElsewhere: null);

        Assert.Equal("Rewrite clipboard uses the same keys.", Assert.Single(conflicts).Message);
        Assert.Empty(HotkeyConflicts.Check(HotkeyNames.Clipboard, Chord(ShortcutSettings.DefaultRewriteClipboard), config, true, null));
    }
}
