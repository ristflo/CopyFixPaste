namespace CopyFixPaste.Core;

/// <summary>A validated global shortcut: one main key plus modifiers.</summary>
internal readonly record struct HotkeyChord(ShortcutKey Key, ShortcutModifiers Modifiers)
{
    /// <summary>The key's code in Windows.</summary>
    public int VirtualKey => (int)Key;
    public override string ToString() => HotkeyParser.Format(this);
}

/// <summary>
/// Parses, validates and formats shortcut strings such as "Ctrl+Shift+1" or "Ctrl+Shift+D1".
/// Digit tokens are mapped to the top-row keys (D0–D9) instead of being read as numeric enum values.
/// </summary>
internal static class HotkeyParser
{
    private const ShortcutModifiers NonShiftModifiers = ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Windows;

    // Where the name shown differs from the key's own.
    private static readonly Dictionary<ShortcutKey, string> DisplayNames = new()
    {
        [ShortcutKey.Back] = "Backspace",
    };

    private static readonly HashSet<ShortcutKey> ModifierOnlyKeys =
    [
        ShortcutKey.LeftCtrl, ShortcutKey.RightCtrl, ShortcutKey.LeftShift, ShortcutKey.RightShift, ShortcutKey.LeftAlt, ShortcutKey.RightAlt,
        ShortcutKey.LWin, ShortcutKey.RWin, ShortcutKey.None, ShortcutKey.ImeProcessed,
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

        var modifiers = ShortcutModifiers.None;
        ShortcutKey? key = null;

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
                    modifiers |= ShortcutModifiers.Control;
                    continue;
                case "shift":
                    modifiers |= ShortcutModifiers.Shift;
                    continue;
                case "alt":
                    modifiers |= ShortcutModifiers.Alt;
                    continue;
                case "win":
                case "windows":
                    modifiers |= ShortcutModifiers.Windows;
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

        bool isFunctionKey = chord.Key is >= ShortcutKey.F1 and <= ShortcutKey.F24;
        if (!isFunctionKey && (chord.Modifiers & NonShiftModifiers) == 0)
            return "Use Ctrl, Alt or Win with this key, so that typing it in other apps still works.";

        // CopyFixPaste sends these chords itself to copy the selection and to paste the result. Shift+Insert,
        // the other paste chord, is already refused above because Shift is its only modifier.
        if (chord.Modifiers == ShortcutModifiers.Control && chord.Key is (ShortcutKey.C or ShortcutKey.V or ShortcutKey.Insert))
            return "Ctrl+C, Ctrl+V and Ctrl+Insert are reserved: CopyFixPaste sends them itself.";

        return null;
    }

    /// <summary>Returns null when the chord can be a mode's second key, otherwise a reason.</summary>
    public static string? ValidateSecondKey(HotkeyChord chord)
    {
        if (ModifierOnlyKeys.Contains(chord.Key)) return "A second key needs a main key in addition to modifiers.";
        return chord == new HotkeyChord(ShortcutKey.Escape, ShortcutModifiers.None) ? "Esc cancels the rewrite." : null;
    }

    public static string Format(HotkeyChord chord)
    {
        var parts = new List<string>(5);
        if (chord.Modifiers.HasFlag(ShortcutModifiers.Control)) parts.Add("Ctrl");
        if (chord.Modifiers.HasFlag(ShortcutModifiers.Shift)) parts.Add("Shift");
        if (chord.Modifiers.HasFlag(ShortcutModifiers.Alt)) parts.Add("Alt");
        if (chord.Modifiers.HasFlag(ShortcutModifiers.Windows)) parts.Add("Win");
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

    private static string KeyName(ShortcutKey key)
    {
        if (key is >= ShortcutKey.D0 and <= ShortcutKey.D9) return ((char)('0' + (key - ShortcutKey.D0))).ToString();
        return DisplayNames.TryGetValue(key, out var name) ? name : key.ToString();
    }

    private static bool TryParseKey(string token, out ShortcutKey key)
    {
        key = ShortcutKey.None;

        if (token.Length == 1 && char.IsAsciiDigit(token[0]))
        {
            key = ShortcutKey.D0 + (token[0] - '0');
            return true;
        }

        if (ShortcutKeyNames.Aliases.TryGetValue(token, out key)) return true;

        // Enum.TryParse accepts numeric strings ("1" -> the key with code 1) and comma lists; allow names only.
        if (!char.IsAsciiLetter(token[0])) return false;
        foreach (var c in token)
        {
            if (!char.IsAsciiLetterOrDigit(c)) return false;
        }

        return Enum.TryParse(token, ignoreCase: true, out key) && key != ShortcutKey.None && Enum.IsDefined(key);
    }
}
