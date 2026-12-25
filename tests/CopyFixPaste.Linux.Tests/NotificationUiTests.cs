using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Linux.Desktop;

namespace CopyFixPaste.Linux.Tests;

public class NotificationUiTests
{
    private sealed class FakeNotifier : INotifier
    {
        public event Action<uint, string>? Clicked;
        public event Action<uint>? Closed;
        public List<(uint Id, DesktopNotification Notification)> Shown { get; } = [];
        public List<uint> ClosedIds { get; } = [];
        public bool Broken { get; set; }

        public Task<uint> ShowAsync(DesktopNotification notification)
        {
            if (Broken) throw new InvalidOperationException("no notifications here");
            uint id = (uint)Shown.Count + 1;
            Shown.Add((id, notification));
            return Task.FromResult(id);
        }

        public Task CloseAsync(uint id)
        {
            ClosedIds.Add(id);
            return Task.CompletedTask;
        }

        public void Click(string key) => Clicked?.Invoke(Shown[^1].Id, key);
        public void Dismiss() => Closed?.Invoke(Shown[^1].Id);
        public string[] LastButtons => [.. Shown[^1].Notification.Buttons.Select(b => b.Key)];
    }

    /// <summary>A clock that moves only when the test says so.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<(TimeSpan Due, Action Fire)> _timers = [];
        private TimeSpan _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timers.Add((_now + dueTime, () => callback(state)));
            return new NoTimer();
        }

        public void Advance(TimeSpan time)
        {
            _now += time;
            foreach (var timer in _timers.Where(t => t.Due <= _now).ToList())
            {
                _timers.Remove(timer);
                timer.Fire();
            }
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private readonly FakeNotifier _notifier = new();
    private readonly ManualTime _time = new();
    private readonly AppConfig _config = AppConfig.CreateDefault();
    private readonly List<string> _printed = [];
    private readonly NotificationUi _ui;

    public NotificationUiTests() => _ui = new NotificationUi(_notifier, () => _config, _printed.Add, _time);

    private static SendPreview Preview => new("my private text", "Local model", null, false);

    [Fact]
    public void A_fast_rewrite_shows_only_its_result()
    {
        _ui.SetBusy(true);
        _ui.SetBusy(false);
        _ui.Notify("Rewritten", NotificationKind.Success, IntPtr.Zero);
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal("Rewritten", Assert.Single(_notifier.Shown).Notification.Title);
        Assert.Empty(_notifier.ClosedIds);
    }

    [Fact]
    public void The_result_comes_after_the_working_indicator_is_closed()
    {
        _ui.SetBusy(true, TimeSpan.FromSeconds(4.2));
        _time.Advance(NotificationUi.BusyDelay);
        _ui.SetBusy(false);
        _ui.Notify("Rewritten", NotificationKind.Success, IntPtr.Zero);
        _time.Advance(NotificationUi.BusyLinger);

        Assert.Equal(["Rewriting…", "Rewritten"], _notifier.Shown.Select(s => s.Notification.Title));
        Assert.Contains("4 s", _notifier.Shown[0].Notification.Body, StringComparison.Ordinal);
        Assert.Equal([_notifier.Shown[0].Id], _notifier.ClosedIds);
    }

    [Fact]
    public void The_working_indicator_closes_when_there_is_nothing_to_say()
    {
        _ui.SetBusy(true);
        _time.Advance(NotificationUi.BusyDelay);
        _ui.SetBusy(false);
        _time.Advance(NotificationUi.BusyLinger);

        Assert.Equal([_notifier.Shown[0].Id], _notifier.ClosedIds);
    }

    [Fact]
    public void Cancel_on_the_working_indicator_cancels()
    {
        int cancelled = 0;
        _ui.CancelRequested += () => cancelled++;
        _ui.SetBusy(true);
        _time.Advance(NotificationUi.BusyDelay);
        _notifier.Click("cancel");

        Assert.Equal(1, cancelled);
    }

    [Fact]
    public void A_message_about_the_last_result_has_its_button()
    {
        int copies = 0;
        _ui.CopyLastRequested += () => copies++;
        _ui.Notify(NotificationTexts.NotPasted, NotificationKind.Error, IntPtr.Zero, $"The clipboard changed. Use {_ui.LastResultCommand}.");
        _notifier.Click("copy-last");

        Assert.Equal(1, copies);
    }

    [Fact]
    public async Task Send_is_confirmed_with_its_button_and_the_text_is_not_shown()
    {
        var asking = _ui.ConfirmSendAsync(Preview, CancellationToken.None);
        _notifier.Click("send");

        Assert.True(await asking);
        var question = Assert.Single(_notifier.Shown).Notification;
        Assert.True(question.Stay);
        Assert.DoesNotContain("private", question.Title + question.Body + string.Concat(_printed), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unoffered_action_never_confirms_a_send()
    {
        Assert.False(((IOperationUi)_ui).ModeChoiceConfirmsSend);
        var sending = _ui.ConfirmSendAsync(Preview, CancellationToken.None);
        _notifier.Click("default");
        Assert.False(await sending);

        var longText = _ui.ConfirmLongTextAsync(9000, 4000, CancellationToken.None);
        _notifier.Click("copy");
        Assert.False(await longText);
    }

    [Fact]
    public async Task Replacing_a_question_resolves_only_the_old_question()
    {
        var first = _ui.ConfirmSendAsync(Preview, CancellationToken.None);
        var second = _ui.ConfirmLongTextAsync(9000, 4000, CancellationToken.None);
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        _notifier.Click("send");
        Assert.True(await second);
    }

    [Fact]
    public async Task A_dismissed_question_means_no()
    {
        var sending = _ui.ConfirmSendAsync(Preview, CancellationToken.None);
        _notifier.Dismiss();
        Assert.False(await sending);

        var length = _ui.AskAboutLengthAsync(new LengthCheck(1000, 100), canPaste: true, CancellationToken.None);
        _notifier.Dismiss();
        Assert.Equal(LengthDecision.Discard, await length);
    }

    [Fact]
    public async Task The_last_message_closes_so_that_a_question_is_not_hidden_behind_it()
    {
        _ui.Notify("Rewritten", NotificationKind.Success, IntPtr.Zero);
        var asking = _ui.ConfirmSendAsync(Preview, CancellationToken.None);
        _notifier.Click("send");

        Assert.True(await asking);
        Assert.Equal([_notifier.Shown[0].Id], _notifier.ClosedIds);
    }

    [Fact]
    public async Task The_last_message_goes_when_the_app_ends()
    {
        await _ui.CloseAsync();
        Assert.Empty(_notifier.ClosedIds);

        _ui.Notify("Rewritten", NotificationKind.Success, IntPtr.Zero);
        await _ui.CloseAsync();
        Assert.Single(_notifier.ClosedIds);
    }

    [Fact]
    public async Task A_question_that_cannot_be_shown_means_no()
    {
        _notifier.Broken = true;

        Assert.False(await _ui.ConfirmLongTextAsync(9000, 4000, CancellationToken.None));
    }

    [Fact]
    public async Task A_cancelled_question_closes()
    {
        using var cancel = new CancellationTokenSource();
        var asking = _ui.ConfirmSendAsync(Preview, cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        Assert.Equal([_notifier.Shown[0].Id], _notifier.ClosedIds);
    }

    [Fact]
    public async Task The_default_mode_comes_first_and_GNOMEs_three_buttons_are_enough()
    {
        _config.Shortcuts.DefaultModeId = _config.Modes[^1].Id;
        var modes = _config.Modes.Select(m => new ModeChoice(m.Id, m.Name, "")).ToList();

        var choosing = _ui.ChooseModeAsync(Preview, modes, CancellationToken.None);

        Assert.True(_notifier.LastButtons.Length <= 3);
        Assert.Equal(_config.Modes[^1].Id, _notifier.LastButtons[0]);
        _notifier.Click(_notifier.LastButtons[1]);
        Assert.Equal(_config.Modes[0].Id, await choosing);
    }
}
