using System.Reflection;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste.Configuration;

/// <summary>Version and author as Directory.Build.props sets them, for the tray tooltip and the Settings window.</summary>
internal static class AppInfo
{
    public const string RepositoryUrl = "https://github.com/ristflo/CopyFixPaste";

    private static readonly Assembly Self = typeof(AppInfo).Assembly;

    /// <summary>Major and minor version, such as "1.1", for display.</summary>
    public static string Version { get; } = Self.GetName().Version?.ToString(2) ?? "";

    /// <summary>
    /// The version the updater compares and the Uninstall entry shows: major.minor, plus the build and revision parts
    /// when they are not 0 ("2.0", "2.0.1"), as release tags and package names use it.
    /// </summary>
    public static string FullVersion { get; } = Self.GetName().Version is { } version ? AppVersions.Display(version) : "";

    public static string Copyright { get; } = Self.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "";

    /// <summary>What the app does, in one sentence.</summary>
    public static string Description { get; } = Self.GetCustomAttribute<AssemblyDescriptionAttribute>()?.Description ?? "";
}
