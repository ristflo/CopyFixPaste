namespace CopyFixPaste.Linux.Tests;

public class AppThreadTests
{
    [Fact]
    public void Everything_runs_on_one_thread_also_after_waiting()
    {
        int start = Environment.CurrentManagedThreadId;
        int afterWait = 0, posted = 0;

        int result = AppThread.Run(async thread =>
        {
            await Task.Delay(1);
            afterWait = Environment.CurrentManagedThreadId;
            var done = new TaskCompletionSource();
            await Task.Run(() => thread.Post(() =>
            {
                posted = Environment.CurrentManagedThreadId;
                done.SetResult();
            }));
            await done.Task;
            return 7;
        });

        Assert.Equal((7, start, start), (result, afterWait, posted));
    }

    [Fact]
    public void A_failure_reaches_the_caller() =>
        Assert.Throws<InvalidOperationException>(() => AppThread.Run(async _ =>
        {
            await Task.Yield();
            throw new InvalidOperationException();
        }));
}
