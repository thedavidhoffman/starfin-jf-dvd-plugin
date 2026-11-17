$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$destination = Join-Path $repo 'artifacts/libdvdnav-experiment'
$native = Join-Path $destination 'native'
New-Item -ItemType Directory -Force $native | Out-Null
$packages = Get-Content (Join-Path $PSScriptRoot 'native-packages.lock.json') -Raw | ConvertFrom-Json
foreach ($package in $packages) {
    $archive = Join-Path $destination $package.file
    if (-not (Test-Path -LiteralPath $archive)) {
        Invoke-WebRequest $package.url -OutFile $archive -UseBasicParsing
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $package.sha256) {
        throw "Package hash mismatch: $($package.file)"
    }
    $expanded = Join-Path $destination ('packages/' + $package.file.Replace('.pkg.tar.zst', ''))
    New-Item -ItemType Directory -Force $expanded | Out-Null
    & tar -xf $archive -C $expanded
    if ($LASTEXITCODE -ne 0) { throw "Could not extract $archive" }
    Get-ChildItem -LiteralPath (Join-Path $expanded 'ucrt64/bin') -Filter '*.dll' |
        Copy-Item -Destination $native
}
Write-Output "Native DLLs: $native"
Write-Output 'Original headers, package metadata, and license files retained under packages/.'
