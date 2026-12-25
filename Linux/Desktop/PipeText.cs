using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CopyFixPaste.Linux.Desktop;

/// <summary>Text through the pipes the desktop hands out for clipboard content. Both calls block, so run them off the app's thread.</summary>
internal static class PipeText
{
    /// <summary>errno EAGAIN: nothing to read yet, or no room to write. The pipes may be non-blocking.</summary>
    private const int TryAgain = 11;

    /// <summary>A write of at most this size to a pipe succeeds completely or not at all, so a retry repeats nothing.</summary>
    private const int AtomicWrite = 4096;

    public static string Read(SafeFileHandle pipe, TimeSpan timeout)
    {
        using var stream = new FileStream(pipe, FileAccess.Read, 0);
        using var all = new MemoryStream();
        var buffer = new byte[65536];
        var clock = Stopwatch.StartNew();
        while (true)
        {
            int count = Retry(() => stream.Read(buffer), clock, timeout);
            if (count == 0) return Encoding.UTF8.GetString(all.GetBuffer(), 0, (int)all.Length);
            all.Write(buffer, 0, count);
        }
    }

    public static void Write(SafeFileHandle pipe, string text, TimeSpan timeout)
    {
        using var stream = new FileStream(pipe, FileAccess.Write, 0);
        var bytes = Encoding.UTF8.GetBytes(text);
        var clock = Stopwatch.StartNew();
        for (int start = 0; start < bytes.Length; start += AtomicWrite)
        {
            int from = start;
            Retry(() =>
            {
                stream.Write(bytes, from, Math.Min(AtomicWrite, bytes.Length - from));
                return 0;
            }, clock, timeout);
        }
    }

    private static int Retry(Func<int> action, Stopwatch clock, TimeSpan timeout)
    {
        while (true)
        {
            if (clock.Elapsed >= timeout) throw new TimeoutException("The other app did not finish handing over or taking the text.");
            try
            {
                return action();
            }
            catch (IOException ex) when (ex.HResult == TryAgain)
            {
                Thread.Sleep(5);
            }
        }
    }
}
