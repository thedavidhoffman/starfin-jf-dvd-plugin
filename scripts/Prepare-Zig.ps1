param([string]$ZigPath = $env:STARFIN_ZIG)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$lock = Get-Content (Join-Path $repo 'tools/zig/windows.lock.json') -Raw | ConvertFrom-Json
if (-not $ZigPath) {
    . (Join-Path $PSScriptRoot 'DependencyDownloads.ps1')
    $archive = Join-Path $repo ('tools/.generated/downloads/zig/' + $lock.directory + '.zip')
    Get-VerifiedDependency $lock.url $lock.sha256 $archive
    $root = Join-Path $repo 'tools/.generated/toolchains/zig'
    $ZigPath = Join-Path $root ($lock.directory + '/zig.exe')
    python (Join-Path $PSScriptRoot 'Restore-ZigArchive.py') $archive $root
    if ($LASTEXITCODE -ne 0) { throw 'Zig toolchain validation/restoration failed.' }
}
if (-not (Test-Path -LiteralPath $ZigPath)) { throw "Zig executable missing: $ZigPath" }
$version = & $ZigPath version
if ($LASTEXITCODE -ne 0 -or $version -ne $lock.version) { throw "Zig $($lock.version) is required: $ZigPath" }
return $ZigPath
