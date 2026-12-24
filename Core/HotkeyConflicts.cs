using System.Windows.Input;
using CopyFixPaste.Configuration;

namespace CopyFixPaste.Core;

/// <summary>Why a shortcut may not work as expected.</summary>
internal enum ConflictKind
{
    /// <summary>Another shortcut of this config uses the same keys. Saving is refused.</summary>
    Duplicate,
    /// <summary>A popular app uses the keys, which the global shortcut would take away from it.</summary>
    KnownApp,
    /// <summary>Windows itself uses the keys.</summary>
    Windows,
    /// <summary>Ctrl+Alt is AltGr on many keyboard layouts.</summary>
    AltGr,
    /// <summary>Registering the keys failed just now: another app or Windows holds them.</summary>
    InUse,
}

/// <param name="Message">A full sentence for the warning line and the tooltip of the overview.</param>
internal sealed record HotkeyConflict(ConflictKind Kind, string Message)
{
    /// <summary>A duplicate stops the save; everything else is a warning the user may accept.</summary>
    public bool IsError => Kind == ConflictKind.Duplicate;
}

/// <summary>
/// Finds the probable conflicts of the configured shortcuts: duplicates inside the config, keys that popular
/// apps or Windows use, the Ctrl+Alt (AltGr) rule, and keys another program holds right now (asked through a
/// callback, so this class stays free of Windows calls).
/// </summary>
internal static class HotkeyConflicts
{
    // What other apps use these keys for, as of December 2026.
    private static readonly Dictionary<HotkeyChord, string> KnownApps = Table(new Dictionary<string, string>
    {
        ["Ctrl+Shift+Space"] = "VS Code and Insiders use this for Trigger Parameter Hints.",
        ["Ctrl+Space"] = "VS Code uses this for Trigger Suggest; Windows may use it to switch input methods.",
        ["Ctrl+Shift+Tab"] = "Editors and browsers use this to go to the previous tab.",
        ["Ctrl+Shift+P"] = "VS Code uses this for the Command Palette.",
        ["Ctrl+Shift+C"] = "Terminals use this to copy; browsers to inspect elements.",
        ["Ctrl+Shift+V"] = "Terminals use this to paste; VS Code to open the Markdown preview.",
        ["Ctrl+Alt+V"] = "Office uses this for Paste Special.",
        ["Ctrl+Shift+L"] = "VS Code uses this to select all occurrences.",
        ["Ctrl+Shift+K"] = "VS Code uses this to delete a line.",
        ["Ctrl+Shift+Alt+L"] = "VS Code uses this for Open Quick Chat.",
        ["Ctrl+Shift+I"] = "VS Code uses this to open chat in agent mode; browsers for developer tools.",
        ["Ctrl+Shift+O"] = "ChatGPT uses this for a new chat; VS Code to go to a symbol.",
        ["Ctrl+Alt+F"] = "Claude Code uses this to toggle its focus view.",
        ["Ctrl+Alt+K"] = "Claude Code uses this to insert an @-mention.",
        ["Alt+K"] = "Claude Code uses this to insert an @-mention.",
        ["Ctrl+Alt+L"] = "Antigravity uses this to insert terminal output.",
        ["Ctrl+Alt+M"] = "Antigravity uses this to comment on a selection.",
        ["Ctrl+L"] = "Antigravity and browsers use this.",
        ["Ctrl+I"] = "Antigravity and VS Code chat use this.",
        ["Ctrl+N"] = "Claude Code, Codex and most apps use this for something new.",
        ["Win+Shift+V"] = "PowerToys Advanced Paste uses this.",
        ["Win+Shift+C"] = "PowerToys Color Picker uses this.",
        ["Win+Shift+T"] = "PowerToys Text Extractor uses this.",
    });

    private static readonly Dictionary<HotkeyChord, string> WindowsKeys = Table(new Dictionary<string, string>
    {
        ["Win+V"] = "Windows uses this to open the clipboard history.",
        ["Win+Shift+S"] = "Windows uses this for the Snipping Tool.",
        ["Win+L"] = "Windows uses this to lock the computer.",
        ["Win+D"] = "Windows uses this to show the desktop.",
        ["Win+E"] = "Windows uses this to open File Explorer.",
        ["Win+R"] = "Windows uses this for the Run dialog.",
        ["Win+OemPeriod"] = "Windows uses this for the emoji panel.",
        ["Ctrl+Shift+Escape"] = "Windows uses this to open Task Manager.",
        ["Alt+F4"] = "Windows uses this to close the active window.",
        ["Alt+Space"] = "Windows uses this to open the window menu.",
        ["Alt+Escape"] = "Windows uses this to switch between windows.",
        ["Ctrl+Escape"] = "Windows uses this to open the Start menu.",
    });

