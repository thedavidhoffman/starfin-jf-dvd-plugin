param(
    [Parameter(Mandatory=$true)][string]$IsoPath,
    [Parameter(Mandatory=$true)][string]$ManifestPath,
    [Parameter(Mandatory=$true)][string]$FfprobePath
)
$ErrorActionPreference = 'Stop'
$disc = Get-Content -LiteralPath $ManifestPath -Raw | ConvertFrom-Json
$checks = @()
foreach ($title in $disc.titles | Where-Object { $_.linearDurationSeconds -gt 3 }) {
    $raw = & $FfprobePath -v error -f dvdvideo -trim 0 -title $title.number -i $IsoPath -show_chapters -show_streams -show_format -of json
    if ($LASTEXITCODE -ne 0) { throw "FFprobe failed for title $($title.number)" }
    $probe = ($raw -join "`n") | ConvertFrom-Json
    $durationDelta = [Math]::Abs([double]$probe.format.duration - [double]$title.linearDurationSeconds)
    $durationStatus = if ($durationDelta -gt 0.1) { 'Investigate: IFO and FFprobe metadata differ' } else { 'Match within 100ms' }
    $reportedChapters = @($probe.chapters).Count
    # FFmpeg omits the chapter list for a title with just one chapter.
    $effectiveChapters = if ($reportedChapters -eq 0) { 1 } else { $reportedChapters }
    if ($effectiveChapters -ne @($title.chapters).Count) { throw "Chapter count mismatch for title $($title.number)" }
    $maxChapterDelta = 0.0
    for ($i=0; $i -lt $reportedChapters; $i++) {
        if ($null -eq $title.chapters[$i].startSecondsInPgc) { continue }
        $delta = [Math]::Abs([double]$probe.chapters[$i].start_time - [double]$title.chapters[$i].startSecondsInPgc)
        $maxChapterDelta = [Math]::Max($maxChapterDelta, $delta)
    }
    if ($maxChapterDelta -gt 0.1) { throw "Chapter timing mismatch for title $($title.number): $maxChapterDelta" }
    $set = $disc.titleSets | Where-Object { $_.number -eq $title.titleSet }
    $audio = @($probe.streams | Where-Object { $_.codec_type -eq 'audio' })
    $subtitles = @($probe.streams | Where-Object { $_.codec_type -eq 'subtitle' })
    $pgc = $set.programChains | Where-Object { $_.number -eq $title.pgcs[0] }
    if ($audio.Count -ne @($pgc.audioMappings).Count -or $subtitles.Count -ne @($pgc.subtitleMappings).Count) {
        throw "Stream count mismatch for title $($title.number)"
    }
    $checks += [pscustomobject]@{ Title=$title.number; DurationDeltaSeconds=$durationDelta; Chapters=$effectiveChapters;
        MaxChapterDeltaSeconds=$maxChapterDelta; Audio=$audio.Count; Subtitles=$subtitles.Count; DurationStatus=$durationStatus }
}
$checks | Format-Table
$checks | ConvertTo-Json | Set-Content -LiteralPath (Join-Path (Split-Path -Parent $ManifestPath) 'ffprobe-validation.json') -Encoding UTF8
Write-Output "Compared $($checks.Count) nontrivial titles. Chapter counts, starts, and stream counts passed; duration differences are recorded explicitly. This is a metadata comparison, not exact playback timing validation."
