// Historical timeline comparison harness; not compiled into the native host.
using System.Globalization;
using Starfin.Dvd;

/// <summary>Shared DVD decode, composition and HLS options; transports compose these explicitly.</summary>
static class LegacyTimelineArguments
{
    internal static List<string> Global(bool timeline = false) =>
        ["-hide_banner", "-loglevel", timeline ? "info" : "warning", "-nostdin", "-y", "-nostats"];

    internal static IEnumerable<string> Input(DvdSubpicture? subtitles, bool pace, double rate = 1, double catchup = 1)
    {
        // Sparse subtitle streams can defeat FFmpeg readrate throttling. Production
        // title streams use the completed-HLS buffer controller instead.
        if (pace)
            foreach (var value in new[] { "-readrate", rate.ToString(CultureInfo.InvariantCulture), "-readrate_initial_burst", "8", "-readrate_catchup", catchup.ToString(CultureInfo.InvariantCulture) }) yield return value;
        if (subtitles is not null)
            foreach (var value in new[] { "-palette", subtitles.Palette, "-forced_subs_only", subtitles.ForcedOnly ? "1" : "0" }) yield return value;
        foreach (var value in new[] { "-f", "mpeg", "-i", "pipe:0" }) yield return value;
    }

    internal static string VideoGraph(DvdSubpicture? subtitles, string suffix, string label, bool timeline)
        => (timeline ? DvdTitleTimeline.Probe : "") + (timeline ? "[timelineVideo]" : "[0:v:0]")
            + "bwdif=mode=send_frame[dvdBase];[dvdBase]"
            // Blend authored bitmaps before scaling/effects; never retain an expired subtitle.
            + (subtitles is null ? "null" : $"[0:i:0x{0x20 + subtitles.Stream:x}]overlay=eof_action=pass:repeatlast=0")
            + suffix + $"[{label}]";

    internal static string? AudioMap(int audio, int format)
    {
        if (audio < 0 || format == 65535) return null;
        int id = format switch { 0 => 0x80, 2 or 3 => 0xc0, 4 => 0xa0, 6 => 0x88, _ => throw new IOException("Selected DVD audio format is not supported.") };
        // Physical PES identity preserves commentary selection regardless of discovery
        // order. Optional mapping permits short authored cells without that audio.
        return $"0:i:0x{id + audio:x}?";
    }

    internal static IEnumerable<string> EncodeHls(DvdEncodingPlan encoding) =>
    [
        .. encoding.VideoArguments(true), "-maxrate", "8000k", "-bufsize", "16000k",
        "-fps_mode", "passthrough", "-g", "60", "-keyint_min", "1", "-force_key_frames", "expr:gte(t,n_forced*2)",
        "-bf", "0", "-sc_threshold", "0", "-flags", "+cgop", "-c:a", "aac", "-ac", "2", "-b:a", "192k", "-ar", "48000",
        "-f", "hls", "-hls_time", "2", "-hls_list_size", "90", "-hls_delete_threshold", "30", "-hls_start_number_source", "generic",
        "-start_number", "0", "-hls_segment_type", "mpegts", "-hls_flags", "independent_segments+temp_file+delete_segments",
        "-hls_segment_filename", "segment-%d.ts", "index.m3u8"
    ];

    internal static List<string> Playback(int audio, int format, DvdSubpicture? subtitles, DvdEncodingPlan encoding, bool pace, bool timeline)
    {
        var args = Global(timeline);
        args.AddRange(encoding.DeviceArguments);
        args.AddRange(Input(subtitles, pace));
        args.AddRange(["-map", "[dvdVideo]"]);
        if (AudioMap(audio, format) is string selected) args.AddRange(["-map", selected]); else args.Add("-an");
        args.AddRange(["-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1", "-filter_complex",
            VideoGraph(subtitles, encoding.FilterSuffix, "dvdVideo", timeline)]);
        args.AddRange(EncodeHls(encoding));
        return args;
    }
}
