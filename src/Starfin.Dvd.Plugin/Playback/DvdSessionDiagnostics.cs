using System.Text.Json;

namespace Starfin.Dvd.Plugin.Playback;

public sealed partial class DvdSessionManager
{
    private void LogBufferDiagnostic(Session s, string line)
    {
        if (log.PlaybackDiagnosticsEnabled) log.Write("INFO", line, disc: Guid.Parse(s.Disc.DiscId), name: s.Disc.Name);
    }

    public void LogMediaRequest(Guid discId, Guid sessionId, Guid playbackId, string file, int status, int bytes, double elapsedMs, string? serverRequestId = null)
    {
        if (!log.PlaybackDiagnosticsEnabled) return;
        sessions.TryGetValue(sessionId, out var session);
        log.Write("INFO", "DVD playback diagnostic: " + JsonSerializer.Serialize(new
        {
            eventName = "hls-request", serverRequestId, sessionId, playbackId, file, status,
            preparedBytes = bytes, processingMs = elapsedMs,
            outcome = status == 200 ? "response-prepared" : "request-failed"
        }), disc: discId, name: session?.DiscId == discId.ToString("D") ? session.Disc?.Name : null);
    }

    private void Diagnostic(Session s, DvdSessionCommand command, string eventName, string outcome,
        JsonElement? checkpoint = null)
    {
        if (!log.PlaybackDiagnosticsEnabled) return;
        int? title = null; double? pgcSeconds = null;
        if (checkpoint is JsonElement value && value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("TitleNumber", out var t) && t.TryGetInt32(out int number)) title = number;
            if (value.TryGetProperty("PgcPositionSeconds", out var p) && p.TryGetDouble(out double seconds) && double.IsFinite(seconds)) pgcSeconds = seconds;
        }
        double? reported = command.PositionSeconds is double position && double.IsFinite(position) ? position : null;
        // Different clock origins (especially resumed streams): this is a raw comparison,
        // not a measured resume error or a correction to apply to a bookmark.
        double? rawDifference = reported - pgcSeconds;
        if (rawDifference is double difference && !double.IsFinite(difference)) rawDifference = null;
        log.Write("INFO", "DVD playback diagnostic: " + JsonSerializer.Serialize(new
        {
            eventName, outcome, sessionId = s.Id, playbackId = command.PlaybackId,
            requestId = command.RequestId, action = command.Action,
            reportedStreamPositionSeconds = reported,
            dvdTitle = title, savedProgramChainPositionSeconds = pgcSeconds,
            rawStreamMinusSavedPgcSeconds = rawDifference,
            titleTimelineStatus = s.TitleTimeline.status,
            titleTimelineReason = s.TitleTimeline.reasonCode,
            titleOffsetSeconds = s.TitleTimeline.mapping?.titleOffsetSeconds
        }), disc: Guid.Parse(s.DiscId), name: s.Disc?.Name);
    }
}
