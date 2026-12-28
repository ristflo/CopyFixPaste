using CopyFixPaste.Configuration;

namespace CopyFixPaste.Tests;

public class TrayTests
{
    [Fact]
    public void The_tooltip_names_the_full_version()
    {
        Assert.Equal($"CopyFixPaste {AppInfo.Version}", App.TrayText);
        Assert.Matches(@"^CopyFixPaste \d+\.\d+\.\d+$", App.TrayText);
    }
}
