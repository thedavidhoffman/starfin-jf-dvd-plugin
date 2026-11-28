# Shared verified acquisition. A failed download never becomes a cached archive.
function Get-VerifiedDependency([string]$Url, [string]$Sha256, [string]$Destination) {
    if (Test-Path -LiteralPath $Destination) {
        if ((Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -ne $Sha256) {
            throw "Dependency checksum mismatch: $Destination. Remove this archive and retry."
        }
        return
    }
    New-Item -ItemType Directory -Force (Split-Path $Destination -Parent) | Out-Null
    $ProgressPreference = 'SilentlyContinue'
    Write-Host "Downloading verified dependency: $Url"
    $partial = $Destination + '.' + [Guid]::NewGuid().ToString('N') + '.part'
    try {
        Invoke-WebRequest -Uri $Url -OutFile $partial -UseBasicParsing -TimeoutSec 180
        if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ne $Sha256) {
            throw "Downloaded dependency checksum mismatch: $Url"
        }
        try { Move-Item -LiteralPath $partial -Destination $Destination -ErrorAction Stop }
        catch {
            # Another preparation may have completed the same pinned download.
            if (-not (Test-Path -LiteralPath $Destination) -or (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -ne $Sha256) { throw }
        }
    } finally {
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
    }
}
