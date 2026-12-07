using CopyFixPaste.Configuration;

namespace CopyFixPaste.Tests;

public class AppInfoTests
{
    [Fact]
    public void Version_is_major_dot_minor() => Assert.Matches(@"^\d+\.\d+$", AppInfo.Version);

    [Fact]
    public void Copyright_names_the_author() => Assert.Equal("Copyright © 2026 ristflo", AppInfo.Copyright);
}
