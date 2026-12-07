using System.Windows.Input;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public class HotkeyParserTests
{
    [Theory]
    [InlineData("Ctrl+Shift+1", Key.D1, 49)]
    [InlineData("Ctrl+Shift+2", Key.D2, 50)]
    [InlineData("Ctrl+Shift+3", Key.D3, 51)]
    [InlineData("Ctrl+Shift+4", Key.D4, 52)]
    [InlineData("Ctrl+Shift+D1", Key.D1, 49)] // recorder output
    [InlineData("ctrl + shift + d4", Key.D4, 52)]
    public void Shipped_and_recorder_digit_strings_map_to_top_row_keys(string text, Key expectedKey, int expectedVk)
    {
        Assert.True(HotkeyParser.TryParse(text, out var chord, out var error), error);
        Assert.Equal(expectedKey, chord.Key);
        Assert.Equal(expectedVk, chord.VirtualKey);
        Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, chord.Modifiers);
    }

    [Fact]
    public void Shipped_digits_never_resolve_to_cancel_backspace_tab_or_linefeed()
    {
        foreach (var text in new[] { "Ctrl+Shift+1", "Ctrl+Shift+2", "Ctrl+Shift+3", "Ctrl+Shift+4" })
        {
            Assert.True(HotkeyParser.TryParse(text, out var chord, out _));
            Assert.DoesNotContain(chord.Key, new[] { Key.Cancel, Key.Back, Key.Tab, Key.LineFeed });
        }
    }

    [Theory]
    [InlineData("Ctrl+Shift+Space", "Ctrl+Shift+Space")]
    [InlineData("Shift+Ctrl+D1", "Ctrl+Shift+1")]
    [InlineData("Ctrl+Shift+Alt+V", "Ctrl+Shift+Alt+V")]
    [InlineData("F9", "F9")]
    [InlineData("Win+Alt+PgDn", "Alt+Win+PageDown")]
    public void Normalizes_to_canonical_form(string input, string expected)
    {
        Assert.Equal(expected, HotkeyParser.Normalize(input));
    }

    [Theory]
    [InlineData("Ctrl+Shift+Foo")]        // unknown token
    [InlineData("Ctrl+A+B")]              // two main keys
    [InlineData("Ctrl+Shift")]            // no main key
    [InlineData("A")]                     // unmodified typing key
    [InlineData("Shift+A")]               // Shift alone still types
    [InlineData("Ctrl+C")]                // reserved copy chord
    [InlineData("Ctrl+Insert")]           // reserved copy chord
    [InlineData("Ctrl+V")]                // reserved paste chord
    [InlineData("Shift+Insert")]          // the other paste chord: Shift alone is not enough
    [InlineData("Ctrl+65")]               // numeric enum value
    [InlineData("Ctrl+1, 2")]             // enum comma list
    [InlineData("Ctrl+-3")]
    [InlineData("Ctrl++")]
    [InlineData("")]
    public void Rejects_invalid_chords(string text)
    {
        Assert.False(HotkeyParser.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Equivalent_spellings_compare_equal()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+1", out var a, out _));
        Assert.True(HotkeyParser.TryParse("Shift+Ctrl+D1", out var b, out _));
        Assert.Equal(a, b);
    }
}
