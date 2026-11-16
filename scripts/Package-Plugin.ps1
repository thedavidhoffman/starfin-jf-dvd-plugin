param([ValidateSet('win-x64')][string]$Runtime = 'win-x64')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location $projectRoot
try {
    $bundledRoot = Join-Path $projectRoot "tools/ffmpeg/$Runtime"
    $bundledExe = Join-Path $bundledRoot 'ffmpeg.exe'
    $provenance = Get-Content (Join-Path $bundledRoot 'provenance.json') -Raw | ConvertFrom-Json
    if ((Get-FileHash -LiteralPath $bundledExe -Algorithm SHA256).Hash -ne $provenance.executableSha256) {
        throw 'Bundled FFmpeg does not match its acquisition record. Run scripts/Fetch-DvdFfmpeg.py.'
    }
    dotnet build src/Starfin.Dvd.Plugin -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Plugin build failed.' }
    # Fresh staging prevents old binaries or other platforms leaking into this package.
    $packageRoot = Join-Path $projectRoot ("artifacts/plugin-package-$Runtime-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $packageRoot | Out-Null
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
        category = 'General'; changelog = 'Support proportional poster resizing with an optional width parameter using Jellyfin image processing and caching. Original posters and existing full-size requests remain unchanged.'
        description = 'Play DVD ISO images through the Starfin Roku client for Jellyfin, with interactive original DVD menus, chapter navigation, audio selection, and access to bonus features. Starfin DVD handles DVD processing and streaming on your Jellyfin server.'
        guid = 'ac620b96-557e-44ee-874f-59d66172a67b'
        name = 'Starfin DVD'; overview = 'DVD ISO support for compatible Starfin clients'
        owner = 'Starfin'; targetAbi = '12.0.0.0'; version = '0.1.21.0'
        imagePath = 'plugin-image.png'
    }
    # Windows PowerShell's Set-Content -Encoding UTF8 adds a BOM, which Jellyfin rejects.
    [IO.File]::WriteAllText((Join-Path $packageRoot 'meta.json'), ($manifest | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
    $zip = Join-Path $projectRoot "artifacts/Starfin.Dvd.Plugin-0.1.21-$Runtime.zip"
    # Keep NOTICE.md and WINDOWS-PACKAGE.md in the project, not in distributed ZIPs.
    $files = (@('Starfin.Dvd.Plugin.dll', 'ffmpeg', 'LICENSE', 'meta.json', 'plugin-image.png') + $scannerAssemblies) | ForEach-Object { Join-Path $packageRoot $_ }
    Compress-Archive -LiteralPath $files -DestinationPath $zip -Force
    Get-Item $zip | Select-Object FullName, Length
    Get-FileHash $zip -Algorithm SHA256
} finally {
    Pop-Location
}
