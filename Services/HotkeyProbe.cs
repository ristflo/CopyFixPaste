using System.Windows.Input;
using System.Windows.Interop;
using CopyFixPaste.Core;

namespace CopyFixPaste.Services;

/// <summary>Says whether another program holds a key combination right now.</summary>
internal interface IHotkeyProbe
{
    bool IsInUse(HotkeyChord chord);
}

/// <summary>
/// Tries to register a chord on a message-only window and unregisters it at once: a refusal means another app or
/// Windows holds it. Never use it for the app's own registered shortcuts, which would always look taken. Results
/// are kept for the lifetime of the probe (one Settings window), so recording the same keys twice costs nothing.
/// </summary>
internal sealed class HotkeyProbe : IHotkeyProbe, IDisposable
{
    private const int ProbeId = 0xBF00; // any id in 0x0000–0xBFFF works for an application
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly Dictionary<HotkeyChord, bool> _results = [];
    private HwndSource? _window;

    public bool IsInUse(HotkeyChord chord)
    {
        if (_results.TryGetValue(chord, out bool known)) return known;

        _window ??= new HwndSource(new HwndSourceParameters("CopyFixPaste hotkey probe") { ParentWindow = HwndMessage, WindowStyle = 0 });
        bool free = NativeMethods.RegisterHotKey(_window.Handle, ProbeId, Modifiers(chord.Modifiers) | NativeMethods.MOD_NOREPEAT, (uint)chord.VirtualKey);
        if (free) NativeMethods.UnregisterHotKey(_window.Handle, ProbeId);
        _results[chord] = !free;
        return !free;
    }

    private static uint Modifiers(ModifierKeys modifiers)
    {
        uint result = 0;
        if (modifiers.HasFlag(ModifierKeys.Alt)) result |= NativeMethods.MOD_ALT;
        if (modifiers.HasFlag(ModifierKeys.Control)) result |= NativeMethods.MOD_CONTROL;
        if (modifiers.HasFlag(ModifierKeys.Shift)) result |= NativeMethods.MOD_SHIFT;
        if (modifiers.HasFlag(ModifierKeys.Windows)) result |= NativeMethods.MOD_WIN;
        return result;
    }

    public void Dispose()
    {
        _window?.Dispose();
        _window = null;
    }
}
