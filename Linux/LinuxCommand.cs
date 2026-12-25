using CopyFixPaste.Configuration;

namespace CopyFixPaste.Linux;

internal enum LinuxAction
{
    Run,
    Help,
    Version,
    SetKey,
    DeleteKey,
    ForgetPermission,
}

/// <param name="CredentialId">For the key actions, one of <see cref="CredentialIds"/>.</param>
/// <param name="Error">Why the arguments can't be used; the action is then Help.</param>
internal sealed record LinuxCommand(LinuxAction Action, string? CredentialId = null, string? Error = null)
{
    public const string HelpText = """
        Usage: copyfixpaste [option]

        Without an option it runs until Ctrl+C: press the shortcut from the settings to rewrite the selected text.

          --set-key <claude|gemini>     save an API key in the desktop's password store
          --delete-key <claude|gemini>  delete a saved API key
          --forget-permission           ask for the keyboard and clipboard permission again at the next start
          --version                     show the version
          --help                        show this text
        """;

    public static LinuxCommand Parse(IReadOnlyList<string> args) => args switch
    {
        [] => new(LinuxAction.Run),
        ["--help" or "-h"] => new(LinuxAction.Help),
        ["--version"] => new(LinuxAction.Version),
        ["--forget-permission"] => new(LinuxAction.ForgetPermission),
        ["--set-key", var provider] => ForKey(LinuxAction.SetKey, provider),
        ["--delete-key", var provider] => ForKey(LinuxAction.DeleteKey, provider),
        ["--set-key" or "--delete-key"] => new(LinuxAction.Help, Error: $"{args[0]} needs a provider: claude or gemini."),
        // The arguments are not repeated: one of them may be a key.
        _ => new(LinuxAction.Help, Error: "These options are not known."),
    };

    private static LinuxCommand ForKey(LinuxAction action, string provider) => provider.ToLowerInvariant() switch
    {
        "claude" => new(action, CredentialIds.Anthropic),
        "gemini" => new(action, CredentialIds.Gemini),
        _ => new(LinuxAction.Help, Error: "Only claude and gemini use an API key."),
    };
}
