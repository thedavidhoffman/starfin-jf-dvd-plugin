param(
    [Parameter(Mandatory=$true)][string]$Iso,
    [Parameter(Mandatory=$true)][string]$Manifest
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$output = Join-Path $repo 'artifacts/libdvdnav-experiment'
$harness = Join-Path $PSScriptRoot 'bin/Release/net10.0/Libdvdnav.Experiment.dll'
$common = @($harness, (Join-Path $output 'native'), $Iso, $Manifest)
$cases = @(
    @{Name='results'; Options=@()},
    @{Name='continuations'; Options=@('--through-content','1','2','3')},
    @{Name='root-continuations'; Options=@('--through-content','--root-after-content','1','2','3')},
    @{Name='deeper'; Options=@('--through-content','--root-after-content','1,1','2,1','3,1','1,2','2,2','3,2')}
)
foreach ($case in $cases) {
    $arguments = $common + (Join-Path $output $case.Name) + $case.Options
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "Harness failed: $($case.Name)" }
}
