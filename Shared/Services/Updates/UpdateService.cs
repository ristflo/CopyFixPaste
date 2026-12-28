using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services.Installation;

namespace CopyFixPaste.Services.Updates;

/// <summary>Why an update can't be installed. The message is for the user; the release page is the way out.</summary>
internal class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The previous exe could not be put back after a failed update. The message says how to do it by hand.</summary>
internal sealed class RollbackException(string message, Exception? inner = null) : UpdateException(message, inner);

/// <summary>A downloaded, verified and unpacked update, ready to swap in.</summary>
/// <param name="Folder">updates\CopyFixPaste-&lt;version&gt; in the data folder, holding the package files.</param>
/// <param name="ExeSha256">The hash of the exe in the verified package. The swap can come hours later, and checks it again.</param>
internal sealed record PreparedUpdate(ReleaseInfo Release, string Folder, string ExeSha256)
{
    public string Exe => Path.Combine(Folder, AppFiles.ExeName);
}

/// <summary>
/// Talks to GitHub: asks for the latest release, and downloads, checks and unpacks a package. The request carries a
/// generic User-Agent and nothing about the user; downloads go only over HTTPS to GitHub's own hosts, follow
/// redirects only among them, and stop at 200 MB. A package is used only when its SHA-256 matches the release's
/// .sha256 file and the unpacked exe is CopyFixPaste in the release's version.
/// </summary>
internal sealed class UpdateService : IDisposable
{
    public const string UserAgent = "CopyFixPaste-Updater";
    public const long MaxPackageBytes = 200L * 1024 * 1024;
    private const int MaxChecksumBytes = 4 * 1024;
    private const int MaxReleaseBytes = 2 * 1024 * 1024;
    private const long MaxUnpackedBytes = 2 * MaxPackageBytes;
    private const int MaxRedirects = 5;

