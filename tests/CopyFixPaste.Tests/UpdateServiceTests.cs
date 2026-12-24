using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services.Installation;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste.Tests;

/// <summary>A folder under %TEMP% for one test, deleted afterwards.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder(string name = "") =>
        Path = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CopyFixPaste.Tests",
            name + Guid.NewGuid().ToString("N"))).FullName;

    public string Path { get; }

    public string File(string relative, string? content = null)
    {
        var file = System.IO.Path.Combine(Path, relative);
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

public sealed class UpdateServiceTests : IDisposable
{
    private readonly TempFolder _temp = new("update-");

    public void Dispose() => _temp.Dispose();

    // ---------------- Release JSON and versions ----------------

    private const string Release = """
        {
          "tag_name": "v2.1", "html_url": "https://github.com/ristflo/CopyFixPaste/releases/tag/v2.1", "body": "Notes",
          "draft": false, "prerelease": false,
          "assets": [
            { "name": "CopyFixPaste-2.1-win-x64-portable.zip", "size": 74054000, "digest": "sha256:ABC",
              "browser_download_url": "https://github.com/ristflo/CopyFixPaste/releases/download/v2.1/CopyFixPaste-2.1-win-x64-portable.zip" },
            { "name": "CopyFixPaste-2.1-win-x64-portable.zip.sha256", "size": 100,
              "browser_download_url": "https://github.com/ristflo/CopyFixPaste/releases/download/v2.1/CopyFixPaste-2.1-win-x64-portable.zip.sha256" },
            { "name": "other.txt", "size": 1, "browser_download_url": "https://github.com/x/y/z" }
          ]
        }
        """;

    [Fact]
    public void The_release_JSON_gives_the_version_page_notes_package_and_checksum()
    {
        var release = ReleaseParser.Parse(Release)!;

        Assert.Equal(new Version(2, 1, 0, 0), release.Version);
        Assert.Equal("2.1", release.DisplayVersion);
        Assert.Equal("https://github.com/ristflo/CopyFixPaste/releases/tag/v2.1", release.Page.AbsoluteUri);
        Assert.Equal("Notes", release.Notes);
        Assert.Equal("CopyFixPaste-2.1-win-x64-portable.zip", release.Package!.Name);
        Assert.Equal(74054000, release.Package.Size);
        Assert.Equal("sha256:ABC", release.Package.Digest);
        Assert.Equal("CopyFixPaste-2.1-win-x64-portable.zip.sha256", release.Checksum!.Name);
    }

    [Theory]
    [InlineData("\"draft\": false", "\"draft\": true")]
    [InlineData("\"prerelease\": false", "\"prerelease\": true")]
    [InlineData("\"tag_name\": \"v2.1\"", "\"tag_name\": \"nightly\"")]
    [InlineData("https://github.com/ristflo/CopyFixPaste/releases/tag/v2.1", "http://example.com/")]
    public void Drafts_prereleases_odd_tags_and_pages_are_not_offered(string from, string to) =>
        Assert.Null(ReleaseParser.Parse(Release.Replace(from, to, StringComparison.Ordinal)));

    [Fact]
    public void A_release_without_a_checksum_file_has_none() =>
        Assert.Null(ReleaseParser.Parse(Release.Replace(".zip.sha256\"", ".zip.md5\"", StringComparison.Ordinal))!.Checksum);

    [Fact]
    public void Not_JSON_throws() => Assert.ThrowsAny<JsonException>(() => ReleaseParser.Parse("<html>"));

    [Theory]
    [InlineData("v2.1", "2.1.0.0")]
    [InlineData("2.1", "2.1.0.0")]
    [InlineData("V3", "3.0.0.0")]
    [InlineData("v2.1.3", "2.1.3.0")]
    public void Tags_are_read_as_versions(string tag, string expected) => Assert.Equal(Version.Parse(expected), AppVersions.Parse(tag));

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v2.1-beta")]
    [InlineData("2.x")]
    public void Odd_tags_are_no_version(string tag) => Assert.Null(AppVersions.Parse(tag));

    [Theory]
    [InlineData("2.1", "2.0", true)]
    [InlineData("2.0.1", "2.0", true)]
    [InlineData("10.0", "9.9", true)]
    [InlineData("2.0", "2.0", false)]
    [InlineData("1.9", "2.0", false)]
    public void Only_a_higher_version_is_newer(string candidate, string current, bool newer) =>
        Assert.Equal(newer, AppVersions.IsNewer(AppVersions.Parse(candidate)!, current));

    [Theory]
    [InlineData("2.1.0.0", "2.1")]
    [InlineData("2.1.3.0", "2.1.3")]
    [InlineData("2.0", "2.0")]
    public void Versions_display_as_the_app_writes_them(string version, string display) =>
        Assert.Equal(display, AppVersions.Display(Version.Parse(version)));

    // ---------------- Checksums and hosts ----------------

    [Fact]
    public void Checksum_files_are_read_with_or_without_the_file_name()
    {
        var hash = new string('a', 64);
        Assert.Equal(hash, Checksums.ParseSha256File(hash));
        Assert.Equal(hash, Checksums.ParseSha256File(hash.ToUpperInvariant() + "  CopyFixPaste-2.1-win-x64-portable.zip\r\n"));
        Assert.Equal(hash, Checksums.ParseSha256File("﻿" + hash + " *file.zip"));
        Assert.Null(Checksums.ParseSha256File("abc"));
        Assert.Null(Checksums.ParseSha256File(new string('g', 64)));
        Assert.Null(Checksums.ParseSha256File(""));
        Assert.Equal(hash, Checksums.ParseDigest("sha256:" + hash));
        Assert.Null(Checksums.ParseDigest("sha512:" + hash));
        Assert.Null(Checksums.ParseDigest(null));
    }

    [Theory]
    [InlineData("https://github.com/ristflo/CopyFixPaste/releases/download/v2.1/a.zip", true)]
    [InlineData("https://objects.githubusercontent.com/x", true)]
    [InlineData("https://release-assets.githubusercontent.com/x", true)]
    [InlineData("http://github.com/x", false)]
    [InlineData("https://github.com:8443/x", false)]
    [InlineData("https://evil.example/x", false)]
    [InlineData("https://github.com.evil.example/x", false)]
    [InlineData("https://raw.githubusercontent.com/x", false)]
    public void Downloads_come_only_from_GitHub_over_HTTPS(string url, bool allowed) =>
        Assert.Equal(allowed, UpdateService.IsAllowedDownload(new Uri(url)));

    [Fact]
    public void The_API_address_comes_from_the_repository_URL() =>
        Assert.Equal(FakeGitHub.Api, UpdateService.LatestReleaseUri(AppInfo.RepositoryUrl).AbsoluteUri);

    // ---------------- Check ----------------

    [Fact]
    public async Task The_check_asks_the_API_with_a_generic_user_agent_and_nothing_else()
    {
        using var github = new FakeGitHub(_temp);
        using var service = new UpdateService(github.Handler);

        var release = await service.GetLatestAsync(CancellationToken.None);

        Assert.Equal(AppVersions.Normalize(github.Version), AppVersions.Normalize(release!.Version));
        var request = Assert.Single(github.Handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(FakeGitHub.Api, request.Uri.AbsoluteUri);
        Assert.Equal("CopyFixPaste-Updater", request.Headers["user-agent"]);
        Assert.Equal("", request.Body);
        Assert.False(request.Headers.ContainsKey("authorization"));
        Assert.False(request.Headers.ContainsKey("cookie"));
    }

    [Fact]
    public async Task No_release_yet_is_no_update()
    {
        using var github = new FakeGitHub(_temp) { ApiStatus = HttpStatusCode.NotFound };
        using var service = new UpdateService(github.Handler);

        Assert.Null(await service.GetLatestAsync(CancellationToken.None));
    }

    // ---------------- Download, verify, unpack ----------------

    private async Task<(PreparedUpdate? Update, Exception? Error, FakeGitHub GitHub)> PrepareAsync(Action<FakeGitHub>? change = null,
        TimeSpan? idleTimeout = null)
    {
        var github = new FakeGitHub(_temp);
        change?.Invoke(github);
        using var service = new UpdateService(github.Handler, idleTimeout: idleTimeout);
        var release = ReleaseParser.Parse(github.ReleaseJson())!;
        try
        {
            return (await service.PrepareAsync(release, _temp.Path, CancellationToken.None), null, github);
        }
        catch (Exception ex)
        {
            return (null, ex, github);
        }
    }

    [Fact]
    public async Task A_verified_package_is_unpacked_by_known_names_into_updates_CopyFixPaste_version()
    {
        var (update, error, github) = await PrepareAsync();
        using var _ = github;

        Assert.Null(error);
        var folder = Path.Combine(_temp.Path, "updates", "CopyFixPaste-" + AppVersions.Display(github.Version));
        Assert.Equal(folder, update!.Folder);
        Assert.True(File.Exists(update.Exe));
        Assert.Equal("# CopyFixPaste\nnew readme", File.ReadAllText(Path.Combine(folder, "README.md")));
        Assert.True(File.Exists(Path.Combine(folder, "licenses", "Apache-2.0.txt")));
        Assert.False(File.Exists(Path.Combine(folder, "unknown.dll")));
        Assert.False(File.Exists(Path.Combine(_temp.Path, "updates", "evil.txt")));
        Assert.True(File.Exists(Path.Combine(_temp.Path, "updates", ReleaseInfo.PackageName(github.Version))));
        Assert.False(File.Exists(Path.Combine(_temp.Path, "updates", ReleaseInfo.PackageName(github.Version) + ".partial")));

        // Followed the redirect to the asset host, and asked nothing else.
        Assert.Equal(
            [github.ChecksumUrl, "https://release-assets.githubusercontent.com/checksum", github.PackageUrl, "https://release-assets.githubusercontent.com/package"],
            github.Handler.Requests.Select(r => r.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task A_stalled_download_fails_and_leaves_no_partial_file()
    {
        var (update, error, github) = await PrepareAsync(g => g.PackageContent = () => new StreamContent(new StallingStream(g.Package[..1000])),
            idleTimeout: TimeSpan.FromMilliseconds(100));
        using var _ = github;

        Assert.Null(update);
        Assert.Equal("The download stalled. Nothing was installed.", Assert.IsType<UpdateException>(error).Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_temp.Path, "updates"), "*.partial"));
    }

    [Fact]
    public async Task A_package_that_does_not_match_its_checksum_is_deleted_and_not_unpacked()
    {
        var (update, error, github) = await PrepareAsync(g => g.Checksum = new string('0', 64));
        using var _ = github;

        Assert.Null(update);
        Assert.Contains("doesn't match its checksum", Assert.IsType<UpdateException>(error).Message);
        Assert.False(Directory.Exists(Path.Combine(_temp.Path, "updates", AppVersions.Display(github.Version))));
        Assert.False(File.Exists(Path.Combine(_temp.Path, "updates", ReleaseInfo.PackageName(github.Version))));
    }

    [Fact]
    public async Task Without_a_checksum_file_nothing_is_downloaded()
    {
        var (update, error, github) = await PrepareAsync(g => g.WithChecksum = false);
        using var _ = github;

        Assert.Null(update);
        Assert.Contains("no checksum file", Assert.IsType<UpdateException>(error).Message);
        Assert.Empty(github.Handler.Requests);
    }

    [Fact]
    public async Task A_checksum_file_that_differs_from_GitHubs_digest_is_refused_before_the_download()
    {
        var (update, error, github) = await PrepareAsync(g => g.Digest = "sha256:" + new string('1', 64));
        using var _ = github;

        Assert.Null(update);
        Assert.IsType<UpdateException>(error);
        Assert.DoesNotContain(github.Handler.Requests, r => r.Uri.AbsoluteUri.EndsWith("/package", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_matching_GitHub_digest_is_accepted()
    {
        var (update, error, github) = await PrepareAsync(g =>
            g.Digest = "sha256:" + Convert.ToHexString(SHA256.HashData(g.Package)));
        using var _ = github;

        Assert.Null(error);
        Assert.NotNull(update);
    }

    [Fact]
    public async Task A_redirect_to_another_host_is_not_followed()
    {
        var (update, error, github) = await PrepareAsync(g => g.AssetHost = "https://evil.example/");
        using var _ = github;

        Assert.Null(update);
        Assert.Contains("evil.example", Assert.IsType<UpdateException>(error).Message);
        Assert.DoesNotContain(github.Handler.Requests, r => r.Uri.Host == "evil.example");
    }

    [Fact]
    public async Task A_package_URL_outside_GitHub_is_not_requested()
    {
        var github = new FakeGitHub(_temp);
        using var _ = github;
        using var service = new UpdateService(github.Handler);
        var release = ReleaseParser.Parse(github.ReleaseJson().Replace(github.ChecksumUrl, "https://evil.example/x.sha256", StringComparison.Ordinal))!;

        await Assert.ThrowsAsync<UpdateException>(() => service.PrepareAsync(release, _temp.Path, CancellationToken.None));
        Assert.Empty(github.Handler.Requests);
    }

    [Fact]
    public async Task A_release_larger_than_200_MB_is_refused()
    {
        var github = new FakeGitHub(_temp);
        using var _ = github;
        using var service = new UpdateService(github.Handler);
        var release = ReleaseParser.Parse(github.ReleaseJson())!;
        release = release with { Package = release.Package! with { Size = UpdateService.MaxPackageBytes + 1 } };

        var error = await Assert.ThrowsAsync<UpdateException>(() => service.PrepareAsync(release, _temp.Path, CancellationToken.None));
        Assert.Contains("200 MB", error.Message);
    }

    [Fact]
    public async Task An_exe_whose_version_differs_from_the_tag_is_refused()
    {
        // The tag says 9.9, the exe in the package is the build's own version; the checksum matches the package.
        var github = new FakeGitHub(_temp, tag: "v9.9");
        using var _ = github;
        using var service = new UpdateService(github.Handler);
        var release = ReleaseParser.Parse(github.ReleaseJson())!;

        var error = await Assert.ThrowsAsync<UpdateException>(() => service.PrepareAsync(release, _temp.Path, CancellationToken.None));
        Assert.Contains("not 9.9", error.Message);
    }

    [Fact]
    public void An_exe_of_another_product_is_refused()
    {
        var other = typeof(UpdateServiceTests).Assembly.Location; // the test assembly: product CopyFixPaste.Tests
        var error = Assert.Throws<UpdateException>(() => UpdateService.CheckExe(other, new Version(1, 0)));
        Assert.Contains("not CopyFixPaste", error.Message);
    }

    [Fact]
    public void A_damaged_zip_or_one_without_the_exe_is_refused()
    {
        var damaged = _temp.File("damaged.zip", "not a zip");
        Assert.Contains("not a valid zip", Assert.Throws<UpdateException>(() => UpdateService.Unpack(damaged, _temp.File("out1/x"))).Message);

        var empty = _temp.File("empty.zip");
        using (var archive = ZipFile.Open(empty, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("README.md").Open(), Encoding.UTF8);
            writer.Write("# CopyFixPaste");
        }
        Assert.Contains("no CopyFixPaste.exe", Assert.Throws<UpdateException>(() => UpdateService.Unpack(empty, Path.Combine(_temp.Path, "out2"))).Message);
    }
}

/// <summary>A response body that sends its first bytes and then nothing, until the reader gives up.</summary>
internal sealed class StallingStream(byte[] start) : Stream
{
    private int _position;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position < start.Length)
        {
            int count = Math.Min(buffer.Length, start.Length - _position);
            start.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("async only");
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
