param([ValidateSet('win-x64','linux-x64')][string]$Runtime = 'win-x64')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$source = Join-Path $repo 'tools/decoder'
$lock = Get-Content (Join-Path $source 'source.lock.json') -Raw | ConvertFrom-Json
$archive = Join-Path $source ('sources/' + $lock.archive)
New-Item -ItemType Directory -Force (Split-Path $archive -Parent) | Out-Null
if (-not (Test-Path -LiteralPath $archive)) { Invoke-WebRequest -Uri $lock.url -OutFile $archive }
if ((Get-FileHash -LiteralPath $archive).Hash -ne $lock.sha256) { throw 'Checkpoint decoder source hash mismatch.' }
$output = Join-Path $source $Runtime
$binary = Join-Path $output $(if ($Runtime -eq 'win-x64') { 'ffmpeg.exe' } else { 'ffmpeg' })
$recordPath = Join-Path $output 'build.json'
$bridge = Join-Path $output $(if ($Runtime -eq 'win-x64') { 'dvd-media-bridge.exe' } else { 'dvd-media-bridge' })
if ((Test-Path $recordPath) -and (Test-Path $binary) -and (Test-Path $bridge)) {
    $record = Get-Content $recordPath -Raw | ConvertFrom-Json
    if ($record.executableSha256 -eq (Get-FileHash $binary).Hash -and
        $record.patchSha256 -eq (Get-FileHash (Join-Path $source 'patch-telemetry.py')).Hash -and
        $record.buildScriptSha256 -eq (Get-FileHash (Join-Path $PSScriptRoot 'decoder/build.sh')).Hash -and
        $record.source.sha256 -eq $lock.sha256 -and $record.bridgeAbi -eq 1 -and
        $record.bridgeSha256 -eq (Get-FileHash $bridge).Hash -and
        $record.bridgeSourceSha256 -eq (Get-FileHash (Join-Path $source 'media-bridge.c')).Hash) { return }
}
New-Item -ItemType Directory -Force $output | Out-Null
docker build -t starfin-checkpoint-decoder:1 (Join-Path $PSScriptRoot 'decoder')
if ($LASTEXITCODE -ne 0) { throw 'Decoder build image failed.' }
docker run --rm --mount "type=bind,source=$repo,target=/repo,readonly" --mount "type=bind,source=$output,target=/out" starfin-checkpoint-decoder:1 bash /repo/scripts/decoder/build.sh $Runtime
if ($LASTEXITCODE -ne 0) { throw 'Checkpoint decoder build failed.' }
