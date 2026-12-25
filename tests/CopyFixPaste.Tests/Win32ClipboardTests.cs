using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

public class Win32ClipboardTests
{
    [Theory]
    [InlineData(0u)]
    [InlineData(3u)]
    public void Paste_receives_the_final_sequence_even_when_close_advances_it(uint advanceOnClose)
    {
        uint sequence = 10;
        var result = Win32ClipboardGateway.WriteAndClose(sequence,
            write: () => { sequence++; return true; },
            close: () => { sequence += advanceOnClose; return true; },
            getSequence: () => sequence,
            isOwner: () => true);

        Assert.Equal(ClipboardWriteStatus.Written, result.Status);
        Assert.Equal(11 + advanceOnClose, result.Sequence);
    }

    [Fact]
    public void A_copy_during_the_final_sequence_read_is_rejected()
    {
        bool owned = true;
        var result = Win32ClipboardGateway.WriteAndClose(null,
            write: () => true,
            close: () => true,
            getSequence: () => { owned = false; return 12; },
            isOwner: () => owned);

        Assert.Equal(ClipboardWriteStatus.Changed, result.Status);
    }

    [Fact]
    public void A_stale_selection_closes_without_overwriting_the_new_copy()
    {
        bool closed = false;
        var result = Win32ClipboardGateway.WriteAndClose(10,
            write: () => throw new InvalidOperationException("Unexpected write"),
            close: () => { closed = true; return true; },
            getSequence: () => 11,
            isOwner: () => false);

        Assert.True(closed);
        Assert.Equal(ClipboardWriteStatus.Changed, result.Status);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Failed_writes_and_closes_never_allow_paste(bool writeOk, bool closeOk)
    {
        bool closed = false;
        var result = Win32ClipboardGateway.WriteAndClose(null,
            write: () => writeOk,
            close: () => { closed = true; return closeOk; },
            getSequence: () => 11,
            isOwner: () => true);

        Assert.True(closed);
        Assert.Equal(ClipboardWriteStatus.Failed, result.Status);
    }
}
