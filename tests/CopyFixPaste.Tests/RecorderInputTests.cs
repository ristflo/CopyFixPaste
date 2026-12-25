using System.Windows.Input;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public sealed class RecorderInputTests
{
    [Theory]
    [InlineData(Key.Tab, ModifierKeys.None)]
    [InlineData(Key.Tab, ModifierKeys.Shift)]
    public void Tab_and_Shift_Tab_move_on(Key key, ModifierKeys modifiers) =>
        Assert.Equal(RecorderAction.Pass, RecorderInput.Interpret(key, Key.None, modifiers).Action);

    [Fact]
    public void Alt_F4_closes_the_window_as_everywhere() =>
        Assert.Equal(RecorderAction.Pass, RecorderInput.Interpret(Key.System, Key.F4, ModifierKeys.Alt).Action);

    [Fact]
    public void Esc_cancels() =>
        Assert.Equal(RecorderAction.Cancel, RecorderInput.Interpret(Key.Escape, Key.None, ModifierKeys.None).Action);

    [Theory]
    [InlineData(Key.Back)]
    [InlineData(Key.Delete)]
    public void Backspace_and_Delete_clear(Key key) =>
        Assert.Equal(RecorderAction.Clear, RecorderInput.Interpret(key, Key.None, ModifierKeys.None).Action);

    [Theory]
    [InlineData(Key.LeftCtrl, ModifierKeys.Control)]
    [InlineData(Key.System, ModifierKeys.Alt)] // Alt alone arrives as System + LeftAlt
    [InlineData(Key.LeftShift, ModifierKeys.Shift)]
    [InlineData(Key.LWin, ModifierKeys.Windows)]
    public void A_modifier_alone_waits_for_the_main_key(Key key, ModifierKeys modifiers) =>
        Assert.Equal(RecorderAction.Wait, RecorderInput.Interpret(key, Key.LeftAlt, modifiers).Action);

    [Fact]
    public void A_valid_chord_is_recorded()
    {
        var result = RecorderInput.Interpret(Key.K, Key.None, ModifierKeys.Control | ModifierKeys.Shift);

        Assert.Equal(RecorderAction.Record, result.Action);
        Assert.Equal(new HotkeyChord(ShortcutKey.K, ShortcutModifiers.Control | ShortcutModifiers.Shift), result.Chord);
    }

    [Fact]
    public void An_Alt_chord_is_recorded_with_its_real_key()
    {
        var result = RecorderInput.Interpret(Key.System, Key.Q, ModifierKeys.Alt | ModifierKeys.Shift);

        Assert.Equal(RecorderAction.Record, result.Action);
        Assert.Equal(new HotkeyChord(ShortcutKey.Q, ShortcutModifiers.Alt | ShortcutModifiers.Shift), result.Chord);
    }

    [Fact]
    public void A_letter_without_a_modifier_is_refused_with_a_reason()
    {
        var result = RecorderInput.Interpret(Key.A, Key.None, ModifierKeys.Shift);

        Assert.Equal(RecorderAction.Error, result.Action);
        Assert.StartsWith("Shift+A: ", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ModifierKeys.None, "P")]
    [InlineData(ModifierKeys.Shift, "Shift+P")]
    [InlineData(ModifierKeys.Control, "Ctrl+P")]
    public void A_second_key_needs_no_modifier(ModifierKeys modifiers, string expected)
    {
        var result = RecorderInput.Interpret(Key.P, Key.None, modifiers, secondKey: true);

        Assert.Equal(RecorderAction.Record, result.Action);
        Assert.Equal(expected, result.Chord.ToString());
    }
}
