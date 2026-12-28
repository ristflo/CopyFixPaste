# Builds the portable package: dist\CopyFixPaste-<version>-win-x64-portable.zip.
# It holds a single self-contained CopyFixPaste.exe that needs no .NET installation, the README,
# the license and the third-party licenses. Next to it goes <zip>.sha256, the checksum the app's
# updater requires before it installs the package. Run from any folder: tools\make-portable.ps1
# -SkipTests skips the test run before publishing.

param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'CopyFixPaste.csproj'
. (Join-Path $PSScriptRoot 'package-checks.ps1')
$rid = 'win-x64'

[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not $version) { throw 'No <Version> in Directory.Build.props.' }
# The zip is named like the updater expects it (AppVersions.Display): major.minor, plus the build and revision parts
# only when they are not 0, so <Version>2.1.0</Version> gives CopyFixPaste-2.1-... and 2.1.3 gives CopyFixPaste-2.1.3-...
$parsed = $null
if (-not [System.Version]::TryParse($version, [ref]$parsed)) { throw "<Version>$version</Version> is not a version like 2.1 or 2.1.3." }
$version = if ($parsed.Revision -gt 0) { $parsed.ToString(4) } elseif ($parsed.Build -gt 0) { $parsed.ToString(3) } else { $parsed.ToString(2) }

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'CopyFixPaste.slnx') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; nothing was packaged.' }
}

$dist = Join-Path $root 'dist'
$name = "CopyFixPaste-$version-$rid-portable"
$stage = Join-Path $dist $name
$publish = Join-Path $dist "publish-$rid"
Remove-Leftover $stage
Remove-Leftover $publish

# One exe with the .NET runtime inside. WPF's native DLLs are packed in too and unpacked on first start.
# Trimming is off because WPF doesn't support it.
dotnet publish $project -c Release -r $rid --self-contained true -o $publish `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

$exe = Join-Path $publish 'CopyFixPaste.exe'
$leftovers = Get-ChildItem $publish -File | Where-Object Name -ne 'CopyFixPaste.exe'
if ($leftovers) { throw "Publish left files next to the exe: $($leftovers.Name -join ', ')" }

New-Item -ItemType Directory -Path (Join-Path $stage 'licenses') -Force | Out-Null
Copy-Item $exe $stage
Copy-Item (Join-Path $root 'README.md') $stage
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $stage 'LICENSE.txt')
Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.txt') $stage

# The license texts of what the exe contains, taken from the packages the build used.
$assets = Get-Content (Join-Path $root 'obj\project.assets.json') -Raw | ConvertFrom-Json
$packages = $assets.packageFolders.PSObject.Properties.Name
$framework = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.TargetFramework
$manifest = Join-Path $root "obj\Release\$framework\$rid\CopyFixPaste.deps.json"
$libraries = (Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json).libraries.PSObject.Properties.Name

function Find-BuildPackage([string]$id, [string]$library = $id) {
    $matchesForId = @($libraries | Where-Object { $_.StartsWith("$library/", 'OrdinalIgnoreCase') })
    if ($matchesForId.Count -ne 1) { throw "Expected one version of $library in $manifest." }
    $resolved = $matchesForId[0].Split('/')[1]
    foreach ($folder in $packages) {
        $path = Join-Path $folder "$($id.ToLowerInvariant())\$resolved"
        if (Test-Path -LiteralPath $path -PathType Container) { return $path }
    }
    throw "Package $id $resolved from $manifest was not found in the restore folders."
}

$anthropicPkg = Find-BuildPackage 'Anthropic'
$runtimePkg = Find-BuildPackage "Microsoft.NETCore.App.Runtime.$rid" "runtimepack.Microsoft.NETCore.App.Runtime.$rid"
Copy-Item (Join-Path $anthropicPkg 'LICENSE') (Join-Path $stage 'licenses\Apache-2.0.txt')
Copy-Item (Join-Path $runtimePkg 'LICENSE.TXT') (Join-Path $stage 'licenses\dotnet-LICENSE.txt')
Copy-Item (Join-Path $runtimePkg 'THIRD-PARTY-NOTICES.TXT') (Join-Path $stage 'licenses\dotnet-THIRD-PARTY-NOTICES.txt')

$zip = Join-Path $dist "$name.zip"
$checksum = "$zip.sha256"
Assert-KnownLicenses $stage (Join-Path $root 'Shared\Services\Installation\AppFiles.cs')
Remove-Leftover $zip
Remove-Leftover $checksum
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
try { Assert-PackageEntries $zip }
catch {
    Remove-Item -LiteralPath $zip -Force # a package that failed its check must not lie around
    throw
}
Remove-Item $publish -Recurse -Force

# The format of sha256sum: the hash in lower case, two spaces, the file name. The updater reads the hash.
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($checksum, "$hash  $name.zip`n", [Text.UTF8Encoding]::new($false))

$size = (Get-Item $zip).Length / 1MB
Write-Host ("Packaged {0} ({1:N1} MB), from {2}." -f $zip, $size, (Split-Path $runtimePkg -Leaf | ForEach-Object { "runtime $_" }))
Write-Host "SHA-256 $hash in $(Split-Path $checksum -Leaf)."
