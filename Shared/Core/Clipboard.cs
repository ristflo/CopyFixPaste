namespace CopyFixPaste.Core;

internal enum ClipboardReadStatus { Ok, NoText, Busy }

internal sealed record ClipboardReadResult(ClipboardReadStatus Status, string? Text, uint Sequence);

internal enum ClipboardWriteStatus
{
    Written,
    /// <summary>Another copy prevented the write or replaced the result before it could be verified.</summary>
    Changed,
    /// <summary>A newer operation replaced this one, or the app is exiting; nothing was written.</summary>
    Superseded,
    /// <summary>The clipboard stayed locked by another program for the whole retry deadline.</summary>
    Busy,
    Failed,
}

/// <summary>On success, Sequence identifies the exact clipboard item committed by this write.</summary>
internal readonly record struct ClipboardWriteResult(ClipboardWriteStatus Status, uint Sequence = 0);

internal interface IClipboardGateway
{
    /// <summary>The current clipboard sequence number.</summary>
    uint SequenceNumber { get; }

    /// <summary>Reads Unicode text and the sequence number it belongs to, both while holding the clipboard open.</summary>
    Task<ClipboardReadResult> ReadTextAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Writes plain text. When <paramref name="expectedSequence"/> is set, the write only happens if
    /// the clipboard still has that sequence number, checked while holding the clipboard open — on every
    /// retry. <paramref name="stillValid"/> is also checked before every attempt.
    /// </summary>
    Task<ClipboardWriteResult> WriteTextAsync(string text, uint? expectedSequence, bool includeInHistory, Func<bool>? stillValid);
}
