using CopyFixPaste.Core;

namespace CopyFixPaste.Linux.Desktop;

/// <summary>Writes a shortcut the way the portal wants it, such as "CTRL+SHIFT+ALT+f": modifiers, then the XKB name of the key.</summary>
internal static class PortalTrigger
{
    private static readonly Dictionary<ShortcutKey, string> Names = new()
    {
        [ShortcutKey.Back] = "BackSpace",
        [ShortcutKey.Tab] = "Tab",
        [ShortcutKey.Enter] = "Return",
        [ShortcutKey.Pause] = "Pause",
        [ShortcutKey.Escape] = "Escape",
        [ShortcutKey.Space] = "space",
        [ShortcutKey.PageUp] = "Page_Up",
        [ShortcutKey.PageDown] = "Page_Down",
        [ShortcutKey.End] = "End",
        [ShortcutKey.Home] = "Home",
        [ShortcutKey.Left] = "Left",
        [ShortcutKey.Up] = "Up",
        [ShortcutKey.Right] = "Right",
        [ShortcutKey.Down] = "Down",
        [ShortcutKey.PrintScreen] = "Print",
        [ShortcutKey.Insert] = "Insert",
        [ShortcutKey.Delete] = "Delete",
        [ShortcutKey.Apps] = "Menu",
        [ShortcutKey.Multiply] = "KP_Multiply",
        [ShortcutKey.Add] = "KP_Add",
        [ShortcutKey.Subtract] = "KP_Subtract",
        [ShortcutKey.Divide] = "KP_Divide",
        [ShortcutKey.Scroll] = "Scroll_Lock",
        [ShortcutKey.OemPlus] = "plus",
        [ShortcutKey.OemComma] = "comma",
        [ShortcutKey.OemMinus] = "minus",
        [ShortcutKey.OemPeriod] = "period",
    };

    /// <summary>
    /// The trigger, or null for a key without a name that fits every keyboard layout. Those are mainly the "Oem" keys:
    /// on Windows they are positions that carry other characters on each layout.
    /// </summary>
    public static string? From(HotkeyChord chord)
    {
        if (KeyName(chord.Key) is not { } key) return null;
        var parts = new List<string>(5);
        if (chord.Modifiers.HasFlag(ShortcutModifiers.Control)) parts.Add("CTRL");
        if (chord.Modifiers.HasFlag(ShortcutModifiers.Shift)) parts.Add("SHIFT");
        if (chord.Modifiers.HasFlag(ShortcutModifiers.Alt)) parts.Add("ALT");
        if (chord.Modifiers.HasFlag(ShortcutModifiers.Windows)) parts.Add("LOGO");
        parts.Add(key);
        return string.Join("+", parts);
    }

    private static string? KeyName(ShortcutKey key) => key switch
    {
        >= ShortcutKey.A and <= ShortcutKey.Z => ((char)('a' + (key - ShortcutKey.A))).ToString(),
        >= ShortcutKey.D0 and <= ShortcutKey.D9 => ((char)('0' + (key - ShortcutKey.D0))).ToString(),
        >= ShortcutKey.F1 and <= ShortcutKey.F24 => $"F{key - ShortcutKey.F1 + 1}",
        >= ShortcutKey.NumPad0 and <= ShortcutKey.NumPad9 => $"KP_{key - ShortcutKey.NumPad0}",
        _ => Names.GetValueOrDefault(key),
    };
}
