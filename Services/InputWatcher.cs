using System.Runtime.InteropServices;
using CopyFixPaste.Core;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste.Services;

/// <summary>
/// Low-level keyboard and mouse hooks on a dedicated thread with its own message loop, so a busy UI
/// thread can never delay the user's input. A key press or a click counts unless it goes to one of CopyFixPaste's own
/// windows (the mode popup, the questions, Settings), which never move the caret in the source app. Once the questions
/// before a rewrite are answered, keys pressed there count too: someone typing in Settings shouldn't lose the focus to
/// a paste. Installed only while a selection is rewritten, from just before the copy to the paste.
/// </summary>
/// <remarks>Windows drops a hook without notice if its thread doesn't answer in time, so the hooks do next to nothing.</remarks>
internal sealed class InputWatcher : IInputWatch
{
    private readonly Action _onUserInput;
    private readonly LowLevelHookProc _keyboardProc;
    private readonly LowLevelHookProc _mouseProc;
    private const int Starting = 0, Running = 1, Disposed = 2;
    private const uint WM_APP_UNHOOK = 0x8000; // WM_APP

    private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private volatile bool _countOwnWindows;
    private uint _threadId;
    private int _state = Starting;
    private bool _signalled;            // hook thread only
    private IntPtr _keyboard, _mouse;   // hook thread only

    // Offsets of the flags field; reading it directly avoids marshalling the whole struct for every event.
    private static readonly int KeyboardFlagsOffset = (int)Marshal.OffsetOf<KBDLLHOOKSTRUCT>(nameof(KBDLLHOOKSTRUCT.flags));
    private static readonly int MouseFlagsOffset = (int)Marshal.OffsetOf<MSLLHOOKSTRUCT>(nameof(MSLLHOOKSTRUCT.flags));
    private static readonly int MousePointOffset = (int)Marshal.OffsetOf<MSLLHOOKSTRUCT>(nameof(MSLLHOOKSTRUCT.pt));
    private static readonly uint SelfProcessId = (uint)Environment.ProcessId;

    public InputWatcher(Action onUserInput)
    {
        _onUserInput = onUserInput;
        _keyboardProc = KeyboardHook; // keep the delegates alive while the hooks exist
        _mouseProc = MouseHook;
        _thread = new Thread(Run) { IsBackground = true, Name = "CopyFixPaste input watch" };
        _thread.Start();
    }

    public Task<bool> Started => _started.Task;

    public void CountKeysInOwnWindows() => _countOwnWindows = true;

    private void Run()
    {
        var module = GetModuleHandle(null);
        _keyboard = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
        _mouse = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
        bool installed = _keyboard != IntPtr.Zero && _mouse != IntPtr.Zero;
        if (!installed) Diagnostics.Log("paste", $"Input hook failed ({Marshal.GetLastWin32Error()}); the result will not be pasted.");

        try
        {
            // The hook calls gave this thread a message queue. Once Running, the loop below ends only on the
            // WM_QUIT that Dispose posts, so Dispose never posts to a thread that is gone (and whose id
            // Windows might have reused). If Dispose came first, it posted nothing and we just leave.
            _threadId = GetCurrentThreadId();
            if (Interlocked.CompareExchange(ref _state, Running, Starting) != Starting) return;
            _started.TrySetResult(installed);

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APP_UNHOOK) Unhook();
            }
        }
        finally
        {
            Unhook();
            _started.TrySetResult(false);
            // The message loop ended by itself: nothing is noted any more, so the result must not be pasted.
            if (Volatile.Read(ref _state) != Disposed && !_signalled) _onUserInput();
        }
    }

    private void Unhook()
    {
        if (_keyboard != IntPtr.Zero) UnhookWindowsHookEx(_keyboard);
        if (_mouse != IntPtr.Zero) UnhookWindowsHookEx(_mouse);
        _keyboard = _mouse = IntPtr.Zero;
    }

    private IntPtr KeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && !_signalled && wParam is (WM_KEYDOWN or WM_SYSKEYDOWN) &&
            ((uint)Marshal.ReadInt32(lParam, KeyboardFlagsOffset) & LLKHF_INJECTED) == 0 &&
            (_countOwnWindows || CountsAsUserInput(ProcessOf(GetForegroundWindow()), SelfProcessId)))
        {
            Signal();
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && !_signalled && IsUserClick(wParam, lParam)) Signal();
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    /// <summary>For a low-level mouse hook: a button the user pressed outside CopyFixPaste's own windows.</summary>
    internal static bool IsUserClick(IntPtr wParam, IntPtr lParam) =>
        wParam is (WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN) &&
        ((uint)Marshal.ReadInt32(lParam, MouseFlagsOffset) & LLMHF_INJECTED) == 0 &&
        CountsAsUserInput(ProcessAt(lParam), SelfProcessId);

    /// <summary>The process of the window under the click; 0 when unknown. Two cheap calls, fine in a low-level hook.</summary>
    private static uint ProcessAt(IntPtr lParam)
    {
        var point = new POINT { X = Marshal.ReadInt32(lParam, MousePointOffset), Y = Marshal.ReadInt32(lParam, MousePointOffset + 4) };
        return ProcessOf(WindowFromPoint(point));
    }

    private static uint ProcessOf(IntPtr window) =>
        window != IntPtr.Zero && GetWindowThreadProcessId(window, out uint processId) != 0 ? processId : 0;

    /// <summary>A click or key counts unless it goes to a window of this process. An unknown window (0) counts, to be safe.</summary>
    internal static bool CountsAsUserInput(uint windowProcessId, uint selfProcessId) =>
        windowProcessId == 0 || windowProcessId != selfProcessId;

    private void Signal()
    {
        _signalled = true;
        try { _onUserInput(); }
        catch (Exception ex) { Diagnostics.Error("paste", ex); }

        // One click or key press is all that matters; stop intercepting input right away.
        PostThreadMessage(GetCurrentThreadId(), WM_APP_UNHOOK, IntPtr.Zero, IntPtr.Zero);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, Disposed) == Running)
            PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }
}
