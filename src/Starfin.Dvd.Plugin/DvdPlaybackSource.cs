using System.Globalization;
using System.Text.Json;
using Starfin.Dvd.Plugin.Configuration;

namespace Starfin.Dvd.Plugin;

/// <summary>Machine-specific POC settings; never accepted from an HTTP request.</summary>
public sealed class DvdPlaybackSettings
{
    public string IsoDirectory { get; init; } = Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!;
    public IReadOnlyDictionary<string, string> IsoPaths { get; init; } = new Dictionary<string, string>();
    private string _ffmpegPath = DvdFfmpegDiscovery.LegacyPocPath;
    // Explicit settings remain usable by the existing standalone verification harness.
    // Production registration supplies live configuration and capability discovery below.
    internal Func<PluginConfiguration>? ConfigurationProvider { get; init; }
    internal Func<string>? FfmpegProvider { get; init; }
    public string FfmpegPath { get => FfmpegProvider?.Invoke() ?? _ffmpegPath; init => _ffmpegPath = value; }

    public string ResolveIsoPath(string discId, string fileName)
    {
        if (IsoPaths.TryGetValue(discId, out string? path)) return path;
        var config = ConfigurationProvider?.Invoke();
        string? configuredPath = config?.DiscPath(discId);
        if (!string.IsNullOrWhiteSpace(configuredPath)) return configuredPath;
        string? directory = config?.IsoDirectory?.Trim();
        return Path.Combine(string.IsNullOrWhiteSpace(directory) ? IsoDirectory : directory, fileName);
    }
}

public sealed record PlaybackSelection(string DiscId, int TitleNumber, int ChapterNumber, int? AudioTrackNumber, int? AudioStreamId);

public sealed class StartDvdPlaybackRequest
{
    public Guid RequestId { get; set; }
    public int TitleNumber { get; set; }
    public int ChapterNumber { get; set; } = 1;
    public int? AudioTrackNumber { get; set; } = 1;
    public bool RequestedSubtitlesEnabled { get; set; }
    public bool RequestedInfoTextEnabled { get; set; }
    public int? SubtitleTrackNumber { get; set; }
}

public sealed class PlaybackException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public sealed class DvdPlaybackSource(IDvdDiscProvider provider, DvdPlaybackSettings settings)
{
    public string IsoPath(string discId) => Disc(discId).SourcePath ?? settings.ResolveIsoPath(discId, Disc(discId).IsoFileName);
    public string Route(string discId) => Disc(discId).Route;
    private DemoDisc Disc(string discId) => provider.Find(discId)
        ?? throw new PlaybackException(404, "unknown-disc", "Unknown DVD.");
    public string FfmpegPath => settings.FfmpegPath;
    public bool IsAvailable(string discId)
    {
        try { RequireAvailable(discId); return Disc(discId).PlayableTitles.Count > 0; }
        catch (Exception e) when (e is PlaybackException or IOException or UnauthorizedAccessException) { return false; }
    }

    public (string IsoPath, string FfmpegPath) RequireAvailable(string discId)
    {
        // Capture paths once: saving settings must not switch inputs midway through a start.
        string isoPath = IsoPath(discId), ffmpegPath = FfmpegPath;
        var definition = Disc(discId);
        if (!definition.SourceCurrent) throw new PlaybackException(409, "source-changed", "Scan this DVD again before playback.");
        if (!File.Exists(isoPath) || !File.Exists(ffmpegPath)) throw new PlaybackException(503, "source-unavailable", "DVD playback is not ready. Check DVD locations and reader status in the Starfin DVD settings page.");
        // This POC trusts the administrator-supplied fixture, not arbitrary client paths.
        // Size is a sanity check, not a content hash or an arbitrary-disc identity check.
        var expected = Disc(discId).Manifest.GetProperty("disc").GetProperty("sourceBytes").GetInt64();
        if (new FileInfo(isoPath).Length != expected)
            throw new PlaybackException(409, "wrong-fixture", "The ISO size differs from the selected DVD fixture.");
        if (definition.SourceModifiedUtc is DateTime modified && new FileInfo(isoPath).LastWriteTimeUtc != modified)
            throw new PlaybackException(409, "source-changed", "The ISO changed since scanning. Scan it again before playback.");
        return (isoPath, ffmpegPath);
    }

    public PlaybackSelection Resolve(string discId, StartDvdPlaybackRequest request)
    {
        if (request.RequestId == Guid.Empty)
            throw new PlaybackException(400, "request-id-required", "Supply a new UUID requestId for each selection; reuse it only for retries.");
        if (request.RequestedSubtitlesEnabled || request.RequestedInfoTextEnabled || request.SubtitleTrackNumber is not null)
            throw new PlaybackException(422, "subtitles-not-supported", "Subtitles and Info Text playback are not implemented. Turn them off before playing.");
        var disc = Disc(discId).Manifest.GetProperty("disc");
        var title = disc.GetProperty("titles").EnumerateArray().FirstOrDefault(t => t.GetProperty("number").GetInt32() == request.TitleNumber);
        if (title.ValueKind == JsonValueKind.Undefined || !Disc(discId).PlayableTitles.Contains(request.TitleNumber))
            throw new PlaybackException(400, "invalid-title", "Select a reviewed playable title for this disc.");
        var chapter = title.GetProperty("chapters").EnumerateArray().FirstOrDefault(c => c.GetProperty("number").GetInt32() == request.ChapterNumber);
        if (chapter.ValueKind == JsonValueKind.Undefined)
            throw new PlaybackException(400, "invalid-chapter", "The chapter does not belong to this title.");
        var set = disc.GetProperty("titleSets").EnumerateArray().Single(s => s.GetProperty("number").GetInt32() == title.GetProperty("titleSet").GetInt32());
        var pgc = set.GetProperty("programChains").EnumerateArray().Single(p => p.GetProperty("number").GetInt32() == chapter.GetProperty("pgc").GetInt32());
        var mappings = pgc.GetProperty("audioMappings").EnumerateArray().ToArray();
        if (mappings.Length == 0)
        {
            if (request.AudioTrackNumber is not null)
                throw new PlaybackException(400, "invalid-audio", "This title has no audio track; specify null.");
            return new(discId, request.TitleNumber, request.ChapterNumber, null, null);
        }
        var mapping = mappings.FirstOrDefault(m => m.GetProperty("trackNumber").GetInt32() == request.AudioTrackNumber);
        if (mapping.ValueKind == JsonValueKind.Undefined)
            throw new PlaybackException(400, "invalid-audio", "The selected audio track is not available for this title/chapter.");
        var audio = set.GetProperty("audio").EnumerateArray().Single(a => a.GetProperty("number").GetInt32() == request.AudioTrackNumber);
        if (audio.GetProperty("codec").GetString() != "AC-3")
            throw new PlaybackException(422, "unsupported-audio", "This fixture playback implementation expects DVD AC-3 audio.");
        int control = int.Parse(mapping.GetProperty("control").GetString()!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        // DVD logical track -> physical AC-3 substream. Do not assume audio ordinal == track - 1.
        int streamId = 0x80 + ((control & 0x7f00) >> 8);
        return new(discId, request.TitleNumber, request.ChapterNumber, request.AudioTrackNumber, streamId);
    }

    public IReadOnlyList<string> CreateArguments(PlaybackSelection selection, string? isoPath = null)
    {
        List<string> args = ["-hide_banner", "-loglevel", "warning", "-nostdin", "-y",
            "-readrate", "1", "-readrate_initial_burst", "8", "-readrate_catchup", "1",
            "-f", "dvdvideo", "-trim", "0", "-preindex", "0",
            "-title", selection.TitleNumber.ToString(CultureInfo.InvariantCulture),
            "-chapter_start", selection.ChapterNumber.ToString(CultureInfo.InvariantCulture),
            "-i", isoPath ?? IsoPath(selection.DiscId), "-map", "0:v:0"];
        if (selection.AudioStreamId is int audioId)
            args.AddRange(["-map", $"0:i:0x{audioId:x}"]);
        else args.Add("-an");
        args.AddRange(["-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-vf", "bwdif=mode=send_frame",
            "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-pix_fmt", "yuv420p",
            "-maxrate", "8000k", "-bufsize", "16000k", "-fps_mode", "passthrough", "-g", "60", "-keyint_min", "1",
            "-force_key_frames", "expr:gte(t,n_forced*2)",
            "-bf", "0", "-sc_threshold", "0", "-flags", "+cgop",
            "-c:a", "aac", "-ac", "2", "-b:a", "192k", "-ar", "48000",
            "-f", "hls", "-hls_time", "2", "-hls_playlist_type", "event", "-hls_list_size", "0",
            "-hls_start_number_source", "generic", "-start_number", "0", "-hls_segment_type", "mpegts",
            "-hls_flags", "independent_segments+temp_file", "-hls_segment_filename", "segment-%d.ts", "index.m3u8"]);
        return args;
    }
}
