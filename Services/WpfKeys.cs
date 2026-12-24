using System.Windows.Input;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services;

/// <summary>Translates between WPF's keys and those of the shared library. Both know the same keys.</summary>
internal static class WpfKeys
{
    /// <summary><see cref="ShortcutKey.None"/> for the few keys without a code, which can't be in a shortcut.</summary>
    public static ShortcutKey ToShortcut(Key key) => (ShortcutKey)KeyInterop.VirtualKeyFromKey(key);

    public static ShortcutModifiers ToShortcut(ModifierKeys modifiers) => (ShortcutModifiers)modifiers; // same values

    public static Key ToWpf(ShortcutKey key) => KeyInterop.KeyFromVirtualKey((int)key);

    public static ModifierKeys ToWpf(ShortcutModifiers modifiers) => (ModifierKeys)modifiers;
}
