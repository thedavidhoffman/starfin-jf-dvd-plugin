param([switch]$SourcesOnly)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$root = Join-Path $repo 'tools/dvdnav/win-x64'
$cache = Join-Path $repo 'tools/.generated/downloads/dvdnav'
$dependencies = Join-Path $repo 'tools/.generated/dependencies/dvdnav'
. (Join-Path $PSScriptRoot 'DependencyDownloads.ps1')
New-Item -ItemType Directory -Force $cache | Out-Null
if (-not $SourcesOnly) {
    New-Item -ItemType Directory -Force $root, (Join-Path $root 'sources'), (Join-Path $root 'licenses') | Out-Null
    # Older preparation mistakenly retained an anti-bot page as a source patch.
    $obsolete = Join-Path $root 'sources/64.patch'
    if ((Test-Path -LiteralPath $obsolete) -and (Get-FileHash -LiteralPath $obsolete).Hash -eq 'cd632fcde3f65e41c698541c9fb19bf38cc14008c8c53ec0b14ce2a5d402df91') {
        Remove-Item -LiteralPath $obsolete
    }
    foreach ($package in (Get-Content (Join-Path $repo 'tools/dvdnav/native-packages.lock.json') -Raw | ConvertFrom-Json)) {
        $archive = Join-Path $cache $package.file
        Get-VerifiedDependency $package.url $package.sha256 $archive
        $expanded = Join-Path $dependencies ('packages/' + $package.file.Replace('.pkg.tar.zst',''))
        New-Item -ItemType Directory -Force $expanded | Out-Null
        & tar -xf $archive -C $expanded
        if ($LASTEXITCODE -ne 0) { throw "Extraction failed: $archive" }
        Get-ChildItem (Join-Path $expanded 'ucrt64/bin') -Filter '*.dll' | Copy-Item -Destination $root
        Get-ChildItem (Join-Path $expanded 'ucrt64/share/licenses') -Directory | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $root 'licenses') -Recurse -Force
        }
        Copy-Item (Join-Path $expanded '.BUILDINFO') (Join-Path $root ('sources/'+$package.file+'.BUILDINFO'))
        Copy-Item (Join-Path $expanded '.PKGINFO') (Join-Path $root ('sources/'+$package.file+'.PKGINFO'))
    }
}
foreach ($source in (Get-Content (Join-Path $repo 'tools/dvdnav/sources.lock.json') -Raw | ConvertFrom-Json)) {
    $cached = Join-Path $cache ('sources/' + $source.file)
    New-Item -ItemType Directory -Force (Split-Path $cached -Parent) | Out-Null
    Get-VerifiedDependency $source.url $source.sha256 $cached
    $sourceRoot = Join-Path $dependencies 'sources'
    New-Item -ItemType Directory -Force $sourceRoot | Out-Null
    Copy-Item -LiteralPath $cached -Destination $sourceRoot -Force
    if (-not $SourcesOnly) { Copy-Item $cached (Join-Path $root ('sources/'+$source.file)) -Force }
}
if (-not $SourcesOnly) {
    Copy-Item (Join-Path $repo 'tools/dvdnav/native-packages.lock.json'), (Join-Path $repo 'tools/dvdnav/sources.lock.json') -Destination $root -Force
    Copy-Item (Join-Path $repo 'tools/dvdnav/README.md') -Destination $root -Force
}
Write-Output "Verified native navigation dependencies: $dependencies"
