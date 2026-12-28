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
