using Starfin.Dvd.Plugin.Library;
namespace Starfin.Dvd.Plugin.Playback;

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
    private DvdDisc Disc(string discId) => provider.Find(discId)
        ?? throw new PlaybackException(404, "unknown-disc", "Unknown DVD.");
    public string FfmpegPath => settings.FfmpegPath;
    public bool IsAvailable(string discId) => IsAvailable(provider.Find(discId));
    public bool IsAvailable(DvdDisc? disc)
    {
        if (disc is null) return false;
        try { RequireAvailable(disc); return true; }
        catch (Exception e) when (e is PlaybackException or IOException or UnauthorizedAccessException) { return false; }
    }

    public (string IsoPath, string FfmpegPath) RequireAvailable(string discId)
        => RequireAvailable(Disc(discId));

    public (string IsoPath, string FfmpegPath) RequireAvailable(DvdDisc definition)
    {
        string isoPath = definition.SourcePath, ffmpegPath = FfmpegPath;
        if (!definition.SourceCurrent) throw new PlaybackException(409, "source-changed", "Scan this DVD again before playback.");
        if (!File.Exists(isoPath) || !File.Exists(ffmpegPath)) throw new PlaybackException(503, "source-unavailable", "DVD playback is not ready. Check the ISO location and bundled FFmpeg installation.");
        // Only scanned server paths are used. Size/time checks detect changed sources.
        var expected = definition.Manifest.GetProperty("disc").GetProperty("sourceBytes").GetInt64();
        if (new FileInfo(isoPath).Length != expected)
            throw new PlaybackException(409, "source-changed", "The ISO size differs from the scanned DVD.");
        if (definition.SourceModifiedUtc is DateTime modified && new FileInfo(isoPath).LastWriteTimeUtc != modified)
            throw new PlaybackException(409, "source-changed", "The ISO changed since scanning. Scan it again before playback.");
        return (isoPath, ffmpegPath);
    }

}
