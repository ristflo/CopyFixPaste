using System.Windows.Input;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste;

/// <summary>What a key press in a shortcut recorder does.</summary>
internal enum RecorderAction
{
    /// <summary>The key does what it does elsewhere: Tab moves on, Alt+F4 closes the window.</summary>
    Pass,
    /// <summary>Esc: leave the recorder and keep the old value.</summary>
    Cancel,
    /// <summary>Backspace or Delete: no shortcut.</summary>
    Clear,
    /// <summary>A modifier alone: wait for the main key.</summary>
    Wait,
    /// <summary>A chord that can't be a global shortcut; <see cref="RecorderResult.Error"/> says why.</summary>
    Error,
    /// <summary>A chord to record: <see cref="RecorderResult.Chord"/>.</summary>
    Record,
}

internal sealed record RecorderResult(RecorderAction Action, HotkeyChord? Chord = null, string? Error = null);

/// <summary>Decides what a key press in a shortcut recorder means. Pure, so it is tested without a keyboard.</summary>
internal static class RecorderInput
{
    /// <param name="key">The key, as <see cref="KeyEventArgs.Key"/> gives it.</param>
    /// <param name="systemKey">The key behind <see cref="Key.System"/>, which Alt combinations report.</param>
    /// <param name="modifiers">The modifiers held, from <see cref="Keyboard.Modifiers"/>.</param>
    /// <param name="secondKey">The recorder takes a mode's second key, which needs no modifier.</param>
    public static RecorderResult Interpret(Key key, Key systemKey, ModifierKeys modifiers, bool secondKey = false)
    {
        if (key == Key.System) key = systemKey;

        if (key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift) return new(RecorderAction.Pass); // normal navigation
        if (key == Key.F4 && modifiers == ModifierKeys.Alt) return new(RecorderAction.Pass); // closes the window as everywhere
        if (key == Key.Escape && modifiers == ModifierKeys.None) return new(RecorderAction.Cancel);
        if (key is Key.Back or Key.Delete && modifiers == ModifierKeys.None) return new(RecorderAction.Clear);
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return new(RecorderAction.Wait);
        }

        var shortcutKey = WpfKeys.ToShortcut(key);
        if (shortcutKey == ShortcutKey.None) return new(RecorderAction.Error, Error: $"'{key}' can't be used in a shortcut.");

        var chord = new HotkeyChord(shortcutKey, WpfKeys.ToShortcut(modifiers));
        return (secondKey ? HotkeyParser.ValidateSecondKey(chord) : HotkeyParser.Validate(chord)) is { } error
            ? new(RecorderAction.Error, chord, $"{chord}: {error}")
            : new(RecorderAction.Record, chord);
    }
}
