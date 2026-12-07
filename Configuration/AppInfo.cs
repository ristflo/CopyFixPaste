using System.Reflection;

namespace CopyFixPaste.Configuration;

/// <summary>Version and author as CopyFixPaste.csproj sets them, for the tray tooltip and the Settings window.</summary>
internal static class AppInfo
{
    public const string RepositoryUrl = "https://github.com/ristflo/CopyFixPaste";

    private static readonly Assembly Self = typeof(AppInfo).Assembly;

    /// <summary>Major and minor version, such as "1.1".</summary>
    public static string Version { get; } = Self.GetName().Version?.ToString(2) ?? "";

    public static string Copyright { get; } = Self.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "";
}
