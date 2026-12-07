using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

public class HotkeyServiceTests
{
    [Fact]
    public void Registration_failures_read_as_sentences()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+Alt+F", out var main, out _));
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+1", out var levelA, out _));

        Assert.Equal("Rewrite selection (Ctrl+Shift+Alt+F) is already in use by another app or by Windows.",
            new HotkeyRegistrationFailure(HotkeyNames.Selection, main, HotkeyRegistrationFailure.InUse).Message);
        Assert.Equal("Level A (Ctrl+Shift+1) could not be registered.",
            new HotkeyRegistrationFailure(HotkeyNames.ForLevel("A"), levelA, HotkeyRegistrationFailure.NotRegistered).Message);
    }

    [Fact]
    public void Level_shortcut_names_map_back_to_their_level()
    {
        foreach (var level in PromptLevels.All)
            Assert.Equal(level.Id, HotkeyNames.Level(HotkeyNames.ForLevel(level.Id)));

        Assert.Null(HotkeyNames.Level(HotkeyNames.Selection));
        Assert.Null(HotkeyNames.Level(HotkeyNames.Clipboard));
    }
}