    public const string AltGrMessage =
        "Ctrl+Alt is AltGr on German and many other keyboards; this can block typing characters such as @ € { } [ ] \\ | ~.";
    public const string InUseMessage = "Another app or Windows uses these keys right now.";

    /// <summary>
    /// The conflicts of every shortcut that is set and valid, by its registration name (<see cref="ShortcutEntry.Name"/>).
    /// Shortcuts without conflicts are left out.
    /// </summary>
    /// <param name="warn">The "Warn about shortcut conflicts" option. Off, only duplicates are reported.</param>
    /// <param name="inUseElsewhere">Says whether another program holds a chord now; null skips that check.</param>
    public static Dictionary<string, List<HotkeyConflict>> CheckAll(AppConfig config, bool warn, Func<HotkeyChord, bool>? inUseElsewhere)
    {
        var set = Parsed(config).ToList();
        var result = new Dictionary<string, List<HotkeyConflict>>(StringComparer.Ordinal);
        foreach (var (entry, chord) in set)
        {
            var conflicts = Check(entry, chord, set, config, warn, inUseElsewhere);
            if (conflicts.Count > 0) result[entry.Name] = conflicts;
        }
        return result;
    }

    /// <summary>The conflicts of one chord if it were the shortcut called <paramref name="name"/>.</summary>
    public static List<HotkeyConflict> Check(string name, HotkeyChord chord, AppConfig config, bool warn, Func<HotkeyChord, bool>? inUseElsewhere)
    {
        var entry = config.AllShortcuts().FirstOrDefault(s => s.Name == name) ?? new ShortcutEntry(name, chord.ToString(), CaptureSource.Selection, null);
        return Check(entry, chord, Parsed(config).ToList(), config, warn, inUseElsewhere);
    }

    /// <summary>What a popular app or Windows uses the chord for, or null.</summary>
    public static (ConflictKind Kind, string Message)? KnownUse(HotkeyChord chord)
    {
        if (WindowsKeys.TryGetValue(chord, out var windows)) return (ConflictKind.Windows, windows);
        if (KnownApps.TryGetValue(chord, out var app)) return (ConflictKind.KnownApp, app);
        return null;
    }

    public static bool IsAltGr(HotkeyChord chord) => chord.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt);

    private static List<HotkeyConflict> Check(ShortcutEntry entry, HotkeyChord chord, List<(ShortcutEntry Entry, HotkeyChord Chord)> set,
        AppConfig config, bool warn, Func<HotkeyChord, bool>? inUseElsewhere)
    {
        var conflicts = new List<HotkeyConflict>();
        foreach (var other in set)
        {
            if (other.Entry.Name != entry.Name && other.Chord == chord)
                conflicts.Add(new(ConflictKind.Duplicate, $"{HotkeyNames.Label(other.Entry.Name, config)} uses the same keys."));
        }
        if (!warn) return conflicts;

        if (KnownUse(chord) is { } known) conflicts.Add(new(known.Kind, known.Message));
        else if (inUseElsewhere?.Invoke(chord) == true) conflicts.Add(new(ConflictKind.InUse, InUseMessage));
        if (IsAltGr(chord)) conflicts.Add(new(ConflictKind.AltGr, AltGrMessage));
        return conflicts;
    }

    private static IEnumerable<(ShortcutEntry Entry, HotkeyChord Chord)> Parsed(AppConfig config)
    {
        foreach (var entry in config.AllShortcuts())
        {
            if (!string.IsNullOrWhiteSpace(entry.Value) && HotkeyParser.TryParse(entry.Value, out var chord, out _)) yield return (entry, chord);
        }
    }

    private static Dictionary<HotkeyChord, string> Table(Dictionary<string, string> byText)
    {
        var table = new Dictionary<HotkeyChord, string>();
        foreach (var (text, message) in byText)
        {
            if (!HotkeyParser.TryParse(text, out var chord, out var error)) throw new InvalidOperationException($"{text}: {error}");
            table[chord] = message;
        }
        return table;
    }
}
