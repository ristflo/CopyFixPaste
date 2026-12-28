using System.Reflection;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste.Configuration;

/// <summary>Version and author as Directory.Build.props sets them, for the tray tooltip and the Settings window.</summary>
internal static class AppInfo
{
    public const string RepositoryUrl = "https://github.com/ristflo/CopyFixPaste";

    private static readonly Assembly Self = typeof(AppInfo).Assembly;

    /// <summary>The version as major.minor.patch, such as "2.1.0": shown everywhere, compared by the updater and used in release tags.</summary>
    public static string Version { get; } = Self.GetName().Version is { } version ? AppVersions.Display(version) : "";

    public static string Copyright { get; } = Self.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "";

    /// <summary>What the app does, in one sentence.</summary>
    public static string Description { get; } = Self.GetCustomAttribute<AssemblyDescriptionAttribute>()?.Description ?? "";
}
