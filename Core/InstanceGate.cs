using CopyFixPaste.Services;

namespace CopyFixPaste.Core;

/// <summary>Waiting for the single-instance mutex that another copy holds.</summary>
internal interface IInstanceMutex
{
    /// <summary>True when this process got the mutex within <paramref name="timeout"/>, also when it was abandoned.</summary>
    bool Wait(TimeSpan timeout);
}

/// <summary>The real named mutex.</summary>
internal sealed class InstanceMutex(Mutex mutex) : IInstanceMutex
{
    public bool Wait(TimeSpan timeout)
    {
        try
        {
            return mutex.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            return true; // the other copy ended without releasing it; it is ours now
        }
    }
}

/// <summary>What a start that found another copy asks it to do.</summary>
internal enum InstanceSignal
{
    ShowSettings,
    Exit,
}

/// <summary>
/// One instance per user session: a second one would add a second tray icon and fail to register every shortcut.
/// Decides what a start does when another copy holds the mutex.
/// </summary>
internal static class InstanceGate
{
    /// <summary>How long a start after an update or an install waits for the previous copy to let go of the mutex.</summary>
    public static readonly TimeSpan WaitForPreviousCopy = TimeSpan.FromSeconds(30);

    /// <summary>How long an uninstall waits for the running copy to exit after asking it to.</summary>
    public static readonly TimeSpan WaitForRunningCopy = TimeSpan.FromSeconds(10);

    /// <summary>
    /// True when this start may run: it created the mutex, or got it after waiting. A start after an update or an
    /// install (<see cref="CommandLine.AfterUpdate"/>, <see cref="CommandLine.WaitPid"/>) waits for the previous copy,
    /// whose process may have exited before its mutex was free; an uninstall asks the running copy to exit and waits;
    /// any other start asks the running copy to show Settings and ends.
    /// </summary>
    public static bool Take(CommandLine args, bool createdOwned, IInstanceMutex mutex, Action<InstanceSignal> signal,
        TimeSpan? waitForPrevious = null, TimeSpan? waitForRunning = null)
    {
        if (createdOwned) return true;

        if (args.Uninstall)
        {
            signal(InstanceSignal.Exit);
            return mutex.Wait(waitForRunning ?? WaitForRunningCopy);
        }
        if (args.AfterUpdate is not null || args.WaitPid is not null)
        {
            if (mutex.Wait(waitForPrevious ?? WaitForPreviousCopy)) return true;
            Diagnostics.Log("instance", "the previous copy did not exit in time");
            return false;
        }

        signal(InstanceSignal.ShowSettings);
        return false;
    }
}
