using System.Collections.Concurrent;

namespace CopyFixPaste.Linux;

/// <summary>
/// The app's one thread, in place of the UI thread a window system would give it: the coordinator and the
/// notifications expect that their calls never overlap.
/// </summary>
internal sealed class AppThread : SynchronizationContext
{
    private readonly BlockingCollection<Action> _work = [];

    public override void Post(SendOrPostCallback d, object? state) => Post(() => d(state));

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    public void Post(Action action)
    {
        try { _work.Add(action); }
        catch (InvalidOperationException) { } // ended: nothing waits for it any more
    }

    /// <summary>Runs <paramref name="main"/> and everything it posts on the calling thread, and returns its result.</summary>
    public static int Run(Func<AppThread, Task<int>> main)
    {
        var thread = new AppThread();
        var previous = Current;
        SetSynchronizationContext(thread);
        try
        {
            var running = main(thread);
            _ = running.ContinueWith(_ => thread._work.CompleteAdding(), TaskScheduler.Default);
            foreach (var action in thread._work.GetConsumingEnumerable()) action();
            return running.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }
}
