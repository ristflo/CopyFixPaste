# Checks for make-portable.ps1, in a file of their own so that package-checks.tests.ps1 can run them on dummy files.

# What the package holds, exactly. The updater unpacks the same names (AppFiles.PackageDocuments).
$PackageEntries = @('CopyFixPaste.exe', 'README.md', 'LICENSE.txt', 'THIRD-PARTY-NOTICES.txt',
    'licenses/Apache-2.0.txt', 'licenses/dotnet-LICENSE.txt', 'licenses/dotnet-THIRD-PARTY-NOTICES.txt')

# The version as the zip's name has it, from <Version>, which must be major.minor.patch. A patch number of 0 is left out:
# versions up to 2.11.3 look for exactly that name (ReleaseInfo.PackageName).
function Get-PackageVersion([string]$version) {
    if ($version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') { throw "<Version>$version</Version> is not major.minor.patch, such as 2.12.0." }
    if ($Matches[3] -eq '0') { "$($Matches[1]).$($Matches[2])" } else { $version }
}

# Deletes a file or folder of an earlier build. A file that can't be deleted stops the build: it would be packed again.
function Remove-Leftover([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return }
    Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop
    if (Test-Path -LiteralPath $path) { throw "$path could not be deleted; nothing was packaged." }
}

# Throws unless the zip holds each of $PackageEntries once and nothing else.
function Assert-PackageEntries([string]$zip) {
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try { $names = @($archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') } | Where-Object { -not $_.EndsWith('/') }) }
    finally { $archive.Dispose() }

    $problems = @($names | Where-Object { $_ -cnotin $PackageEntries } | Sort-Object -Unique | ForEach-Object { "unexpected: $_" })
    $problems += @($PackageEntries | Where-Object { $_ -cnotin $names } | ForEach-Object { "missing: $_" })
    $problems += @($names | Group-Object | Where-Object Count -gt 1 | ForEach-Object { "more than once: $($_.Name)" })
    if ($problems) { throw "The package doesn't hold what it should:`n  $($problems -join "`n  ")" }
}

# Gives every file in the zip the current UTC time. A zip stores local times without a time zone, so next to the UTC time
# of the public commit they would show which one the package was built in.
function Set-UtcEntryTimes([string]$zip) {
    $now = [DateTimeOffset]::UtcNow
    $archive = [IO.Compression.ZipFile]::Open($zip, 'Update')
    try { foreach ($entry in $archive.Entries) { $entry.LastWriteTime = $now } }
    finally { $archive.Dispose() }
}

# Uninstall and update recognise the license files by their hashes. Throws when AppFiles.cs doesn't list one that is
# about to be shipped, for example after an update of .NET.
function Assert-KnownLicenses([string]$stage, [string]$appFiles) {
    $source = Get-Content -LiteralPath $appFiles -Raw
    $missing = foreach ($entry in $PackageEntries | Where-Object { $_ -like 'licenses/*' -or $_ -eq 'LICENSE.txt' }) {
        [byte[]]$bytes = [IO.File]::ReadAllBytes((Join-Path $stage $entry)).Where({ $_ -ne 13 }) # without CR, as AppFiles.LicenseHash
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        if (-not $source.Contains("`"$hash`"")) { "$entry $hash" }
    }
    if ($missing) { throw "Add these license texts to KnownLicenses in AppFiles.cs (keep the old ones):`n  $($missing -join "`n  ")" }
}
