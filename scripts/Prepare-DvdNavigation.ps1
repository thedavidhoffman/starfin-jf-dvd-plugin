$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$root = Join-Path $repo 'tools/dvdnav/win-x64'
$cache = Join-Path $repo 'artifacts/libdvdnav-experiment'
New-Item -ItemType Directory -Force $root, $cache, (Join-Path $root 'sources'), (Join-Path $root 'licenses') | Out-Null
function Acquire($entry, $destination) {
    if (-not (Test-Path -LiteralPath $destination)) { Invoke-WebRequest $entry.url -OutFile $destination -UseBasicParsing }
    if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $entry.sha256) { throw "Hash mismatch: $destination" }
}
foreach ($package in (Get-Content (Join-Path $repo 'tools/dvdnav/native-packages.lock.json') -Raw | ConvertFrom-Json)) {
    $archive = Join-Path $cache $package.file
    Acquire $package $archive
    $expanded = Join-Path $cache ('packages/' + $package.file.Replace('.pkg.tar.zst',''))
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
foreach ($source in (Get-Content (Join-Path $repo 'tools/dvdnav/sources.lock.json') -Raw | ConvertFrom-Json)) {
    $cached = Join-Path $cache ('sources/' + $source.file)
    New-Item -ItemType Directory -Force (Split-Path $cached -Parent) | Out-Null
    Acquire $source $cached
    Copy-Item $cached (Join-Path $root ('sources/'+$source.file)) -Force
}
Copy-Item (Join-Path $repo 'tools/dvdnav/native-packages.lock.json'), (Join-Path $repo 'tools/dvdnav/sources.lock.json') -Destination $root -Force
Copy-Item (Join-Path $repo 'tools/dvdnav/README.md') -Destination $root -Force
Write-Output "Verified native navigation bundle: $root"
