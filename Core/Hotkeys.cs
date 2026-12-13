using System.Windows.Input;

namespace CopyFixPaste.Core;

/// <summary>A validated global shortcut: one main key plus modifiers.</summary>
internal readonly record struct HotkeyChord(Key Key, ModifierKeys Modifiers)
{
    public int VirtualKey => KeyInterop.VirtualKeyFromKey(Key);
    public override string ToString() => HotkeyParser.Format(this);
}

/// <summary>
/// Parses, validates and formats shortcut strings such as "Ctrl+Shift+1" or "Ctrl+Shift+D1".
/// Digit tokens are mapped to the top-row keys (D0–D9) instead of being read as numeric enum values.
/// </summary>
internal static class HotkeyParser
{
    private const ModifierKeys NonShiftModifiers = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows;

    private static readonly Dictionary<string, Key> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Esc"] = Key.Escape,
        ["Del"] = Key.Delete,
        ["Ins"] = Key.Insert,
        ["PgUp"] = Key.PageUp,
        ["PgDn"] = Key.PageDown,
        ["PageUp"] = Key.PageUp,
        ["PageDown"] = Key.PageDown,
        ["Enter"] = Key.Enter,
        ["Return"] = Key.Enter,
        ["CapsLock"] = Key.CapsLock,
        ["PrintScreen"] = Key.PrintScreen,
        ["Backspace"] = Key.Back,
    };

    // Several Key members share a value (PageUp/Prior, Enter/Return, ...). Pick stable display names.
    private static readonly Dictionary<Key, string> DisplayNames = new()
    {
        [Key.PageUp] = "PageUp",
        [Key.PageDown] = "PageDown",
        [Key.Enter] = "Enter",
        [Key.CapsLock] = "CapsLock",
        [Key.PrintScreen] = "PrintScreen",
        [Key.Back] = "Backspace",
    };

    private static readonly HashSet<Key> ModifierOnlyKeys =
    [
        Key.LeftCtrl, Key.RightCtrl, Key.LeftShift, Key.RightShift, Key.LeftAlt, Key.RightAlt,
        Key.LWin, Key.RWin, Key.System, Key.None, Key.ImeProcessed, Key.DeadCharProcessed,
    ];

    /// <summary>A global shortcut.</summary>
    public static bool TryParse(string? text, out HotkeyChord chord, out string? error) => TryParse(text, Validate, out chord, out error);

    /// <summary>A mode's second key, pressed after a main shortcut. It needs no modifier.</summary>
    public static bool TryParseSecondKey(string? text, out HotkeyChord chord, out string? error) =>
        TryParse(text, ValidateSecondKey, out chord, out error);

    private static bool TryParse(string? text, Func<HotkeyChord, string?> validate, out HotkeyChord chord, out string? error)
    {
        chord = default;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "The shortcut is empty.";
            return false;
        }

        var modifiers = ModifierKeys.None;
        Key? key = null;

        foreach (var raw in text.Split('+'))
        {
            var token = raw.Trim();
            if (token.Length == 0)
            {
                error = $"'{text}' contains an empty key name.";
                return false;
            }

            switch (token.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= ModifierKeys.Control;
                    continue;
                case "shift":
                    modifiers |= ModifierKeys.Shift;
                    continue;
                case "alt":
                    modifiers |= ModifierKeys.Alt;
                    continue;
                case "win":
                case "windows":
                    modifiers |= ModifierKeys.Windows;
                    continue;
            }

            if (key is not null)
            {
                error = $"'{text}' has more than one main key.";
                return false;
            }

            if (!TryParseKey(token, out var parsed))
            {
                error = $"'{token}' is not a known key.";
                return false;
            }

            key = parsed;
        }

        if (key is null)
        {
            error = $"'{text}' has no main key.";
            return false;
        }

        var candidate = new HotkeyChord(key.Value, modifiers);
        error = validate(candidate);
        if (error is not null) return false;

        chord = candidate;
        return true;
    }

    /// <summary>Returns null when the chord can be used as a global shortcut, otherwise a reason.</summary>
    public static string? Validate(HotkeyChord chord)
    {
        if (ModifierOnlyKeys.Contains(chord.Key))
            return "A shortcut needs a main key in addition to modifiers.";

        if (chord.VirtualKey == 0)
            return $"'{chord.Key}' can't be used in a global shortcut.";

        bool isFunctionKey = chord.Key is >= Key.F1 and <= Key.F24;
        if (!isFunctionKey && (chord.Modifiers & NonShiftModifiers) == 0)
            return "Use Ctrl, Alt or Win with this key, so that typing it in other apps still works.";

        // CopyFixPaste sends these chords itself to copy the selection and to paste the result. Shift+Insert,
        // the other paste chord, is already refused above because Shift is its only modifier.
        if (chord.Modifiers == ModifierKeys.Control && chord.Key is (Key.C or Key.V or Key.Insert))
            return "Ctrl+C, Ctrl+V and Ctrl+Insert are reserved: CopyFixPaste sends them itself.";

        return null;
    }

    /// <summary>Returns null when the chord can be a mode's second key, otherwise a reason.</summary>
    public static string? ValidateSecondKey(HotkeyChord chord)
    {
        if (ModifierOnlyKeys.Contains(chord.Key)) return "A second key needs a main key in addition to modifiers.";
        if (chord.VirtualKey == 0) return $"'{chord.Key}' can't be used as a second key.";
        return chord == new HotkeyChord(Key.Escape, ModifierKeys.None) ? "Esc cancels the rewrite." : null;
    }

    public static string Format(HotkeyChord chord)
    {
        var parts = new List<string>(5);
        if (chord.Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (chord.Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (chord.Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (chord.Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(chord.Key));
        return string.Join("+", parts);
    }

    /// <summary>Canonical form of a valid shortcut string; unparseable input is returned unchanged.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return TryParse(text, out var chord, out _) ? Format(chord) : text.Trim();
    }

    /// <summary>As <see cref="Normalize"/>, for a mode's second key.</summary>
    public static string NormalizeSecondKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return TryParseSecondKey(text, out var chord, out _) ? Format(chord) : text.Trim();
    }

    private static string KeyName(Key key)
    {
        if (key is >= Key.D0 and <= Key.D9) return ((char)('0' + (key - Key.D0))).ToString();
        return DisplayNames.TryGetValue(key, out var name) ? name : key.ToString();
    }

    private static bool TryParseKey(string token, out Key key)
    {
        key = Key.None;

        if (token.Length == 1 && char.IsAsciiDigit(token[0]))
        {
            key = Key.D0 + (token[0] - '0');
            return true;
        }

        if (Aliases.TryGetValue(token, out key)) return true;

        // Enum.TryParse accepts numeric strings ("1" -> Key.Cancel) and comma lists; allow names only.
        if (!char.IsAsciiLetter(token[0])) return false;
        foreach (var c in token)
        {
            if (!char.IsAsciiLetterOrDigit(c)) return false;
        }

        return Enum.TryParse(token, ignoreCase: true, out key) && Enum.IsDefined(key);
    }
}
