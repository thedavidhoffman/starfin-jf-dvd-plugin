namespace Starfin.Dvd.Plugin;

/// <summary>DVD reader selection supplied by capability discovery.</summary>
public sealed class DvdPlaybackSettings
{
    private string _ffmpegPath = string.Empty;
    internal Func<string>? FfmpegProvider { get; init; }
    public string FfmpegPath { get => FfmpegProvider?.Invoke() ?? _ffmpegPath; init => _ffmpegPath = value; }
}

public sealed class PlaybackException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public sealed class DvdPlaybackSource(IDvdDiscProvider provider, DvdPlaybackSettings settings)
{
    public string IsoPath(string discId) => Disc(discId).SourcePath;
    public string Route(string discId) => Disc(discId).Route;
    private DvdDisc Disc(string discId) => provider.Find(discId)
        ?? throw new PlaybackException(404, "unknown-disc", "Unknown DVD.");
    public string FfmpegPath => settings.FfmpegPath;
    public bool IsAvailable(string discId)
    {
        try { RequireAvailable(discId); return true; }
        catch (Exception e) when (e is PlaybackException or IOException or UnauthorizedAccessException) { return false; }
    }

    public (string IsoPath, string FfmpegPath) RequireAvailable(string discId)
    {
        // Capture paths once: saving settings must not switch inputs midway through a start.
        string isoPath = IsoPath(discId), ffmpegPath = FfmpegPath;
        var definition = Disc(discId);
        if (!definition.SourceCurrent) throw new PlaybackException(409, "source-changed", "Scan this DVD again before playback.");
        if (!File.Exists(isoPath) || !File.Exists(ffmpegPath)) throw new PlaybackException(503, "source-unavailable", "DVD playback is not ready. Check DVD locations and reader status in the Starfin DVD settings page.");
        // Only scanned server paths are used. Size/time checks detect changed sources.
        var expected = Disc(discId).Manifest.GetProperty("disc").GetProperty("sourceBytes").GetInt64();
        if (new FileInfo(isoPath).Length != expected)
            throw new PlaybackException(409, "source-changed", "The ISO size differs from the scanned DVD.");
        if (definition.SourceModifiedUtc is DateTime modified && new FileInfo(isoPath).LastWriteTimeUtc != modified)
            throw new PlaybackException(409, "source-changed", "The ISO changed since scanning. Scan it again before playback.");
        return (isoPath, ffmpegPath);
    }

}
