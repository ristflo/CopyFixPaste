namespace CopyFixPaste.Tests;

/// <summary>Where the sources are, for tests that read them (XAML, the manifest, the project file).</summary>
internal static class TestPaths
{
    /// <summary>The app's source folder: the first folder above the test output that holds CopyFixPaste.csproj.</summary>
    public static string SourceFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CopyFixPaste.csproj"))) return dir.FullName;
        }
        throw new InvalidOperationException("CopyFixPaste.csproj not found above the test output.");
    }
}
