using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using CopyFixPaste.Core;
using static CopyFixPaste.Services.NativeMethods;

namespace CopyFixPaste.Services;

/// <summary>
/// Clipboard access through the Win32 API on the UI (STA) thread. Reads and conditional writes check
/// the sequence number while the clipboard is open, so no other program can change it in between.
/// Contention is retried with short asynchronous delays up to a deadline.
/// </summary>
internal sealed class Win32ClipboardGateway : IClipboardGateway, IDisposable
{
    private static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WriteDeadline = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly HwndSource _owner;
    private readonly uint _canIncludeInHistory;
    private readonly uint _canUploadToCloud;
    private readonly uint _excludeFromMonitoring;

    public Win32ClipboardGateway()
    {
        // A message-only window to own the clipboard (SetClipboardData fails without an owner).
        _owner = new HwndSource(new HwndSourceParameters("CopyFixPasteClipboardOwner")
        {
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            Width = 0,
            Height = 0,
            WindowStyle = 0,
        });

        _canIncludeInHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");
        _canUploadToCloud = RegisterClipboardFormat("CanUploadToCloudClipboard");
        _excludeFromMonitoring = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    }

    public uint SequenceNumber => GetClipboardSequenceNumber();

    public async Task<ClipboardReadResult> ReadTextAsync(CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (OpenClipboard(_owner.Handle))
            {
                try
                {
                    uint seq = GetClipboardSequenceNumber();
                    if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
                        return new ClipboardReadResult(ClipboardReadStatus.NoText, null, seq);

                    var handle = GetClipboardData(CF_UNICODETEXT);
                    if (handle == IntPtr.Zero)
                        return new ClipboardReadResult(ClipboardReadStatus.NoText, null, seq);

                    var ptr = GlobalLock(handle);
                    if (ptr == IntPtr.Zero)
                        return new ClipboardReadResult(ClipboardReadStatus.NoText, null, seq);
                    try
                    {
                        long chars = (long)GlobalSize(handle).ToUInt64() / 2;
                        var text = Marshal.PtrToStringUni(ptr, (int)Math.Min(chars, int.MaxValue));
                        int nul = text.IndexOf('\0');
                        if (nul >= 0) text = text[..nul];
                        return new ClipboardReadResult(ClipboardReadStatus.Ok, text, seq);
                    }
                    finally
                    {
                        GlobalUnlock(handle);
                    }
                }
                finally
                {
                    CloseClipboard();
                }
            }

            if (clock.Elapsed > ReadDeadline) return new ClipboardReadResult(ClipboardReadStatus.Busy, null, SequenceNumber);
            await Task.Delay(RetryDelay, cancellationToken);
        }
    }

    public async Task<ClipboardWriteResult> WriteTextAsync(string text, uint? expectedSequence, bool includeInHistory, Func<bool>? stillValid)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (stillValid is not null && !stillValid()) return new(ClipboardWriteStatus.Superseded);

            if (OpenClipboard(_owner.Handle))
            {
                try
                {
                    if (expectedSequence is { } expected && GetClipboardSequenceNumber() != expected)
                        return new(ClipboardWriteStatus.Changed);

                    if (!EmptyClipboard()) return new(ClipboardWriteStatus.Failed);
                    if (!SetUnicodeText(text)) return new(ClipboardWriteStatus.Failed);

                    if (!includeInHistory)
                    {
                        SetDword(_canIncludeInHistory, 0);
                        SetDword(_canUploadToCloud, 0);
                        SetDword(_excludeFromMonitoring, 0);
                    }

                    return new(ClipboardWriteStatus.Written, GetClipboardSequenceNumber());
                }
                finally
                {
                    CloseClipboard();
                }
            }

            if (clock.Elapsed > WriteDeadline) return new(ClipboardWriteStatus.Busy);
            await Task.Delay(RetryDelay);
        }
    }

    private static bool SetUnicodeText(string text)
    {
        int bytes = (text.Length + 1) * 2;
        var mem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
        if (mem == IntPtr.Zero) return false;

        var ptr = GlobalLock(mem);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(mem);
            return false;
        }

        try
        {
            Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
            Marshal.WriteInt16(ptr, text.Length * 2, 0);
        }
        finally
        {
            GlobalUnlock(mem);
        }

        if (SetClipboardData(CF_UNICODETEXT, mem) == IntPtr.Zero)
        {
            GlobalFree(mem);
            return false;
        }

        return true; // the system owns the memory now
    }

    private static void SetDword(uint format, int value)
    {
        if (format == 0) return;
        var mem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)4);
        if (mem == IntPtr.Zero) return;
        var ptr = GlobalLock(mem);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(mem);
            return;
        }
        Marshal.WriteInt32(ptr, value);
        GlobalUnlock(mem);
        if (SetClipboardData(format, mem) == IntPtr.Zero) GlobalFree(mem);
    }

    public void Dispose() => _owner.Dispose();
}
