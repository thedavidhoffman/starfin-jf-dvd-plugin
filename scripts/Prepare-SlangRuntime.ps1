param([ValidateSet('win-x64','linux-x64')][string]$Runtime = 'win-x64')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$lockName = if ($Runtime -eq 'linux-x64') { 'linux.lock.json' } else { 'windows.lock.json' }
$lock = Get-Content (Join-Path $repo ('tools/slangfx/' + $lockName)) -Raw | ConvertFrom-Json
$runtimeDirectory = Join-Path $repo ('tools/slangfx/' + $Runtime)
$valid = $true
foreach ($file in $lock.files.PSObject.Properties) {
    $path = Join-Path $runtimeDirectory $file.Name
    if (!(Test-Path -LiteralPath $path) -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $file.Value) { $valid = $false }
}
if ($valid) { return }
$cache = Join-Path $repo 'artifacts/slangfx-runtime'
New-Item -ItemType Directory -Force $cache, $runtimeDirectory | Out-Null
$archiveName = if ($Runtime -eq 'linux-x64') { 'slangfx-linux.tar.gz' } else { 'slangfx-windows.zip' }
$archive = Join-Path $cache $archiveName
if (!(Test-Path -LiteralPath $archive)) { Invoke-WebRequest $lock.url -OutFile $archive -UseBasicParsing }
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $lock.archiveSha256) { throw 'Slang runtime archive hash mismatch.' }
$expanded = Join-Path $cache ('package-' + [Guid]::NewGuid().ToString('N'))
if ($Runtime -eq 'linux-x64') {
    New-Item -ItemType Directory -Force $expanded | Out-Null
    tar -xf $archive -C $expanded
    if ($LASTEXITCODE -ne 0) { throw 'Linux Slang extraction failed.' }
} else { Expand-Archive -LiteralPath $archive -DestinationPath $expanded }
foreach ($file in $lock.files.PSObject.Properties) {
    $candidates = @(Get-ChildItem -LiteralPath $expanded -Recurse -File | Where-Object { $_.Name -eq $file.Name -and (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash -eq $file.Value })
    if ($candidates.Count -ne 1) { throw "Cannot identify verified Slang runtime file: $($file.Name)" }
    Copy-Item -LiteralPath $candidates[0].FullName -Destination (Join-Path $runtimeDirectory $file.Name)
}
