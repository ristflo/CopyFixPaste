using System.Text;

namespace CopyFixPaste.Linux.Desktop;

/// <summary>
/// The .desktop file that gives the app a name on Linux. Without one, the portal neither knows the app nor remembers
/// its permissions and shortcuts. It is hidden from the app menu, since the app has no window yet.
/// </summary>
internal static class DesktopEntry
{
    public const string AppId = "io.github.ristflo.CopyFixPaste";

    public static string Content(string programPath) =>
        $"""
        [Desktop Entry]
        Type=Application
        Name=CopyFixPaste
        Comment=Rewrites selected text with an LLM from a global shortcut
        Exec={QuoteExec(programPath)}
        NoDisplay=true

        """.ReplaceLineEndings("\n");

    /// <summary>Writes the file to ~/.local/share/applications when it is missing or names another program path.</summary>
    public static void Ensure(string dataHome, string programPath)
    {
        var file = Path.Combine(dataHome, "applications", AppId + ".desktop");
        var content = Content(programPath);
        if (File.Exists(file) && File.ReadAllText(file) == content) return;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    /// <summary>
    /// Quotes a path for Exec. The characters that are special inside quotes get a backslash, which the file format
    /// itself needs doubled; a percent sign would start a field code and is doubled as well.
    /// </summary>
    internal static string QuoteExec(string path)
    {
        var quoted = new StringBuilder("\"");
        foreach (char c in path)
        {
            quoted.Append(c switch
            {
                '"' or '`' or '$' => $@"\\{c}",
                '\\' => @"\\\\",
                '%' => "%%",
                _ => c.ToString(),
            });
        }
        return quoted.Append('"').ToString();
    }
}
