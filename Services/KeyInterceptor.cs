using System.Runtime.InteropServices;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste.Services;

/// <summary>
/// Offers every key the user presses or releases to a handler, which may keep it from all apps, and reports clicks
/// outside CopyFixPaste. Like <see cref="InputWatcher"/> it uses low-level hooks on a thread of its own. Injected input,
/// such as the copy keystroke, always passes.
/// </summary>
internal sealed class KeyInterceptor : IDisposable
{
    private static readonly int FlagsOffset = (int)Marshal.OffsetOf<KBDLLHOOKSTRUCT>(nameof(KBDLLHOOKSTRUCT.flags));

    private readonly Func<int, bool, bool> _onKey;
    private readonly Action _onClick;
    private readonly LowLevelHookProc _keyboardProc;
    private readonly LowLevelHookProc _mouseProc;
    private readonly ManualResetEventSlim _ready = new();
    private uint _threadId;
    private bool _installed;
    private int _disposed;

    private KeyInterceptor(Func<int, bool, bool> onKey, Action onClick)
    {
        _onKey = onKey;
        _onClick = onClick;
        _keyboardProc = KeyboardHook; // keep the delegates alive while the hooks exist
        _mouseProc = MouseHook;
        new Thread(Run) { IsBackground = true, Name = "CopyFixPaste second key" }.Start();
        _ready.Wait(); // installing takes well under a millisecond
        _ready.Dispose();
    }

    /// <summary>Returns null when Windows refuses the keyboard hook.</summary>
    public static KeyInterceptor? Start(Func<int, bool, bool> onKey, Action onClick)
    {
        var interceptor = new KeyInterceptor(onKey, onClick);
        return interceptor._installed ? interceptor : null;
    }

    private void Run()
    {
        var module = GetModuleHandle(null);
        var keyboard = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
        int error = Marshal.GetLastWin32Error();
        var mouse = keyboard == IntPtr.Zero ? IntPtr.Zero : SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
        _threadId = GetCurrentThreadId();
        _installed = keyboard != IntPtr.Zero;
        _ready.Set();
        if (!_installed)
        {
            Diagnostics.Log("second-key", $"Keyboard hook failed ({error}); using the default mode.");
            return;
        }

        if (mouse == IntPtr.Zero)
        {
            Diagnostics.Log("second-key", "Mouse hook failed; the result will not be pasted.");
            _onClick(); // a click would go unnoticed
        }

        // The hook calls gave this thread a message queue, so the WM_QUIT that Dispose posts always arrives.
        while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
        UnhookWindowsHookEx(keyboard);
        if (mouse != IntPtr.Zero) UnhookWindowsHookEx(mouse);
    }

    private IntPtr KeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && ((uint)Marshal.ReadInt32(lParam, FlagsOffset) & LLKHF_INJECTED) == 0)
        {
            try
            {
                // The virtual key is the first field.
                if (_onKey(Marshal.ReadInt32(lParam), wParam is (WM_KEYDOWN or WM_SYSKEYDOWN))) return 1;
            }
            catch (Exception ex)
            {
                Diagnostics.Error("second-key", ex);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && InputWatcher.IsUserClick(wParam, lParam)) _onClick();
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }
}
