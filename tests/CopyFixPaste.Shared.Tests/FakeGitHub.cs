using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services.Installation;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste.Tests;

/// <summary>
/// A fake GitHub: the release JSON, a portable package whose exe is the app's own assembly (product "CopyFixPaste",
/// the build's version), and its checksum, behind a redirect to the asset host as on github.com.
/// </summary>
internal sealed class FakeGitHub : IDisposable
{
    public const string Api = "https://api.github.com/repos/ristflo/CopyFixPaste/releases/latest";

    public FakeGitHub(TempFolder temp, string? tag = null)
    {
        var assembly = typeof(AppInfo).Assembly.Location;
        var info = FileVersionInfo.GetVersionInfo(assembly);
        Version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        Tag = tag ?? "v" + AppVersions.Display(Version);
        var name = ReleaseInfo.PackageName(AppVersions.Parse(Tag)!);
        PackageUrl = $"https://github.com/ristflo/CopyFixPaste/releases/download/{Tag}/{name}";
        ChecksumUrl = PackageUrl + ".sha256";

        var zip = temp.File("package.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(assembly, AppFiles.ExeName);
            Add(archive, AppFiles.Readme, "# CopyFixPaste\nnew readme");
            Add(archive, AppFiles.License, "MIT License");
            Add(archive, AppFiles.Notices, "CopyFixPaste includes the following third-party software.");
            Add(archive, "licenses/Apache-2.0.txt", "Apache");
            Add(archive, "../evil.txt", "outside"); // never extracted: only known names are
            Add(archive, "unknown.dll", "not a package file");
        }
        Package = File.ReadAllBytes(zip);
        Checksum = $"{Convert.ToHexString(SHA256.HashData(Package)).ToLowerInvariant()}  {name}\n";
        Handler = new StubHandler(Respond);
    }

    private static void Add(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    public Version Version { get; }
    /// <summary>The release's tag; set a newer one to offer a newer version (its package is not served then).</summary>
    public string Tag { get; set; }
    public string PackageUrl { get; }
    public string ChecksumUrl { get; set; }
    public byte[] Package { get; set; }
    public string Checksum { get; set; }
    public bool WithChecksum { get; set; } = true;
    public string? Digest { get; set; }
    public bool Prerelease { get; set; }
    public HttpStatusCode ApiStatus { get; set; } = HttpStatusCode.OK;
    /// <summary>Holds the release request until it is set, as a slow connection would; null answers at once.</summary>
    public ManualResetEventSlim? ApiGate { get; set; }
    /// <summary>Where github.com sends the package download.</summary>
    public string AssetHost { get; set; } = "https://release-assets.githubusercontent.com/";
    public StubHandler Handler { get; }
    /// <summary>Serves the package; null serves <see cref="Package"/> at once.</summary>
    public Func<HttpContent>? PackageContent { get; set; }

    public string ReleaseJson()
    {
        var assets = new List<object>
        {
            new { name = ReleaseInfo.PackageName(AppVersions.Parse(Tag)!), browser_download_url = PackageUrl, size = Package.Length, digest = Digest },
        };
        if (WithChecksum) assets.Add(new { name = ReleaseInfo.PackageName(AppVersions.Parse(Tag)!) + ".sha256", browser_download_url = ChecksumUrl, size = 90 });
        return JsonSerializer.Serialize(new
        {
            tag_name = Tag,
            html_url = $"https://github.com/ristflo/CopyFixPaste/releases/tag/{Tag}",
            body = "What's new",
            draft = false,
            prerelease = Prerelease,
            assets,
        });
    }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var url = request.RequestUri!.AbsoluteUri;
        if (url == Api && ApiGate is { } gate && !gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The gate never opened.");
        if (url == Api)
            return ApiStatus == HttpStatusCode.OK ? StubHandler.Json(HttpStatusCode.OK, ReleaseJson()) : new HttpResponseMessage(ApiStatus);
        if (url == PackageUrl || url == ChecksumUrl)
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri(AssetHost + (url == PackageUrl ? "package" : "checksum"));
            return redirect;
        }
        if (url.EndsWith("/package", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = PackageContent?.Invoke() ?? new ByteArrayContent(Package) };
        if (url.EndsWith("/checksum", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Checksum) };
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public void Dispose() => Handler.Dispose();
}
