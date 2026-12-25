using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

public class InputWatcherTests
{
    [Theory]
    [InlineData(100u, 100u, false)] // a click on CopyFixPaste's own window
    [InlineData(200u, 100u, true)]
    [InlineData(0u, 100u, true)]    // unknown window: counts
    public void Only_clicks_outside_CopyFixPaste_count_as_user_input(uint windowProcess, uint self, bool counts)
    {
        Assert.Equal(counts, InputWatcher.CountsAsUserInput(windowProcess, self));
    }
}
