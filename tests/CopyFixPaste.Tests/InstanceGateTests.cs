using System.Diagnostics;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public sealed class InstanceGateTests
{
    /// <summary>A mutex the other copy lets go of after <paramref name="freeAfter"/> (never when null).</summary>
    private sealed class FakeMutex(TimeSpan? freeAfter) : IInstanceMutex
    {
        private readonly Stopwatch _since = Stopwatch.StartNew();

        public List<TimeSpan> Waits { get; } = [];

        public bool Wait(TimeSpan timeout)
        {
            Waits.Add(timeout);
            if (freeAfter is not { } free) return false;
            var left = free - _since.Elapsed;
            if (left > timeout) return false;
            if (left > TimeSpan.Zero) Thread.Sleep(left);
            return true;
        }
    }

    [Fact]
    public void The_first_copy_takes_it_without_waiting_or_signalling()
    {
        var mutex = new FakeMutex(null);
        var signals = new List<InstanceSignal>();

        Assert.True(InstanceGate.Take(new CommandLine(), createdOwned: true, mutex, signals.Add));

        Assert.Empty(mutex.Waits);
        Assert.Empty(signals);
    }

    [Theory]
    [InlineData("--wait-pid", "1234")]
    [InlineData("--after-update", "2.0")]
    public void A_start_after_an_update_or_install_waits_for_the_mutex_of_the_old_copy(string argument, string value)
    {
        var mutex = new FakeMutex(TimeSpan.FromMilliseconds(100));
        var signals = new List<InstanceSignal>();

        Assert.True(InstanceGate.Take(CommandLine.Parse([argument, value]), createdOwned: false, mutex, signals.Add));

        Assert.Equal([InstanceGate.WaitForPreviousCopy], mutex.Waits);
        Assert.Empty(signals); // the old copy is exiting; it is not asked to show Settings
    }

    [Fact]
    public void A_start_after_an_update_gives_up_when_the_old_copy_keeps_the_mutex()
    {
        var mutex = new FakeMutex(null);
        var signals = new List<InstanceSignal>();

        Assert.False(InstanceGate.Take(CommandLine.Parse(["--wait-pid", "1234"]), createdOwned: false, mutex, signals.Add,
            waitForPrevious: TimeSpan.FromMilliseconds(10)));

        Assert.Empty(signals);
    }

    [Fact]
    public void A_second_start_asks_the_running_copy_for_Settings_and_ends()
    {
        var mutex = new FakeMutex(TimeSpan.FromMilliseconds(100));
        var signals = new List<InstanceSignal>();

        Assert.False(InstanceGate.Take(new CommandLine(), createdOwned: false, mutex, signals.Add));

        Assert.Equal([InstanceSignal.ShowSettings], signals);
        Assert.Empty(mutex.Waits);
    }

    [Fact]
    public void An_uninstall_asks_the_running_copy_to_exit_and_takes_over()
    {
        var mutex = new FakeMutex(TimeSpan.FromMilliseconds(50));
        var signals = new List<InstanceSignal>();

        Assert.True(InstanceGate.Take(CommandLine.Parse(["--uninstall"]), createdOwned: false, mutex, signals.Add));

        Assert.Equal([InstanceSignal.Exit], signals);
        Assert.Equal([InstanceGate.WaitForRunningCopy], mutex.Waits);
    }

    [Fact]
    public void An_abandoned_mutex_counts_as_taken()
    {
        var name = $@"Local\CopyFixPaste.Tests.{Guid.NewGuid():N}";
        var holder = new Thread(() =>
        {
            var abandoned = new Mutex(initiallyOwned: true, name);
            GC.KeepAlive(abandoned); // the thread ends without releasing it
        });
        holder.Start();
        holder.Join();
        using var mutex = new Mutex(initiallyOwned: false, name);

        Assert.True(new InstanceMutex(mutex).Wait(TimeSpan.FromSeconds(1)));
        mutex.ReleaseMutex();
    }
}
