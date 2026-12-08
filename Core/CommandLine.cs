using System.Globalization;

namespace CopyFixPaste.Core;

/// <summary>
/// The command-line arguments CopyFixPaste understands. They come from its own installer, updater and uninstall
/// entry, and from the Start-menu shortcut, never from users typing them, so unknown arguments are ignored rather
/// than reported.
/// </summary>
/// <param name="Uninstall">Uninstall (or delete) this copy: the uninstall entry in Windows Settings starts this.</param>
/// <param name="AfterUpdate">The version this copy was updated from; it cleans up and says so.</param>
/// <param name="WaitPid">A process to wait for before the single-instance check: the copy that started this one.</param>
/// <param name="Settings">Open Settings once started, also in an instance that is already running.</param>
internal sealed record CommandLine(bool Uninstall = false, string? AfterUpdate = null, int? WaitPid = null, bool Settings = false)
{
    public const string UninstallArgument = "--uninstall";
    public const string AfterUpdateArgument = "--after-update";
    public const string WaitPidArgument = "--wait-pid";
    public const string SettingsArgument = "--settings";

    /// <summary>The arguments that were not understood, for the log.</summary>
    public IReadOnlyList<string> Ignored { get; init; } = [];

    public static CommandLine Parse(IReadOnlyList<string> args)
    {
        var result = new CommandLine();
        var ignored = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string? Next() => i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null;

            switch (arg.ToLowerInvariant())
            {
                case UninstallArgument:
                    result = result with { Uninstall = true };
                    break;
                case SettingsArgument:
                    result = result with { Settings = true };
                    break;
                case AfterUpdateArgument:
                    if (Next() is { } version && IsVersion(version)) result = result with { AfterUpdate = version };
                    else ignored.Add(arg);
                    break;
                case WaitPidArgument:
                    if (Next() is { } pid && int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0)
                        result = result with { WaitPid = id };
                    else ignored.Add(arg);
                    break;
                default:
                    ignored.Add(arg);
                    break;
            }
        }
        return result with { Ignored = ignored };
    }

    /// <summary>A version as the app writes it ("2.0"); anything else is not shown to the user.</summary>
    private static bool IsVersion(string text) =>
        text.Length is > 0 and <= 20 && text.All(c => char.IsAsciiDigit(c) || c == '.') && Version.TryParse(text, out _);
}
