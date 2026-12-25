using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using CopyFixPaste.Configuration;

namespace CopyFixPaste.Tests;

/// <summary>
/// Leaving a shortcut recorder with the real keyboard focus. The window is shown far off the screen and never
/// activated, so the app in front keeps its focus.
/// </summary>
public sealed class RecorderFocusTests
{
    private static readonly string[] Recorders = ["txtSelectionHotkey", "txtClipboardHotkey", "txtModeSelection", "txtModeClipboard", "txtModeSecondKey"];

    [Fact]
    public void Esc_leaves_a_recorder_and_restores_its_keys() => InEachRecorder((w, box) =>
        box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(w)!, 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        }));

    /// <summary>With Ctrl held, WPF's own "next" control is the next recorder, which then waited for keys as well.</summary>
    [Fact]
    public void Leaving_a_recorder_while_Ctrl_is_held_does_not_start_the_next_one() => InEachRecorder((w, box) =>
    {
        var keys = new byte[256];
        keys[0x11] = keys[0xA2] = 0x80; // Ctrl and left Ctrl, for this thread only
        NativeTest.SetKeyboardState(keys);
        try
        {
            Assert.Equal(ModifierKeys.Control, Keyboard.Modifiers);
            box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(w)!, 0, Key.Escape)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            });
        }
        finally
        {
            NativeTest.SetKeyboardState(new byte[256]);
        }
    });

    [Fact]
    public void A_click_on_an_empty_part_of_the_window_does_the_same() => InEachRecorder((w, _) => Press((UIElement)w.Content));

    [Fact]
    public void A_click_on_the_title_bar_does_the_same() => InEachRecorder((w, _) =>
        NativeTest.SendMessage(new WindowInteropHelper(w).Handle, 0x00A4, 0, 0)); // the right button: the left one starts a drag

    [Fact]
    public void A_click_in_the_recorder_itself_keeps_it_recording() => UiThread.Run(() =>
    {
        using var h = Open();
        var box = h.Window.txtSelectionHotkey;
        h.Window.tabs.SelectedItem = h.Window.tabShortcuts;
        h.Window.UpdateLayout();
        Assert.True(box.Focus());

        Press(box);

        Assert.True(box.IsKeyboardFocused);
        Assert.True(h.Hotkeys.IsSuspended);
    });

    [Fact]
    public void The_clear_button_still_clears() => UiThread.Run(() =>
    {
        using var h = Open();
        var w = h.Window;
        w.tabs.SelectedItem = w.tabShortcuts;
        w.UpdateLayout();
        Assert.True(w.txtSelectionHotkey.Focus());
        var clear = ((DockPanel)w.txtSelectionHotkey.Parent).Children.OfType<Button>().Single();

        Press(clear);
        clear.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.Equal("", w.txtSelectionHotkey.Text);
        Assert.False(h.Hotkeys.IsSuspended);
    });

    private static void InEachRecorder(Action<SettingsWindow, TextBox> leave) => UiThread.Run(() =>
    {
        using var h = Open();
        var w = h.Window;
        foreach (var name in Recorders)
        {
            var box = (TextBox)w.FindName(name);
            w.tabs.SelectedItem = name.StartsWith("txtMode", StringComparison.Ordinal) ? w.tabModes : w.tabShortcuts;
            w.UpdateLayout();
            var before = box.Text;
            Assert.NotEqual("", before);

            Assert.True(box.Focus(), name);
            Assert.True(box.IsKeyboardFocused, name);
            Assert.NotEqual(before, box.Text); // it asks for the keys
            Assert.True(h.Hotkeys.IsSuspended, name);

            leave(w, box);

            Assert.False(box.IsKeyboardFocused, name);
            Assert.Equal(before, box.Text);
            Assert.False(h.Hotkeys.IsSuspended, name);
            Assert.False(w.HasAnyChange(), name);
        }
    });

    private static SettingsHarness Open()
    {
        var h = new SettingsHarness(config =>
        {
            config.Shortcuts.MainShortcutBehavior = MainShortcutBehavior.SecondKey;
            config.Modes[0].SelectionShortcut = "Ctrl+Shift+Alt+1";
            config.Modes[0].ClipboardShortcut = "Ctrl+Shift+Alt+2";
        });
        var w = h.Window;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        (w.Left, w.Top) = (-32000, -32000);
        w.ShowActivated = w.ShowInTaskbar = false;
        w.HeldModifiers = () => ModifierKeys.None;
        w.Show();
        return h;
    }

    private static void Press(UIElement element) =>
        element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent });

    private static class NativeTest
    {
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
        public static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

        /// <summary>Sets the keys as the calling thread sees them; the real keyboard and other apps are not affected.</summary>
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool SetKeyboardState(byte[] keys);
    }
}
