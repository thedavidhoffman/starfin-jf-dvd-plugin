param([ValidateSet('win-x64','linux-x64')][string]$Runtime = 'win-x64', [switch]$NoRestore,
    [ValidatePattern('^[a-z]+\.[0-9]+(?:\.[0-9]+)*$')][string]$ReleaseLabel = 'beta.0.1',
    [string]$OutputDirectory = 'artifacts')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location $projectRoot
try {
    $packageOutput = [IO.Path]::GetFullPath((Join-Path $projectRoot $OutputDirectory))
    New-Item -ItemType Directory -Force $packageOutput | Out-Null
    foreach ($tool in @('dotnet', 'python', 'docker', 'tar')) {
        if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "Build prerequisite missing: $tool" }
    }
    if ((& docker info --format '{{.OSType}}') -ne 'linux' -or $LASTEXITCODE -ne 0) { throw 'Packaging requires a running Docker Linux engine.' }
    python -c "import sys; assert sys.version_info >= (3,11), 'Python 3.11 or newer is required'"
    if ($LASTEXITCODE -ne 0) { throw 'Python prerequisite check failed.' }
    python (Join-Path $PSScriptRoot 'Fetch-DvdFfmpeg.py') --runtime $Runtime
    if ($LASTEXITCODE -ne 0) { throw 'FFmpeg preparation failed.' }
    & (Join-Path $PSScriptRoot 'Prepare-DvdNavigation.ps1') -SourcesOnly
    & (Join-Path $PSScriptRoot 'Prepare-CheckpointDecoder.ps1') -Runtime $Runtime
    if ($Runtime -eq 'linux-x64') {
        & (Join-Path $PSScriptRoot 'Prepare-SlangRuntime.ps1') -Runtime linux-x64
        $linuxOutput = Join-Path $packageOutput ('linux-build-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force $linuxOutput | Out-Null
        docker build -t starfin-dvd-linux-builder:1 scripts/linux
        if ($LASTEXITCODE -ne 0) { throw 'Linux build image failed.' }
        docker run --rm --env "STARFIN_RELEASE_LABEL=$ReleaseLabel" --mount "type=bind,source=$projectRoot,target=/repo,readonly" --mount "type=bind,source=$linuxOutput,target=/out" starfin-dvd-linux-builder:1 bash /repo/scripts/linux/build.sh
        if ($LASTEXITCODE -ne 0) { throw 'Linux build or validation failed.' }
        docker run --rm --network none --entrypoint /bin/sh --mount "type=bind,source=$projectRoot,target=/repo,readonly" --mount "type=bind,source=$linuxOutput,target=/out" jellyfin/jellyfin@sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771 /repo/scripts/linux/container-smoke.sh
        if ($LASTEXITCODE -ne 0) { throw 'Official Jellyfin container playback validation failed.' }
        $zip = Join-Path $packageOutput "Starfin.Dvd.Plugin-linux-x64.$ReleaseLabel.zip"
        Copy-Item -LiteralPath (Join-Path $linuxOutput "Starfin.Dvd.Plugin-linux-x64.$ReleaseLabel.zip") -Destination $zip
        Get-Item $zip | Select-Object FullName, Length
        Get-FileHash $zip -Algorithm SHA256
        return
    }
    & (Join-Path $PSScriptRoot 'Prepare-SlangRuntime.ps1')
    & (Join-Path $PSScriptRoot 'Prepare-ProcessGuard.ps1')
    $bundledRoot = Join-Path $projectRoot "tools/ffmpeg/$Runtime"
    $bundledExe = Join-Path $bundledRoot 'ffmpeg.exe'
    $provenance = Get-Content (Join-Path $bundledRoot 'provenance.json') -Raw | ConvertFrom-Json
    if ((Get-FileHash -LiteralPath $bundledExe -Algorithm SHA256).Hash -ne $provenance.executableSha256) {
        throw 'Bundled FFmpeg does not match its acquisition record. Run scripts/Fetch-DvdFfmpeg.py.'
    }
    $restoreArguments = @()
    if ($NoRestore) { $restoreArguments = @('--no-restore') }
    dotnet build src/Starfin.Dvd.Plugin -c Release @restoreArguments
    if ($LASTEXITCODE -ne 0) { throw 'Plugin build failed.' }
    & (Join-Path $PSScriptRoot 'Build-DvdCheckpoint.ps1')
    dotnet build src/Starfin.Dvd.NativeHost -c Release --configfile tools/Libdvdnav.Experiment/NuGet.Config @restoreArguments
    if ($LASTEXITCODE -ne 0) { throw 'Native helper build failed.' }
    # Fresh staging prevents old binaries or other platforms leaking into this package.
    $packageRoot = Join-Path $packageOutput ("plugin-package-$Runtime-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $packageRoot | Out-Null
    $nativeRoot = Join-Path $packageRoot 'dvdnav'
    New-Item -ItemType Directory -Force $nativeRoot | Out-Null
    Copy-Item tools/process-guard/win-x64/dvd-process-guard.exe $nativeRoot
    Copy-Item tools/dvdnav/win-x64/* -Destination $nativeRoot -Recurse
    Copy-Item artifacts/build/native-checkpoint/win-x64/libdvdnav-4.dll, artifacts/build/native-checkpoint/win-x64/checkpoint-build.json $nativeRoot
    python (Join-Path $PSScriptRoot 'Stage-NativeSources.py') $projectRoot (Join-Path $nativeRoot 'sources/native')
    if ($LASTEXITCODE -ne 0) { throw 'Native build source staging failed.' }
    foreach ($name in @('Starfin.Dvd.NativeHost.exe','Starfin.Dvd.NativeHost.dll','Starfin.Dvd.NativeHost.deps.json','Starfin.Dvd.NativeHost.runtimeconfig.json')) {
        Copy-Item (Join-Path 'src/Starfin.Dvd.NativeHost/bin/Release/net10.0' $name) $nativeRoot
    }
    Copy-Item src/Starfin.Dvd.NativeHost/bin/Release/net10.0/slangfx (Join-Path $nativeRoot 'slangfx') -Recurse
    Copy-Item tools/decoder/win-x64 (Join-Path $nativeRoot 'decoder') -Recurse
    # Include corresponding helper sources with their original relative project layout.
    $managed = Join-Path $nativeRoot 'sources/managed/src'
    python (Join-Path $PSScriptRoot 'Stage-ManagedSources.py') $projectRoot $managed
    if ($LASTEXITCODE -ne 0) { throw 'Managed source staging failed.' }
    Copy-Item src/Starfin.Dvd.Plugin/LICENSE (Join-Path $nativeRoot 'sources/managed')
    Copy-Item -LiteralPath 'src/Starfin.Dvd.Plugin/bin/Release/net10.0/Starfin.Dvd.Plugin.dll' -Destination $packageRoot
    $scannerAssemblies = @('Starfin.Dvd.Core.dll', 'DiscUtils.Core.dll', 'DiscUtils.Iso9660.dll', 'DiscUtils.Streams.dll', 'DiscUtils.Udf.dll', 'LTRData.Extensions.dll')
    foreach ($assembly in $scannerAssemblies) {
        Copy-Item -LiteralPath (Join-Path 'src/Starfin.Dvd.Plugin/bin/Release/net10.0' $assembly) -Destination $packageRoot
    }
    Copy-Item -LiteralPath 'src/Starfin.Dvd.Plugin/LICENSE' -Destination $packageRoot
    Copy-Item -LiteralPath 'src/Starfin.Dvd.Plugin/Assets/plugin-image.png' -Destination $packageRoot
    $ffmpegRoot = Join-Path $packageRoot 'ffmpeg'
    New-Item -ItemType Directory -Force $ffmpegRoot | Out-Null
    Copy-Item -LiteralPath $bundledExe -Destination $ffmpegRoot
    $upstreamDirectory = [IO.Path]::GetFileNameWithoutExtension($provenance.archive)
    Copy-Item -LiteralPath (Join-Path $bundledRoot "upstream/$upstreamDirectory/LICENSE.txt") -Destination $ffmpegRoot
    $manifest = [ordered]@{
        category = 'General'; changelog = 'Selectable video filters with descriptions, cached Vulkan capability discovery, and filter-change acknowledgment status. Every title filter change uses checkpoint-based stream replacement, preserving pause and DVD state. Replace the complete dvdnav folder, including slangfx.'
        description = 'Play DVD ISO images through the Starfin Roku client for Jellyfin, with interactive original DVD menus, chapter navigation, audio selection, and access to bonus features. Starfin DVD handles DVD processing and streaming on your Jellyfin server.'
        guid = 'ac620b96-557e-44ee-874f-59d66172a67b'
        name = 'Starfin DVD'; overview = 'DVD ISO support for compatible Starfin clients'
        owner = 'Starfin'; targetAbi = '12.0.0.0'; version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $packageRoot 'Starfin.Dvd.Plugin.dll')).Version.ToString()
        imagePath = 'plugin-image.png'
        # Jellyfin recursively loads every DLL unless this list is supplied.
        # Native libraries and the isolated helper must only load in its process.
        assemblies = @('Starfin.Dvd.Plugin.dll') + $scannerAssemblies
    }
    foreach ($assembly in $manifest.assemblies) {
        $null = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $packageRoot $assembly))
    }
    # Windows PowerShell's Set-Content -Encoding UTF8 adds a BOM, which Jellyfin rejects.
    [IO.File]::WriteAllText((Join-Path $packageRoot 'meta.json'), ($manifest | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
    $zip = Join-Path $packageOutput "Starfin.Dvd.Plugin-$Runtime.$ReleaseLabel.zip"
    # Keep NOTICE.md and WINDOWS-PACKAGE.md in the project, not in distributed ZIPs.
    $files = (@('Starfin.Dvd.Plugin.dll', 'ffmpeg', 'dvdnav', 'LICENSE', 'meta.json', 'plugin-image.png') + $scannerAssemblies) | ForEach-Object { Join-Path $packageRoot $_ }
    Compress-Archive -LiteralPath $files -DestinationPath $zip -Force
    Get-Item $zip | Select-Object FullName, Length
    Get-FileHash $zip -Algorithm SHA256
    # Only remove this run's staging directory after archive creation and hashing succeed.
    $stagingPath = (Resolve-Path -LiteralPath $packageRoot).ProviderPath
    $artifactsPath = (Resolve-Path -LiteralPath $packageOutput).ProviderPath
    if ((Split-Path $stagingPath -Parent) -ne $artifactsPath -or
        (Split-Path $stagingPath -Leaf) -notmatch '^plugin-package-win-x64-[0-9a-f]{32}$') {
        throw "Refusing to clean unexpected staging directory: $stagingPath"
    }
    Remove-Item -LiteralPath $stagingPath -Recurse -Force
} finally {
    Pop-Location
}
