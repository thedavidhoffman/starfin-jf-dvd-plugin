using Starfin.Dvd;
using System.Text.Json;

namespace Starfin.Dvd.Plugin.Playback;

public sealed partial class DvdSessionManager
{
    private sealed record TitleIdentity(Guid discId, int titleNumber);
    private sealed record TimelineMapping(string type, double titleOffsetSeconds)
    { public TimelineRange[]? ranges { get; init; } }
    private sealed record TimelineRange(double outputStartSeconds, double outputEndSeconds, double titleStartSeconds, double titleEndSeconds);
    private static readonly JsonSerializerOptions MeasuredRangeJson = new() { RespectRequiredConstructorParameters = true };
    private sealed record TitleTimeline(string status, string? reasonCode, TimelineMapping? mapping);
    private static TitleTimeline Unavailable(string reason) => new("unavailable", reason, null);

    private void InitializeTitleTimeline(Session s, JsonElement coordinates, AuthoredTitleTimeline.Analysis authored)
    {
        s.TitleIdentity = null; s.TitleTimeline = Unavailable("unknown-title");
        string detail = authored.Reason;
        try
        {
            if (coordinates.GetProperty("domain").GetInt32() != 2) return;
            int title = coordinates.GetProperty("title").GetInt32(), set = coordinates.GetProperty("titleSet").GetInt32();
            var disc = s.Disc.Manifest.GetProperty("disc");
            var matches = disc.GetProperty("titles").EnumerateArray().Where(t => t.GetProperty("number").GetInt32() == title).ToArray();
            if (title <= 0 || set <= 0 || matches.Length != 1 || matches[0].GetProperty("titleSet").GetInt32() != set) return;
            s.TitleIdentity = new(Guid.Parse(s.DiscId), title);
            s.TitleTimeline = Unavailable(authored.Timeline is null ? "nonlinear-title" : "origin-pending");
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { detail = "missing-or-malformed-authored-timing"; }
        finally
        {
            log.Write("INFO", $"DVD title timeline eligibility: playbackId={s.Playback}; title={s.TitleIdentity?.titleNumber}; status={s.TitleTimeline.status}; reason={s.TitleTimeline.reasonCode}; detail={detail}",
                disc: Guid.Parse(s.DiscId), name: s.Disc.Name);
        }
    }

    private bool ApplyTimelineEvent(Session s, JsonElement value)
    {
        if (!value.TryGetProperty("signal", out var signal) || signal.GetString() != "titleTimeline") return false;
        if (!value.TryGetProperty("generation", out var generation) || generation.GetInt64() != s.NativeGeneration ||
            !value.TryGetProperty("playbackId", out var id) || id.GetGuid() != s.Playback) return true;
        string? reason = value.TryGetProperty("reasonCode", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null;
        if (value.TryGetProperty("ranges", out var rangeData))
        {
            if (s.DurationSeconds is not double duration || s.TitleTimeline.reasonCode is not
                (null or "origin-pending" or "measurement-failed" or "invalid-ranges")) return true;
            var rangeTimeline = ReadMeasuredTimeline(rangeData, reason, duration);
            // Publication is display telemetry, not a new navigation/control state.
            // Advancing the command revision here races a user's filter selection.
            // Status includes fresh ranges even when the command revision is unchanged.
            if (JsonSerializer.Serialize(s.TitleTimeline) != JsonSerializer.Serialize(rangeTimeline))
            {
                if (s.TitleTimeline.status != rangeTimeline.status || s.TitleTimeline.reasonCode != rangeTimeline.reasonCode)
                    log.Write("INFO", $"DVD title timeline: playbackId={s.Playback}; status={rangeTimeline.status}; reason={rangeTimeline.reasonCode}; rangeCount={rangeTimeline.mapping?.ranges?.Length ?? 0}",
                        disc: Guid.Parse(s.DiscId), name: s.Disc.Name);
                s.TitleTimeline = rangeTimeline; s.Changed = DateTimeOffset.UtcNow;
            }
            return true;
        }
        // Compatibility with an older helper during an in-place upgrade.
        if (s.TitleTimeline.reasonCode is not (null or "origin-pending")) return true;
        double? offset = value.TryGetProperty("titleOffsetSeconds", out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out double seconds) ? seconds : null;
        TitleTimeline next = offset is double n && double.IsFinite(n) && n >= 0 && n < s.DurationSeconds && reason is null
            ? new("available", null, new("linear", n)) : Unavailable(reason is "origin-pending" or "timestamp-discontinuity" ? reason : "origin-unverified");
        if (s.TitleTimeline.mapping is { } previous && next.mapping is { } current && previous != current)
            next = Unavailable("timestamp-discontinuity");
        if (s.TitleTimeline == next) return true;
        s.TitleTimeline = next; s.Changed = DateTimeOffset.UtcNow;
        log.Write("INFO", $"DVD title timeline: playbackId={s.Playback}; status={next.status}; reason={next.reasonCode}; titleOffsetSeconds={next.mapping?.titleOffsetSeconds}",
            disc: Guid.Parse(s.DiscId), name: s.Disc.Name);
        return true;
    }

    private static TitleTimeline ReadMeasuredTimeline(JsonElement rangeData, string? reason, double duration)
    {
        if (reason is not (null or "origin-pending")) return Unavailable("measurement-failed");
        if (rangeData.ValueKind != JsonValueKind.Array) return Unavailable("invalid-ranges");
        int count = rangeData.GetArrayLength();
        if (count == 0) return Unavailable("origin-pending");
        if (count > 4096 || reason is not null) return Unavailable("invalid-ranges");
        try
        {
            var ranges = rangeData.Deserialize<TimelineRange[]>(MeasuredRangeJson)!;
            double previousEnd = 0;
            foreach (var range in ranges)
            {
                if (range is null || !double.IsFinite(range.outputStartSeconds) || !double.IsFinite(range.outputEndSeconds) ||
                    !double.IsFinite(range.titleStartSeconds) || !double.IsFinite(range.titleEndSeconds) ||
                    range.outputStartSeconds < previousEnd || range.outputEndSeconds <= range.outputStartSeconds ||
                    range.titleStartSeconds < 0 || range.titleEndSeconds < range.titleStartSeconds || range.titleEndSeconds > duration + .05)
                    return Unavailable("invalid-ranges");
                previousEnd = range.outputEndSeconds;
            }
            return new("available", null, new("piecewise", 0) { ranges = ranges });
        }
        catch (JsonException) { return Unavailable("invalid-ranges"); }
    }
}
