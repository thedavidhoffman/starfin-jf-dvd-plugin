param([string]$ZigPath = $env:STARFIN_ZIG, [switch]$IncludeTests)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $ZigPath) { $ZigPath = Join-Path $repo 'artifacts/save-restore-experiment/zig-x86_64-windows-0.14.1/zig.exe' }
if (!(Test-Path -LiteralPath $ZigPath)) { throw 'Set STARFIN_ZIG to the Zig compiler before building the process supervisor.' }
$output = Join-Path $repo 'tools/process-guard/win-x64'
New-Item -ItemType Directory -Force $output | Out-Null
$oldLocal = $env:ZIG_LOCAL_CACHE_DIR; $oldGlobal = $env:ZIG_GLOBAL_CACHE_DIR
try {
    $env:ZIG_LOCAL_CACHE_DIR = Join-Path $repo 'artifacts/process-guard-cache'
    $env:ZIG_GLOBAL_CACHE_DIR = Join-Path $repo 'artifacts/save-restore-experiment/zig-global-cache'
    & $ZigPath cc -target x86_64-windows-gnu -O2 -municode (Join-Path $repo 'tools/process-guard/process-guard.c') -o (Join-Path $output 'dvd-process-guard.exe')
    if ($LASTEXITCODE -ne 0) { throw 'Process supervisor build failed.' }
    if ($IncludeTests) {
        & $ZigPath cc -target x86_64-windows-gnu -O2 -municode -DSTARFIN_GUARD_TEST_STARTUP (Join-Path $repo 'tools/process-guard/process-guard.c') -o (Join-Path $output 'dvd-process-guard-startup-test.exe')
        if ($LASTEXITCODE -ne 0) { throw 'Startup containment test supervisor build failed.' }
    }
} finally { $env:ZIG_LOCAL_CACHE_DIR = $oldLocal; $env:ZIG_GLOBAL_CACHE_DIR = $oldGlobal }
