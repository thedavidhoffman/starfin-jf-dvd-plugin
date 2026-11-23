using System.Text.Json;

namespace Starfin.Dvd.Plugin;

public sealed partial class DvdSessionManager
{
    private sealed record TitleIdentity(Guid discId, int titleNumber);
    private sealed record TimelineMapping(string type, double titleOffsetSeconds);
    private sealed record TitleTimeline(string status, string? reasonCode, TimelineMapping? mapping);
    private static TitleTimeline Unavailable(string reason) => new("unavailable", reason, null);

    private void InitializeTitleTimeline(Session s, JsonElement coordinates)
    {
        s.TitleIdentity = null; s.TitleTimeline = Unavailable("unknown-title");
        string detail = "authored-structure";
        try
        {
            if (coordinates.GetProperty("domain").GetInt32() != 2) return;
            int title = coordinates.GetProperty("title").GetInt32(), set = coordinates.GetProperty("titleSet").GetInt32();
            var disc = s.Disc.Manifest.GetProperty("disc");
            var matches = disc.GetProperty("titles").EnumerateArray().Where(t => t.GetProperty("number").GetInt32() == title).ToArray();
            if (title <= 0 || set <= 0 || matches.Length != 1 || matches[0].GetProperty("titleSet").GetInt32() != set) return;
            s.TitleIdentity = new(Guid.Parse(s.DiscId), title);
            s.TitleTimeline = Unavailable("duration-unavailable");
            if (s.DurationSeconds is null) return;
            s.TitleTimeline = Unavailable("nonlinear-title");
            var authored = matches[0];
            if (authored.GetProperty("angles").GetInt32() != 1) return;
            int pgcNumber = coordinates.GetProperty("pgc").GetInt32();
            var titleSets = disc.GetProperty("titleSets").EnumerateArray().Where(t => t.GetProperty("number").GetInt32() == set).ToArray();
            if (titleSets.Length != 1) return;
            var chains = titleSets[0].GetProperty("programChains").EnumerateArray().Where(p => p.GetProperty("number").GetInt32() == pgcNumber).ToArray();
            if (chains.Length != 1) return;
            var chain = chains[0];
            if (chain.GetProperty("playbackMode").GetInt32() != 0 || chain.GetProperty("stillSeconds").GetInt32() != 0) return;
            var cells = chain.GetProperty("cells").EnumerateArray().ToArray();
            if (cells.Length == 0 || cells.Any(c => c.GetProperty("blockType").GetInt32() != 0 ||
                c.GetProperty("stillSeconds").GetInt32() != 0 ||
                c.GetProperty("lastSector").GetUInt32() < c.GetProperty("firstSector").GetUInt32() ||
                !c.GetProperty("seconds").TryGetDouble(out double seconds) || !double.IsFinite(seconds) || seconds <= 0)) return;
            bool DistinctTitle(int destination)
            {
                var targets = disc.GetProperty("titles").EnumerateArray().Where(t =>
                    t.GetProperty("titleSet").GetInt32() == set &&
                    t.TryGetProperty("titleWithinSet", out var within) && within.GetInt32() == destination).ToArray();
                if (targets.Length != 1 || targets[0].GetProperty("number").GetInt32() == title) return false;
                var pgcs = targets[0].GetProperty("pgcs");
                return pgcs.GetArrayLength() == 1 && pgcs[0].GetInt32() != pgcNumber &&
                    titleSets[0].GetProperty("programChains").EnumerateArray().Count(p => p.GetProperty("number").GetInt32() == pgcs[0].GetInt32()) == 1;
            }
            if (!DvdTimelineCommands.Supported(chain, cells, out detail, DistinctTitle)) return;
            var programs = chain.GetProperty("programStartCells").EnumerateArray().Select(c => c.GetInt32()).ToArray();
            if (programs.Length == 0 || programs[0] != 1 || programs.Any(c => c < 1 || c > cells.Length) ||
                !programs.SequenceEqual(programs.Distinct().Order())) return;
            var chapters = authored.GetProperty("chapters").EnumerateArray().ToArray();
            if (chapters.Length == 0 || chapters[0].GetProperty("startCell").GetInt32() != 1 ||
                chapters.Any(c => c.GetProperty("pgc").GetInt32() != pgcNumber ||
                    !c.GetProperty("startSecondsInPgc").TryGetDouble(out double seconds) || !double.IsFinite(seconds) || seconds < 0)) return;
            s.TitleTimeline = Unavailable("origin-pending");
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
        if (s.TitleTimeline.reasonCode is not (null or "origin-pending")) return true;
        double? offset = value.TryGetProperty("titleOffsetSeconds", out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out double seconds) ? seconds : null;
        string? reason = value.TryGetProperty("reasonCode", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null;
        TitleTimeline next = offset is double n && double.IsFinite(n) && n >= 0 && n < s.DurationSeconds && reason is null
            ? new("available", null, new("linear", n)) : Unavailable(reason is "origin-pending" or "timestamp-discontinuity" ? reason : "origin-unverified");
        if (s.TitleTimeline.mapping is { } previous && next.mapping is { } current && previous != current)
            next = Unavailable("timestamp-discontinuity");
        if (s.TitleTimeline == next) return true;
        s.TitleTimeline = next; s.Revision++; s.Changed = DateTimeOffset.UtcNow;
        log.Write("INFO", $"DVD title timeline: playbackId={s.Playback}; status={next.status}; reason={next.reasonCode}; titleOffsetSeconds={next.mapping?.titleOffsetSeconds}",
            disc: Guid.Parse(s.DiscId), name: s.Disc.Name);
        return true;
    }
}
