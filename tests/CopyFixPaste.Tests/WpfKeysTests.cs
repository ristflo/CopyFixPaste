using System.Windows.Input;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

/// <summary>
/// Settings files hold the key names of WPF's <see cref="Key"/>, which read them up to version 2.3. The shared
/// library has its own keys; every name must still mean the same key.
/// </summary>
public class WpfKeysTests
{
    // Version 2.3 wrote these by another name than WPF's.
    private static readonly Dictionary<Key, string> Shown = new()
    {
        [Key.PageUp] = "PageUp", [Key.PageDown] = "PageDown", [Key.Enter] = "Enter", [Key.CapsLock] = "CapsLock",
        [Key.PrintScreen] = "PrintScreen", [Key.Back] = "Backspace",
    };

    private static readonly Key[] NotAllowed =
    [
        Key.LeftCtrl, Key.RightCtrl, Key.LeftShift, Key.RightShift, Key.LeftAlt, Key.RightAlt, Key.LWin, Key.RWin, Key.ImeProcessed,
    ];

    [Fact]
    public void Every_WPF_key_name_is_read_as_the_same_key_and_written_as_before()
    {
        foreach (var name in Enum.GetNames<Key>())
        {
            var key = Enum.Parse<Key>(name);
            bool parsed = HotkeyParser.TryParse("Ctrl+Alt+" + name, out var chord, out _);

            Assert.Equal(KeyInterop.VirtualKeyFromKey(key) != 0 && !NotAllowed.Contains(key), parsed);
            if (!parsed) continue;
            Assert.Equal(KeyInterop.VirtualKeyFromKey(key), chord.VirtualKey);
            var shown = key is >= Key.D0 and <= Key.D9 ? name[1..] : Shown.GetValueOrDefault(key, key.ToString());
            Assert.Equal("Ctrl+Alt+" + shown, chord.ToString());
        }
    }

    [Fact]
    public void Keys_survive_the_way_to_WPF_and_back()
    {
        foreach (var key in Enum.GetValues<ShortcutKey>().Where(k => k != ShortcutKey.None))
        {
            Assert.NotEqual(Key.None, WpfKeys.ToWpf(key));
            Assert.Equal(key, WpfKeys.ToShortcut(WpfKeys.ToWpf(key)));
        }
        Assert.Equal(ShortcutKey.None, WpfKeys.ToShortcut(Key.None));
    }

    [Fact]
    public void Modifiers_have_the_same_values()
    {
        Assert.Equal(ShortcutModifiers.Alt, WpfKeys.ToShortcut(ModifierKeys.Alt));
        Assert.Equal(ShortcutModifiers.Control, WpfKeys.ToShortcut(ModifierKeys.Control));
        Assert.Equal(ShortcutModifiers.Shift, WpfKeys.ToShortcut(ModifierKeys.Shift));
        Assert.Equal(ShortcutModifiers.Windows, WpfKeys.ToShortcut(ModifierKeys.Windows));
        Assert.Equal(ModifierKeys.Control | ModifierKeys.Alt, WpfKeys.ToWpf(ShortcutModifiers.Control | ShortcutModifiers.Alt));
    }

    [Fact]
    public void The_app_and_the_shared_library_have_the_same_version() =>
        Assert.Equal(typeof(App).Assembly.GetName().Version, typeof(HotkeyChord).Assembly.GetName().Version);
}
