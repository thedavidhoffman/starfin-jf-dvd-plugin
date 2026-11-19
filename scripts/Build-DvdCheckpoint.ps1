param([string]$ZigPath = $env:STARFIN_ZIG)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $ZigPath) { $ZigPath = Join-Path $repo 'artifacts/save-restore-experiment/zig-x86_64-windows-0.14.1/zig.exe' }
if (-not (Test-Path -LiteralPath $ZigPath)) { throw 'Set STARFIN_ZIG to the Zig 0.14.1 executable before building the native checkpoint extension.' }
if ((& $ZigPath version) -ne '0.14.1') { throw 'The native checkpoint build requires Zig 0.14.1.' }
$root = Join-Path $repo 'artifacts/native-checkpoint/win-x64'
New-Item -ItemType Directory -Force $root | Out-Null
$archive = Join-Path $repo 'tools/dvdnav/win-x64/sources/libdvdnav-7.0.0.tar.gz'
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne '15D28086937647A95C3D6B083F0A86678CD4DD428914E319C64ADf52CADEc786') { throw 'libdvdnav source hash mismatch' }
tar -xf $archive -C $root
if ($LASTEXITCODE -ne 0) { throw 'Source extraction failed' }
$src = Join-Path $root 'libdvdnav-7.0.0'
$read = Join-Path $repo 'artifacts/libdvdnav-experiment/packages/mingw-w64-ucrt-x86_64-libdvdread-7.1.1-1-any/ucrt64'
@'
#define VERSION "7.0.0"
#define HAVE_GETTIMEOFDAY 1
#define HAVE_UNISTD_H 1
#define HAVE_STDINT_H 1
#define HAVE_INTTYPES_H 1
#define HAVE_STDLIB_H 1
#define HAVE_STRING_H 1
#define HAVE_STRINGS_H 1
#define HAVE_SYS_STAT_H 1
#define HAVE_SYS_TYPES_H 1
'@ | Set-Content "$src/config.h"
(Get-Content "$src/src/dvdnav/version.h.in" -Raw).Replace('@DVDNAV_MAJOR@','7').Replace('@DVDNAV_MINOR@','0').Replace('@DVDNAV_SUB@','0') | Set-Content "$src/src/dvdnav/version.h"
$files = @('dvdnav.c','highlight.c','logger.c','navigation.c','read_cache.c','searching.c','settings.c','vm/decoder.c','vm/getset.c','vm/play.c','vm/vm.c','vm/vmcmd.c','vm/vmget.c') | ForEach-Object { "$src/src/$_" }
$oldLocal=$env:ZIG_LOCAL_CACHE_DIR; $oldGlobal=$env:ZIG_GLOBAL_CACHE_DIR
try {
    $env:ZIG_LOCAL_CACHE_DIR=Join-Path $root 'cache'; $env:ZIG_GLOBAL_CACHE_DIR=Join-Path $repo 'artifacts/save-restore-experiment/zig-global-cache'
    & $ZigPath cc -target x86_64-windows-gnu -O2 -shared -mno-ms-bitfields -DHAVE_CONFIG_H -D_DEFAULT_SOURCE -DDVDNAV_API_EXPORT "-I$src" "-I$src/src" "-I$src/src/dvdnav" "-I$src/src/vm" "-I$read/include" @files "$repo/tools/dvdnav/checkpoint.c" "$read/lib/libdvdread.dll.a" -o "$root/libdvdnav-4.dll"
    if ($LASTEXITCODE -ne 0) { throw 'Native checkpoint build failed' }
    @{ checkpointAbi=1; libdvdnav='7.0.0'; compiler='Zig 0.14.1'; sourceSha256=(Get-FileHash $archive).Hash; extensionSha256=(Get-FileHash "$repo/tools/dvdnav/checkpoint.c").Hash; executableSha256=(Get-FileHash "$root/libdvdnav-4.dll").Hash } | ConvertTo-Json | Set-Content "$root/checkpoint-build.json"
} finally { $env:ZIG_LOCAL_CACHE_DIR=$oldLocal; $env:ZIG_GLOBAL_CACHE_DIR=$oldGlobal }
