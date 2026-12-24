namespace CopyFixPaste.Tests;

/// <summary>A folder under %TEMP% for one test, deleted afterwards.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder(string name = "") =>
        Path = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CopyFixPaste.Tests",
            name + Guid.NewGuid().ToString("N"))).FullName;

    public string Path { get; }

    /// <summary>The path of something in this folder, which need not exist.</summary>
    /// <param name="relative">With backslashes or slashes, on every system.</param>
    public string At(string relative) => System.IO.Path.Combine(Path, relative.Replace('\\', '/').Replace('/', System.IO.Path.DirectorySeparatorChar));

    /// <summary>Makes the folder for a file and, with <paramref name="content"/>, the file.</summary>
    /// <param name="relative">With backslashes or slashes, on every system.</param>
    public string File(string relative, string? content = null)
    {
        var file = At(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        if (content is not null) System.IO.File.WriteAllText(file, content);
        return file;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
