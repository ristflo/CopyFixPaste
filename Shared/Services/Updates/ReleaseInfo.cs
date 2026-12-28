using System.Globalization;
using System.Text.Json;

namespace CopyFixPaste.Services.Updates;

/// <summary>A file attached to a GitHub release.</summary>
/// <param name="Digest">GitHub's own "sha256:…" of the file, when the API reports it.</param>
internal sealed record ReleaseAsset(string Name, Uri Url, long Size, string? Digest = null);

/// <summary>A published release of CopyFixPaste, as the GitHub API describes it.</summary>
/// <param name="Package">The portable zip, if the release has one.</param>
/// <param name="Checksum">Its .sha256 sibling, if the release has one. Without it nothing is installed.</param>
internal sealed record ReleaseInfo(Version Version, string Tag, Uri Page, string Notes, ReleaseAsset? Package, ReleaseAsset? Checksum)
{
    /// <summary>"2.1.0", as the app writes its own version.</summary>
    public string DisplayVersion => AppVersions.Display(Version);

    /// <summary>
    /// The name of the zip a release carries. The version in it has no patch part when that is 0 ("2.1", "2.1.3"):
    /// versions up to 2.11.3 look for exactly this name and would find no package under another one.
    /// tools\make-portable.ps1 names the zip the same way.
    /// </summary>
    public static string PackageName(Version version) =>
        PackageName(AppVersions.Normalize(version) is { Build: 0 } v ? v.ToString(2) : AppVersions.Display(version));

    /// <summary>The names to look for: the one above, and the one with all three parts, for releases to come.</summary>
    public static IEnumerable<string> PackageNames(Version version) =>
        new[] { PackageName(version), PackageName(AppVersions.Display(version)) }.Distinct();

    private static string PackageName(string version) => $"CopyFixPaste-{version}-win-x64-portable.zip";
}

/// <summary>Reads the version tags ("v2.1.0") and compares them with the app's own version ("2.0.0").</summary>
internal static class AppVersions
{
    /// <summary>
    /// "v2.1.3", or "2.1" as releases before 2.11.3 may have it, to a version with missing parts as 0. Null for
    /// anything else, also for a fourth part.
    /// </summary>
    public static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V')) trimmed = trimmed[1..];
        if (!trimmed.All(c => char.IsAsciiDigit(c) || c == '.')) return null;
        if (trimmed.Count(c => c == '.') > 2) return null;
        if (!trimmed.Contains('.', StringComparison.Ordinal)) trimmed += ".0";
        return Version.TryParse(trimmed, out var version) ? Normalize(version) : null;
    }

    /// <summary>Missing build and revision parts count as 0, so 2.1 equals 2.1.0.</summary>
    public static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    /// <summary>Major.minor.patch: "2.1.0", "2.1.3".</summary>
    public static string Display(Version version) => Normalize(version).ToString(3);

    public static bool IsNewer(Version candidate, string current) =>
        Parse(current) is not { } installed || Normalize(candidate) > installed;
}

/// <summary>Reads GitHub's "latest release" response. Drafts and prereleases are not offered.</summary>
internal static class ReleaseParser
{
    /// <summary>The release, or null when it is a draft, a prerelease or has no version tag. Throws <see cref="JsonException"/>.</summary>
    public static ReleaseInfo? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("The release is not a JSON object.");
        if (Flag(root, "draft") || Flag(root, "prerelease")) return null;

        var tag = Text(root, "tag_name");
        if (AppVersions.Parse(tag) is not { } version) return null;
        if (!Uri.TryCreate(Text(root, "html_url"), UriKind.Absolute, out var page) || page.Scheme != Uri.UriSchemeHttps) return null;

        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in list.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                if (!Uri.TryCreate(Text(asset, "browser_download_url"), UriKind.Absolute, out var url)) continue;
                long size = asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number &&
                    s.TryGetInt64(out var n) && n >= 0 ? n : 0;
                var digest = Text(asset, "digest");
                assets.Add(new ReleaseAsset(Text(asset, "name"), url, size, digest.Length > 0 ? digest : null));
            }
        }

        ReleaseAsset? Named(string name) => assets.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
        var package = ReleaseInfo.PackageNames(version).Select(Named).FirstOrDefault(a => a is not null);
        var checksum = package is null ? null : Named(package.Name + ".sha256");
        return new ReleaseInfo(version, tag, page, Text(root, "body"), package, checksum);
    }

    private static string Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return "";
        try
        {
            return value.GetString() ?? "";
        }
        catch (InvalidOperationException ex)
        {
            // Half of a surrogate pair (a lone \uD800) is valid JSON, but no text.
            throw new JsonException($"'{name}' of the release is not valid text.", ex);
        }
    }

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}

/// <summary>The SHA-256 check of a downloaded package.</summary>
internal static class Checksums
{
    /// <summary>
    /// The hash in a .sha256 file: "&lt;64 hex digits&gt;", optionally followed by the file name as sha256sum and
    /// tools\make-portable.ps1 write it. Null when there is none.
    /// </summary>
    public static string? ParseSha256File(string text)
    {
        var first = text.TrimStart('﻿').Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is { Length: 64 } && first.All(char.IsAsciiHexDigit) ? first.ToLowerInvariant() : null;
    }

    /// <summary>The hash in GitHub's asset digest, "sha256:&lt;hex&gt;"; null for another algorithm.</summary>
    public static string? ParseDigest(string? digest) =>
        digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? ParseSha256File(digest["sha256:".Length..])
            : null;

    public static string ToHex(byte[] hash) => Convert.ToHexString(hash).ToLower(CultureInfo.InvariantCulture);
}
