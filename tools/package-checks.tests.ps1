# Tests package-checks.ps1 on dummy files in the temp folder. Builds and publishes nothing.
# Run with PowerShell 7: tools\package-checks.tests.ps1

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'package-checks.ps1')
$folder = Join-Path ([IO.Path]::GetTempPath()) "cfp-package-checks-$([guid]::NewGuid())"

function New-Stage {
    $stage = Join-Path $folder ([guid]::NewGuid())
    foreach ($entry in $PackageEntries) {
        $file = Join-Path $stage $entry
        [IO.Directory]::CreateDirectory((Split-Path -Parent $file)) | Out-Null
        [IO.File]::WriteAllText($file, "dummy $entry`r`n")
    }
    $stage
}

function New-Zip([string]$stage) {
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath "$stage.zip"
    "$stage.zip"
}

function Assert-Throws([string]$name, [string]$expected, [scriptblock]$action) {
    try { & $action } catch {
        if ($_.Exception.Message -notlike "*$expected*") { throw "$name`: wrong error: $($_.Exception.Message)" }
        Write-Host "ok  $name"
        return
    }
    throw "$name`: no error."
}

try {
    foreach ($case in @('2.11.3', '2.11.3'), @('2.12.0', '2.12'), @('3.0.0', '3.0'), @('2.10.10', '2.10.10')) {
        $name = Get-PackageVersion $case[0]
        if ($name -cne $case[1]) { throw "The package version of $($case[0]) is $name, not $($case[1])." }
    }
    foreach ($version in '2.12', '2', '2.12.0.0', '2.12.0-beta', 'v2.12.0', '2.012.0', '') {
        Assert-Throws "the version '$version'" 'is not major.minor.patch' { Get-PackageVersion $version }
    }

    Assert-PackageEntries (New-Zip (New-Stage))
    Write-Host 'ok  a complete package'

    $stage = New-Stage
    [IO.File]::WriteAllText((Join-Path $stage 'extra.txt'), 'x')
    Assert-Throws 'a file of an earlier build' 'unexpected: extra.txt' { Assert-PackageEntries (New-Zip $stage) }

    $stage = New-Stage
    [IO.File]::Delete((Join-Path $stage 'licenses/Apache-2.0.txt'))
    Assert-Throws 'a missing license' 'missing: licenses/Apache-2.0.txt' { Assert-PackageEntries (New-Zip $stage) }

    $zip = New-Zip (New-Stage)
    $archive = [IO.Compression.ZipFile]::Open($zip, 'Update')
    try { $archive.CreateEntry('README.md') | Out-Null } finally { $archive.Dispose() }
    Assert-Throws 'a duplicate' 'more than once: README.md' { Assert-PackageEntries $zip }

    $stage = New-Stage
    Get-ChildItem $stage -Recurse -File | ForEach-Object { $_.LastWriteTime = '2020-01-02 03:04:06' }
    $zip = New-Zip $stage
    Set-UtcEntryTimes $zip
    Assert-PackageEntries $zip
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($entry in $archive.Entries) {
            $off = [math]::Abs(($entry.LastWriteTime.DateTime - [DateTime]::UtcNow).TotalMinutes)
            if ($off -gt 2) { throw "$($entry.FullName) has the time $($entry.LastWriteTime.DateTime), not the current UTC time." }
            $reader = [IO.StreamReader]::new($entry.Open())
            try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
            if ($text -cne "dummy $($entry.FullName.Replace('\', '/'))`r`n") { throw "$($entry.FullName) was changed." }
        }
    }
    finally { $archive.Dispose() }
    Write-Host 'ok  UTC times, contents unchanged'

    if ($IsWindows) {
        $stage = New-Stage
        $open = [IO.File]::Open((Join-Path $stage 'README.md'), 'Open', 'Read', 'Read')
        try { Assert-Throws 'a leftover that is in use' '' { Remove-Leftover $stage } } finally { $open.Dispose() }
    }
    $stage = New-Stage
    Remove-Leftover $stage
    Remove-Leftover $stage # nothing there: fine
    if (Test-Path $stage) { throw 'The leftover is still there.' }

    $stage = New-Stage
    $appFiles = Join-Path $folder 'AppFiles.cs'
    $hashes = $PackageEntries | ForEach-Object {
        $lf = [Text.Encoding]::UTF8.GetBytes("dummy $_`n")
        '"' + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($lf)).ToLowerInvariant() + '"'
    }
    [IO.File]::WriteAllText($appFiles, $hashes -join ",`n")
    Assert-KnownLicenses $stage $appFiles
    Write-Host 'ok  known licenses, whatever their line ends'
    [IO.File]::AppendAllText((Join-Path $stage 'licenses/dotnet-LICENSE.txt'), 'changed')
    Assert-Throws 'a license text that changed' 'licenses/dotnet-LICENSE.txt' { Assert-KnownLicenses $stage $appFiles }
}
finally { Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue }
