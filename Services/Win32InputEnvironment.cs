using System.Diagnostics;
using System.Runtime.InteropServices;
using CopyFixPaste.Core;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste.Services;

/// <summary>The real keyboard, foreground window and clipboard owner, through Win32.</summary>
internal sealed class Win32InputEnvironment : IInputEnvironment
{
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_INSERT = 0x2D;
    private const ushort VK_C = 0x43;
    private const ushort VK_V = 0x56;
    private const ushort VK_MASK = 0xE8; // unassigned

    public bool SelfIsElevated { get; } = Environment.IsPrivilegedProcess;

    public int SelfProcessId { get; } = Environment.ProcessId;

    public IntPtr ForegroundWindow => GetForegroundWindow();

    public ForegroundInfo? GetForeground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;

        uint thread = GetWindowThreadProcessId(hwnd, out uint pid);
        var className = new char[256];
        int classNameLength = GetClassName(hwnd, className, className.Length);

        var gui = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        var focus = thread != 0 && GetGUIThreadInfo(thread, ref gui) ? gui.hwndFocus : IntPtr.Zero;

        return new ForegroundInfo(hwnd, (int)pid, ProcessName(pid) ?? "", new string(className, 0, classNameLength), IsElevated(pid), focus);
    }

    public bool SendPaste(KeystrokeStyle style)
    {
        INPUT[] inputs = style == KeystrokeStyle.Insert
            ?
            [
                Key(VK_SHIFT, 0),
                Key(VK_INSERT, KEYEVENTF_EXTENDEDKEY),
                Key(VK_INSERT, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP),
                Key(VK_SHIFT, KEYEVENTF_KEYUP),
            ]
            :
            [
                Key(VK_CONTROL, 0),
                Key(VK_V, 0),
                Key(VK_V, KEYEVENTF_KEYUP),
                Key(VK_CONTROL, KEYEVENTF_KEYUP),
            ];

        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;
    }

    public bool ActivateWindow(IntPtr window)
    {
        // Best effort. Windows lets a process take the foreground when it received the last input event.
        // That is normally the case here, because the user has just answered our popup. The mask key is
        // sent first in case it helps otherwise; whether it does was never measured. When activation
        // fails, the caller skips the paste and says so.
        SendMaskKey();
        return SetForegroundWindow(window);
    }

    public IDisposable WatchUserInput(Action onUserInput) => new InputWatcher(onUserInput);

    public IDisposable? InterceptKeys(Func<int, bool, bool> onKey, Action onClick) => KeyInterceptor.Start(onKey, onClick);

    public bool AnyKeyDown(IReadOnlyList<int> virtualKeys)
    {
        foreach (var vk in virtualKeys)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
        }
        return false;
    }

    public bool SendCopy(KeystrokeStyle style)
    {
        ushort key = style == KeystrokeStyle.Insert ? VK_INSERT : VK_C;
        uint extended = style == KeystrokeStyle.Insert ? KEYEVENTF_EXTENDEDKEY : 0;

        INPUT[] inputs =
        [
            Key(VK_CONTROL, 0),
            Key(key, extended),
            Key(key, extended | KEYEVENTF_KEYUP),
            Key(VK_CONTROL, KEYEVENTF_KEYUP),
        ];

        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;
    }

    public ClipboardOwnerRelation GetClipboardOwnerRelation(ForegroundInfo foreground)
    {
        var owner = GetClipboardOwner();
        if (owner == IntPtr.Zero) return ClipboardOwnerRelation.Unknown;
        _ = GetWindowThreadProcessId(owner, out uint ownerPid); // failure leaves the process ID at 0
        if (ownerPid == 0) return ClipboardOwnerRelation.Unknown;
        if (ownerPid == foreground.ProcessId) return ClipboardOwnerRelation.SameApp;

        var ownerName = ProcessName(ownerPid);
        if (ownerName is null) return ClipboardOwnerRelation.Unknown;
        if (ownerName.Equals(foreground.ProcessName, StringComparison.OrdinalIgnoreCase)) return ClipboardOwnerRelation.SameApp;

        // WebView2/Electron hosts: the clipboard writer can be a child of the focused app (or the reverse).
        var parents = ParentMap();
        if (IsDescendant((int)ownerPid, foreground.ProcessId, parents) || IsDescendant(foreground.ProcessId, (int)ownerPid, parents))
            return ClipboardOwnerRelation.SameApp;

        return ClipboardOwnerRelation.OtherApp;
    }

    public void SendMaskKey()
    {
        // Apps ignore the unassigned key, but it counts as "another key" between Alt/Win down and up.
        INPUT[] inputs = [Key(VK_MASK, 0), Key(VK_MASK, KEYEVENTF_KEYUP)];
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()); // best effort
    }

    private static bool IsDescendant(int pid, int ancestor, Dictionary<int, int> parents)
    {
        for (int depth = 0; depth < 8 && parents.TryGetValue(pid, out var parent) && parent != 0 && parent != pid; depth++)
        {
            if (parent == ancestor) return true;
            pid = parent;
        }
        return false;
    }

    private static Dictionary<int, int> ParentMap()
    {
        var map = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return map;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snapshot, ref entry)) return map;
            do
            {
                map[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return map;
    }

    private static INPUT Key(ushort vk, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = flags },
        },
    };

    private static string? ProcessName(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>True/false when known; null when the token cannot be read (often a higher-integrity process).</summary>
    private static bool? IsElevated(uint pid)
    {
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out var token)) return null;
            try
            {
                return GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _) ? elevated != 0 : null;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }
}
