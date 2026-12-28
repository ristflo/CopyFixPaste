using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

/// <summary>The keyboard during the wait for a second key: what is taken from the app and what it chooses.</summary>
public class SecondKeyListenerTests
{
    private const int Shift = 0xA0, Ctrl = 0xA2, Alt = 0xA4, Esc = 0x1B, C = 0x43, F = 0x46, P = 0x50;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private readonly SteppedClock _clock = new(DateTimeOffset.UnixEpoch);
    private readonly FakeEnvironment _env = new() { Down = [] };

    private Task<SecondKeyChoice> Start(CancellationToken ct = default)
    {
        var keys = new Dictionary<HotkeyChord, string>
        {
            [new(ShortcutKey.P, ShortcutModifiers.None)] = "prompt",
            [new(ShortcutKey.P, ShortcutModifiers.Control)] = "ctrl-p",
        };
        return new SecondKeyListener(_env, _clock).WaitAsync(TestChords.Parse("Ctrl+Shift+Alt+F"), keys, Timeout, KeysReleased, ct);
    }

    /// <summary>What whoever notes input next does; by default it is ready at once.</summary>
    private Func<Task> KeysReleased { get; set; } = () => Task.CompletedTask;

    private bool Press(int key) => _env.OnKey!(key, true);

    private bool Release(int key) => _env.OnKey!(key, false);

    /// <summary>The shortcut's keys are still down, as Windows sees them: the side-specific codes and the general ones.</summary>
    private void HoldShortcut() => _env.Down = [Shift, Ctrl, Alt, 0x10, 0x11, 0x12, F];

    private static Task<SecondKeyChoice> Soon(Task<SecondKeyChoice> task) => task.WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task A_second_key_chooses_its_mode_and_never_reaches_the_app()
    {
        var wait = Start();

        Assert.True(Press(P));
        Assert.True(Press(P)); // the keyboard repeats a held key
        Assert.False(wait.IsCompleted); // the key is still down
        Assert.True(Release(P));

        Assert.Equal(new(SecondKeyOutcome.Mode, "prompt"), await Soon(wait));
        Assert.Null(_env.OnKey); // the keyboard is given back
    }

    [Fact]
    public async Task Modifiers_pressed_with_the_second_key_count()
    {
        var wait = Start();
        Press(Ctrl);
        Press(P);
        Release(P);
        Release(Ctrl);

        Assert.Equal("ctrl-p", (await Soon(wait)).ModeId);
    }

    [Fact]
    public async Task Modifiers_still_held_from_the_shortcut_do_not_count()
    {
        HoldShortcut();
        var wait = Start();

        Assert.True(Press(F)); // a repeat, not a second press
        Press(P);
        Release(P);
        Assert.Equal("prompt", (await Soon(wait)).ModeId);
    }

    [Fact]
    public async Task Releasing_the_shortcut_reaches_the_app()
    {
        HoldShortcut();
        var wait = Start();

        Assert.All(new[] { F, Alt, Shift, Ctrl }, key => Assert.False(Release(key)));

        _env.Down = [];
        Press(P);
        Release(P);
        await Soon(wait);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_shortcut_pressed_again_uses_the_default_mode_at_once(bool modifiersHeld)
    {
        int[] keys = modifiersHeld ? [F] : [Ctrl, Shift, Alt, F];
        if (modifiersHeld)
        {
            HoldShortcut();
            _env.Down!.Remove(F);
        }
        var wait = Start();
        foreach (var key in keys) Press(key);
        foreach (var key in keys) Release(key);

        Assert.Equal(new(SecondKeyOutcome.DefaultMode), await Soon(wait)); // the clock never moved
    }

    [Fact]
    public async Task The_time_runs_out_to_the_default_mode()
    {
        var wait = Start();
        Assert.True(Press(C)); // no mode's key: ignored, and kept from the app
        Release(C);
        _clock.Advance(Timeout - TimeSpan.FromMilliseconds(1));
        Assert.False(wait.IsCompleted);

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(new(SecondKeyOutcome.DefaultMode), await Soon(wait));
    }

    [Fact]
    public async Task Keys_already_down_when_the_time_runs_out_still_choose()
    {
        var wait = Start();
        Press(Ctrl);
        _clock.Advance(Timeout);
        await Task.Delay(50); // the wait goes on because Ctrl is down
        Assert.False(wait.IsCompleted);
        Press(P);
        Release(P);
        Release(Ctrl);

        Assert.Equal("ctrl-p", (await Soon(wait)).ModeId);
    }

    [Fact]
    public async Task A_missed_release_gives_the_keyboard_back_all_the_same()
    {
        var wait = Start();
        Press(P);
        while (_clock.PendingTimers < 2) await Task.Delay(5); // the release timeout runs next to the wait's own

        _clock.Advance(SecondKeyListener.ReleaseTimeout);
        Assert.Equal("prompt", (await Soon(wait)).ModeId);
        Assert.Null(_env.OnKey);
    }

    [Fact]
    public async Task Esc_cancels_and_a_click_is_reported()
    {
        var wait = Start();
        _env.OnClick!();
        Press(Esc);
        Release(Esc);

        Assert.Equal(new(SecondKeyOutcome.Cancelled, UserActed: true), await Soon(wait));
    }

    [Fact]
    public async Task Input_counts_until_the_next_watch_runs()
    {
        var watchRuns = new TaskCompletionSource();
        var releasing = new TaskCompletionSource();
        KeysReleased = () =>
        {
            releasing.SetResult();
            return watchRuns.Task;
        };
        var wait = Start();
        _env.Down = [Ctrl];
        Press(P);
        Release(P);
        await releasing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(Press(Ctrl)); // held from the shortcut: only a repeat
        Assert.False(Press(C)); // reaches the app
        watchRuns.SetResult();

        Assert.Equal(new(SecondKeyOutcome.Mode, "prompt", UserActed: true), await Soon(wait));
        Assert.Null(_env.OnKey);
    }

    [Fact]
    public async Task A_repeat_of_a_held_key_after_the_wait_does_not_count()
    {
        KeysReleased = () =>
        {
            Assert.False(Press(Ctrl));
            return Task.CompletedTask;
        };
        var wait = Start();
        _env.Down = [Ctrl];
        Press(P);
        Release(P);

        Assert.Equal(new(SecondKeyOutcome.Mode, "prompt"), await Soon(wait));
    }

    [Fact]
    public async Task Cancellation_gives_the_keyboard_back()
    {
        using var cts = new CancellationTokenSource();
        var wait = Start(cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Soon(wait));
        Assert.Null(_env.OnKey);
    }

    [Fact]
    public async Task Without_a_keyboard_hook_the_default_mode_is_used_without_waiting()
    {
        _env.CanIntercept = false;

        Assert.Equal(new(SecondKeyOutcome.DefaultMode), await Start());
    }
}