    /// <summary>The hosts downloads may come from, redirects included.</summary>
    public static readonly string[] AllowedHosts = ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];

    /// <summary>A download that receives nothing for this long has stalled.</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Uri _latestRelease;
    private readonly TimeSpan _idleTimeout;

    /// <param name="handler">Null for the real network; tests pass a stub. It must not follow redirects itself.</param>
    /// <param name="idleTimeout">How long a download may receive nothing; tests pass a short one.</param>
    public UpdateService(HttpMessageHandler? handler = null, string repositoryUrl = AppInfo.RepositoryUrl, TimeSpan? idleTimeout = null)
    {
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromMinutes(5),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _latestRelease = LatestReleaseUri(repositoryUrl);
    }

    /// <summary>https://github.com/owner/repo → https://api.github.com/repos/owner/repo/releases/latest</summary>
    public static Uri LatestReleaseUri(string repositoryUrl)
    {
        var path = new Uri(repositoryUrl).AbsolutePath.Trim('/');
        return new Uri($"https://api.github.com/repos/{path}/releases/latest");
    }

    public void Dispose() => _http.Dispose();

    /// <summary>The latest published release, or null when there is none (or only drafts and prereleases).</summary>
    public async Task<ReleaseInfo?> GetLatestAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _latestRelease);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // no release yet
        response.EnsureSuccessStatusCode();
        var json = await ReadTextAsync(response.Content, MaxReleaseBytes, "release metadata", ct).ConfigureAwait(false);
        return ReleaseParser.Parse(json);
    }

    /// <summary>True for an HTTPS URL on one of <see cref="AllowedHosts"/>.</summary>
    public static bool IsAllowedDownload(Uri url) =>
        url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort &&
        AllowedHosts.Contains(url.IdnHost, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Downloads the package and its checksum into &lt;data&gt;\updates, checks the hash, unpacks the package files into
    /// updates\CopyFixPaste-&lt;version&gt; and checks the exe there. Throws <see cref="UpdateException"/> with what went wrong;
    /// the release page is then the way to update by hand.
    /// </summary>
    public async Task<PreparedUpdate> PrepareAsync(ReleaseInfo release, string dataFolder, CancellationToken ct)
    {
        if (release.Package is not { } package) throw new UpdateException("This release has no portable package.");
        if (release.Checksum is not { } checksum)
            throw new UpdateException("This release has no checksum file, so it can't be verified.");
        if (package.Size > MaxPackageBytes) throw new UpdateException("The package is larger than 200 MB.");

        var updates = Path.Combine(dataFolder, AppFiles.UpdatesFolder);
        Directory.CreateDirectory(updates);

        var expected = Checksums.ParseSha256File(await DownloadTextAsync(checksum.Url, ct).ConfigureAwait(false))
                       ?? throw new UpdateException("The checksum file of this release can't be read.");
        if (Checksums.ParseDigest(package.Digest) is { } digest && digest != expected)
            throw new UpdateException("The checksum file doesn't match GitHub's checksum of the package.");

        var zip = Path.Combine(updates, ReleaseInfo.PackageName(release.Version));
        var actual = await DownloadFileAsync(package.Url, zip, ct).ConfigureAwait(false);
        if (actual != expected)
        {
            TryDelete(zip);
            throw new UpdateException(WrongChecksumMessage);
        }

        var folder = AppFiles.StagingFolder(dataFolder, release.DisplayVersion);
        var exeHash = await Task.Run(() => VerifyAndUnpack(zip, expected, folder), ct).ConfigureAwait(false);
        var prepared = new PreparedUpdate(release, folder, exeHash);
        CheckExe(prepared.Exe, release.Version);
        return prepared;
    }

    private async Task<string> DownloadTextAsync(Uri url, CancellationToken ct)
    {
        using var response = await GetFollowingAllowedRedirectsAsync(url, ct).ConfigureAwait(false);
        return await ReadTextAsync(response.Content, MaxChecksumBytes, "checksum file", ct).ConfigureAwait(false);
    }

    // ResponseHeadersRead ends the HTTP timeout at the headers. Bound the body even with no Content-Length.
    private async Task<string> ReadTextAsync(HttpContent content, int limit, string description, CancellationToken ct)
    {
        UpdateException TooLarge() => new($"The {description} is too large.");
        if (content.Headers.ContentLength > limit) throw TooLarge();
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            idle.CancelAfter(_idleTimeout);
            await using var source = await content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            using var body = new MemoryStream();
            var buffer = new byte[Math.Min(limit + 1, 16384)];
            while (true)
            {
                idle.CancelAfter(_idleTimeout);
                int count = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                if (count == 0) return System.Text.Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length).TrimStart('\uFEFF');
                if (body.Length + count > limit) throw TooLarge();
                body.Write(buffer, 0, count);
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new UpdateException(StalledMessage, ex);
        }
    }

    private const string WrongChecksumMessage = "The downloaded package doesn't match its checksum.";
    private const string StalledMessage = "The download stalled. Nothing was installed.";

    /// <summary>
    /// Streams the package to a .partial file while hashing it, then renames it. Returns the hash in hex. A read that
    /// gets nothing for <see cref="DefaultIdleTimeout"/> ends the download, so a stalled connection never waits forever.
    /// </summary>
    private async Task<string> DownloadFileAsync(Uri url, string target, CancellationToken ct)
    {
        using var response = await GetFollowingAllowedRedirectsAsync(url, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > MaxPackageBytes) throw new UpdateException("The package is larger than 200 MB.");

        var partial = target + ".partial";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long total = 0;
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    idle.CancelAfter(_idleTimeout);
                    int read;
                    try
                    {
                        read = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                    {
                        throw new UpdateException(StalledMessage, ex);
                    }
                    if (read == 0) break;
                    total += read;
                    if (total > MaxPackageBytes) throw new UpdateException("The package is larger than 200 MB.");
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            File.Move(partial, target, overwrite: true);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
        return Checksums.ToHex(hash.GetHashAndReset());
    }

    /// <summary>A GET that follows redirects itself, only to allowed hosts, so a redirect can't lead anywhere else.</summary>
    private async Task<HttpResponseMessage> GetFollowingAllowedRedirectsAsync(Uri url, CancellationToken ct)
    {
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsAllowedDownload(url)) throw new UpdateException($"Downloads come only from GitHub; this one points to {url.Host}.");

            var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null) throw new UpdateException("GitHub answered with a redirect without a target.");
                url = location.IsAbsoluteUri ? location : new Uri(url, location);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                throw new UpdateException($"The download failed (HTTP {status}).");
            }
            return response;
        }
        throw new UpdateException("The download was redirected too often.");
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>
    /// Checks the file on the disk and unpacks it while it stays open, so what is unpacked is what was checked. Returns
    /// the hash of the exe.
    /// </summary>
    internal static string VerifyAndUnpack(string zip, string expectedSha256, string folder)
    {
        using var file = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Checksums.ToHex(SHA256.HashData(file)) != expectedSha256) throw new UpdateException(WrongChecksumMessage);
        file.Position = 0;
        return Unpack(file, folder);
    }

    /// <summary>
    /// Unpacks the package files, and only those, by their known names: a zip entry can't write anywhere else, and
    /// the updates folder holds nothing uninstall wouldn't know by name. Returns the SHA-256 of the exe as unpacked.
    /// </summary>
    public static string Unpack(Stream zip, string folder)
    {
        try
        {
            using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
            var allowed = AppFiles.PackageDocuments().Prepend(AppFiles.ExeName)
                .Select(name => name.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            long remaining = MaxUnpackedBytes;
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (!allowed.Contains(name)) continue;
                if (!entries.TryAdd(name, entry)) throw new UpdateException("The package contains duplicate files.");
                if (entry.Length > remaining) throw new UpdateException("The unpacked package is too large.");
                remaining -= entry.Length;
            }
            if (!entries.TryGetValue(AppFiles.ExeName, out var exeEntry)) throw new UpdateException("The package has no CopyFixPaste.exe.");

            foreach (var name in AppFiles.PackageDocuments().Prepend(AppFiles.ExeName))
            {
                if (!entries.TryGetValue(name.Replace('\\', '/'), out var entry)) continue;
                var target = Path.Combine(folder, name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }

            // Hashed from the package, not from the unpacked file, which something else could have changed by now.
            using var exe = exeEntry.Open();
            return Checksums.ToHex(SHA256.HashData(exe));
        }
        catch (InvalidDataException ex)
        {
            throw new UpdateException("The package is not a valid zip file.", ex);
        }
    }

    /// <summary>The unpacked exe must be CopyFixPaste, in the version the release's tag names.</summary>
    public static void CheckExe(string exe, Version version)
    {
        var info = FileVersionInfo.GetVersionInfo(exe);
        if (info.ProductName != "CopyFixPaste") throw new UpdateException("The package's exe is not CopyFixPaste.");
        var exeVersion = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        if (AppVersions.Normalize(exeVersion) != AppVersions.Normalize(version))
            throw new UpdateException($"The package's exe has version {AppVersions.Display(exeVersion)}, not {AppVersions.Display(version)}.");
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Diagnostics.Log("update", $"not deleted: {ex.GetType().Name}"); }
    }
}
