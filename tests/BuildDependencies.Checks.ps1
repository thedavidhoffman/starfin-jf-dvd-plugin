$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $repo 'scripts/DependencyDownloads.ps1')
$root = Join-Path ([IO.Path]::GetTempPath()) ('starfin-dependency-check-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $root | Out-Null
try {
    $source = Join-Path $root 'source.bin'
    [IO.File]::WriteAllText($source, 'verified dependency fixture')
    $hash = (Get-FileHash $source -Algorithm SHA256).Hash
    $script:downloads = 0
    $script:concurrentDestination = $null
    function Invoke-WebRequest($Uri, $OutFile, [switch]$UseBasicParsing, $TimeoutSec) {
        $script:downloads++
        Copy-Item -LiteralPath $Uri -Destination $OutFile
        if ($script:concurrentDestination) { Copy-Item -LiteralPath $Uri -Destination $script:concurrentDestination }
    }
    $cached = Join-Path $root 'downloads/dependency.bin'
    Get-VerifiedDependency $source $hash $cached
    if ($script:downloads -ne 1 -or (Get-FileHash $cached).Hash -ne $hash) { throw 'Missing archive was not restored and verified.' }
    Get-VerifiedDependency $source $hash $cached
    if ($script:downloads -ne 1) { throw 'Valid cache was downloaded again.' }
    [IO.File]::WriteAllText($cached, 'corrupt')
    $rejected = $false
    try { Get-VerifiedDependency $source $hash $cached } catch { $rejected = $_.Exception.Message -like 'Dependency checksum mismatch:*' }
    if (-not $rejected) { throw 'Corrupt cache was accepted.' }
    $bad = Join-Path $root 'downloads/bad.bin'
    $rejected = $false
    try { Get-VerifiedDependency $source ('0' * 64) $bad } catch { $rejected = $_.Exception.Message -like 'Downloaded dependency checksum mismatch:*' }
    if (-not $rejected -or (Test-Path $bad) -or (Get-ChildItem (Split-Path $bad) -Filter '*.part')) { throw 'Bad download was accepted or left partial files.' }
    $script:concurrentDestination = Join-Path $root 'downloads/concurrent.bin'
    Get-VerifiedDependency $source $hash $script:concurrentDestination
    if ((Get-FileHash $script:concurrentDestination).Hash -ne $hash) { throw 'Concurrent restore did not preserve verified archive.' }
    Write-Output 'PASS dependency acquisition: missing, cached, corrupt cache, corrupt download, concurrent restore'
} finally {
    $resolved = (Resolve-Path -LiteralPath $root).ProviderPath
    if ((Split-Path $resolved -Parent) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and (Split-Path $resolved -Leaf) -like 'starfin-dependency-check-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
