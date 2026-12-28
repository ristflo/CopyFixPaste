using CopyFixPaste.Configuration;

namespace CopyFixPaste.Tests;

public class AppInfoTests
{
    [Fact]
    public void Version_is_major_minor_patch() => Assert.Matches(@"^\d+\.\d+\.\d+$", AppInfo.Version);

    [Fact]
    public void The_version_is_the_same_in_every_place_that_sets_it()
    {
        var props = File.ReadAllText(Path.Combine(TestPaths.SourceFolder(), "Directory.Build.props"));
        var manifest = File.ReadAllText(Path.Combine(TestPaths.SourceFolder(), "app.manifest"));
        Assert.Contains($"<Version>{AppInfo.Version}</Version>", props, StringComparison.Ordinal);
        Assert.Contains($"<assemblyIdentity version=\"{AppInfo.Version}.0\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void Copyright_names_the_author() => Assert.Equal("Copyright © 2026 ristflo", AppInfo.Copyright);
}
