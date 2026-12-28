using CopyFixPaste.Services.Installation;

namespace CopyFixPaste.Tests;

public class PackageChecksTests
{
    /// <summary>The build script refuses a package with other files, and the updater unpacks only the files it knows.</summary>
    [Fact]
    public void The_build_script_packs_the_files_the_updater_unpacks()
    {
        var script = File.ReadAllText(Path.Combine(TestPaths.SourceFolder(), "tools", "package-checks.ps1"));
        var list = script[script.IndexOf("$PackageEntries = @(", StringComparison.Ordinal)..];
        var packed = list[..list.IndexOf(')', StringComparison.Ordinal)].Split('\'').Where((_, i) => i % 2 == 1);

        var unpacked = AppFiles.PackageDocuments().Prepend(AppFiles.ExeName).Select(name => name.Replace('\\', '/'));
        Assert.Equal(unpacked.Order(StringComparer.Ordinal), packed.Order(StringComparer.Ordinal));
    }
}
