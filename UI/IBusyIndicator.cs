namespace CopyFixPaste;

/// <summary>
/// What shows at the pointer while a rewrite runs or waits for its second key. An indicator exists only then: it is
/// created for one, and gone (window, bitmap and timer) after <see cref="Complete"/> or <see cref="IDisposable.Dispose"/>.
/// </summary>
internal interface IBusyIndicator : IDisposable
{
    /// <summary>Shows the indicator, or restarts it for a new rewrite. <paramref name="estimate"/> is the expected duration.</summary>
    void Start(TimeSpan estimate);

    /// <summary>
    /// Shows the indicator standing still until <see cref="Start"/>: the spinner doesn't turn, and the progress bar is
    /// empty. It still follows the pointer.
    /// </summary>
    void Hold();

    /// <summary>The rewrite finished: the indicator may show that briefly, then it disposes itself.</summary>
    void Complete();

    /// <summary>
    /// The rewrite waits for a network connection, or no longer does. A wait longer than <see cref="Core.WaitClock.ShowAfter"/>
    /// turns the indicator yellow, and the progress bar doesn't count it.
    /// </summary>
    void SetNetworkWait(bool waiting);
}
