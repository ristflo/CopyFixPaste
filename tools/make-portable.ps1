# Builds the portable package: dist\CopyFixPaste-<version>-win-x64-portable.zip.
# It holds a single self-contained CopyFixPaste.exe that needs no .NET installation, the README,
# the license and the third-party licenses. Run from any folder: tools\make-portable.ps1
# -SkipTests skips the test run before publishing.

param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'CopyFixPaste.csproj'
$rid = 'win-x64'

[xml]$csproj = Get-Content $project
$version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not $version) { throw 'No <Version> in CopyFixPaste.csproj.' }

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'CopyFixPaste.slnx') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; nothing was packaged.' }
}

$dist = Join-Path $root 'dist'
$name = "CopyFixPaste-$version-$rid-portable"
$stage = Join-Path $dist $name
$publish = Join-Path $dist "publish-$rid"
Remove-Item $stage, $publish -Recurse -Force -ErrorAction SilentlyContinue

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
$packages = $assets.packageFolders.PSObject.Properties.Name | Select-Object -First 1
function Find-Package([string]$id) {
    $dir = Get-ChildItem (Join-Path $packages $id.ToLowerInvariant()) -Directory -ErrorAction SilentlyContinue |
        Sort-Object { [version]($_.Name -replace '-.*$', '') } | Select-Object -Last 1
    if (-not $dir) { throw "Package $id not found in $packages." }
    $dir.FullName
}
$anthropicPkg = Find-Package 'Anthropic'
$runtimePkg = Find-Package "Microsoft.NETCore.App.Runtime.$rid"
Copy-Item (Join-Path $anthropicPkg 'LICENSE') (Join-Path $stage 'licenses\Apache-2.0.txt')
Copy-Item (Join-Path $runtimePkg 'LICENSE.TXT') (Join-Path $stage 'licenses\dotnet-LICENSE.txt')
Copy-Item (Join-Path $runtimePkg 'THIRD-PARTY-NOTICES.TXT') (Join-Path $stage 'licenses\dotnet-THIRD-PARTY-NOTICES.txt')

$zip = Join-Path $dist "$name.zip"
Remove-Item $zip -Force -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Remove-Item $publish -Recurse -Force

$size = (Get-Item $zip).Length / 1MB
Write-Host ("Packaged {0} ({1:N1} MB), from {2}." -f $zip, $size, (Split-Path $runtimePkg -Leaf | ForEach-Object { "runtime $_" }))
