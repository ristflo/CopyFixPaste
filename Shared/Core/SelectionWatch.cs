using CopyFixPaste.Services;

namespace CopyFixPaste.Core;

/// <summary>
/// Notes whether the user clicks or types between the copy keystroke and the paste: either can move the caret or change
/// the selection in the same control, which no check of the window or the focus shows. The copy waits until the watch
/// runs. When it can't, the result is only copied. What was noted once is never forgotten.
/// </summary>
/// <remarks>
/// During the wait for a second key, the listener has the keyboard: it keeps the keys from the app and notes the clicks.
/// The watch would take those keys for typing, so it starts when the listener is done, and the listener goes on noting
/// input until then. If nothing has been copied by that time, the copy starts it as usual.
/// </remarks>
internal sealed class SelectionWatch(IResultPaster paster) : IPasteWatch
{
    /// <summary>Starting takes about a millisecond. After this time the rewrite goes on, but nothing is pasted.</summary>
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Lock _gate = new();
    private IPasteWatch? _watch;
    private bool _keysTaken, _copying, _disposed;
    private volatile bool _userActed, _startedLate;

    public bool UserActed => _userActed || _watch?.UserActed == true;

    public bool Watching => !_startedLate && _watch is { Watching: true };

    public Task Started => _watch?.Started ?? Task.CompletedTask;

    /// <summary>The user did something that rules out pasting, noted by someone else.</summary>
    public void NoteInput() => _userActed = true;

    /// <summary>Call before the wait for a second key takes the keyboard.</summary>
    public void KeysTaken()
    {
        lock (_gate) _keysTaken = true;
    }

    /// <summary>Call when no key is kept from the app any more, and go on noting input until this completes.</summary>
    public Task KeysReleasedAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            _keysTaken = false;
            if (!_copying) return Task.CompletedTask;
        }
        return StartAsync(ct);
    }

    /// <summary>Call right before the copy keystroke, once the keys of the shortcut are released.</summary>
    public Task BeforeCopyAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            _copying = true;
            if (_keysTaken) return Task.CompletedTask;
        }
        return StartAsync(ct);
    }

    private async Task StartAsync(CancellationToken ct)
    {
        IPasteWatch watch;
        lock (_gate)
        {
            if (_disposed || _watch is not null) return;
            _watch = watch = paster.BeginWatch();
        }
        try
        {
            await watch.Started.WaitAsync(StartTimeout, ct);
        }
        catch (TimeoutException)
        {
            _startedLate = true;
            Diagnostics.Log("paste", "The input check didn't start in time; the result will not be pasted.");
        }
    }

    public void QuestionsAnswered() => _watch?.QuestionsAnswered();

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _watch?.Dispose();
        }
    }
}
