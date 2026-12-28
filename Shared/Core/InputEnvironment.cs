namespace CopyFixPaste.Core;

/// <summary>Which pair of keystrokes Rewrite selection sends to copy the selection and to paste the result.</summary>
internal enum KeystrokeStyle
{
    /// <summary>Ctrl+C and Ctrl+V.</summary>
    Standard,
    /// <summary>Ctrl+Insert and Shift+Insert, for apps that give Ctrl+C or Ctrl+V another meaning.</summary>
    Insert,
}

internal sealed record ForegroundInfo(IntPtr Window, int ProcessId, string ProcessName, string WindowClass, bool? IsElevated,
    IntPtr Focus = default)
{
    public bool Matches(IntPtr window, IntPtr focus) =>
        Window == window && (focus == IntPtr.Zero || Focus == focus);
}

internal enum ClipboardOwnerRelation
{
    /// <summary>No owner window, or its process can't be identified.</summary>
    Unknown,
    /// <summary>The focused app's process, a process with the same executable, or one of its child processes
    /// (Electron and WebView2 apps write the clipboard from a helper process).</summary>
    SameApp,
    OtherApp,
}

internal static class VirtualKeys
{
    /// <summary>Shift, Ctrl, Alt, left Win and right Win.</summary>
    public static readonly IReadOnlyList<int> Modifiers = [0x10, 0x11, 0x12, 0x5B, 0x5C];
}

/// <summary>Notes the user's clicks and key presses until it is disposed.</summary>
internal interface IInputWatch : IDisposable
{
    /// <summary>True once clicks and key presses are noted, false when they can't be.</summary>
    Task<bool> Started { get; }

    /// <summary>From now on, a key pressed in one of CopyFixPaste's own windows counts too.</summary>
    void CountKeysInOwnWindows();
}

/// <summary>
/// The parts of Windows that selection capture, paste-back and the input watch need, behind an interface
/// so that their logic can be tested.
/// </summary>
internal interface IInputEnvironment
{
    /// <summary>The foreground window with its process, elevation, window class and focused control.</summary>
    ForegroundInfo? GetForeground();
    /// <summary>The foreground window's handle alone. Cheap, for loops that only wait for a window.</summary>
    IntPtr ForegroundWindow { get; }
    bool AnyKeyDown(IReadOnlyList<int> virtualKeys);
    /// <summary>Injects the copy keystroke. Returns false when Windows did not accept the input.</summary>
    bool SendCopy(KeystrokeStyle style);
    /// <summary>Injects the paste keystroke. Returns false when Windows did not accept the input.</summary>
    bool SendPaste(KeystrokeStyle style);
    /// <summary>How the current clipboard owner relates to the focused app.</summary>
    ClipboardOwnerRelation GetClipboardOwnerRelation(ForegroundInfo foreground);
    /// <summary>
    /// Sends an unassigned key while the user still holds the shortcut, so releasing Alt or Win afterwards
    /// doesn't open the app's menu bar or the Start menu.
    /// </summary>
    void SendMaskKey();
    /// <summary>Asks Windows to bring the window to the front.</summary>
    bool ActivateWindow(IntPtr window);
    /// <summary>
    /// Calls <paramref name="onUserInput"/> when the user presses a key or a mouse button (not mouse moves,
    /// not the wheel, not injected input) until the returned object is disposed. Clicks on CopyFixPaste's own windows
    /// don't count, and neither do keys pressed there before <see cref="IInputWatch.CountKeysInOwnWindows"/>.
    /// </summary>
    IInputWatch WatchUserInput(Action onUserInput);
    /// <summary>
    /// Passes each key press (true) and release (false) of the user to <paramref name="onKey"/>, with its virtual-key
    /// code, before any app sees it; returning true keeps it from them. During a press, <see cref="AnyKeyDown"/> still
    /// gives the state before it. <paramref name="onClick"/> reports clicks outside CopyFixPaste. Both run on another
    /// thread, until the returned object is disposed. Null when the keys can't be intercepted.
    /// </summary>
    IDisposable? InterceptKeys(Func<int, bool, bool> onKey, Action onClick);
    bool SelfIsElevated { get; }
    int SelfProcessId { get; }
}
