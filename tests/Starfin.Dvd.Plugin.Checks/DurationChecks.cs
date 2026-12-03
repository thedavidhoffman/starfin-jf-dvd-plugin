using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Playback;
using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

static class DurationChecks
{
    private const string DurationManifest = """{"disc":{"titles":[{"number":2,"titleSet":1,"pgcs":[3],"linearDurationSeconds":6120}]}}""";
    private const string LinearManifest = """{"disc":{"titles":[{"number":2,"titleSet":1,"pgcs":[3],"linearDurationSeconds":6120,"angles":1,"chapters":[{"pgc":3,"startCell":1,"startSecondsInPgc":0}]}],"titleSets":[{"number":1,"programChains":[{"number":3,"playbackMode":0,"stillSeconds":0,"programStartCells":[1],"cells":[{"number":1,"blockMode":0,"seconds":6120,"blockType":0,"stillSeconds":0,"commandNumber":0,"firstSector":0,"lastSector":5000}]}]}]}}""";

    public static async Task Run(HttpClient client, IServiceProvider services)
    {
        // These scenarios retain the original session lifecycle and event order, including the generation change.
        using var fixture = new SessionFixture(client, services);
        await FullRuntimeIsAvailableBeforePlayback(fixture);
        await TimelineTracksVerifiedOriginsAndReplacementStreams(fixture);
        await MeasuredRangesRespectPlaybackIdentity(fixture);
        await MeasuredTimelineRecoversWithoutLosingRuntime(fixture);
        await TimelineUpdatesPreserveCommandRevision(fixture);
        await NonlinearTitlesRejectTimelineMappings(fixture);
        await EmbeddedDiscFixturesValidateAuthoredNavigation(fixture);
        await TerminalTitleExitUsesIndependentTimelines(fixture);
        await ForwardPostCommandBranchesPermitMeasuredTiming(fixture);
        await PostCommandRegisterMasksPermitMeasuredTiming(fixture);
        await TitleChangesAndMenusUpdateIdentity(fixture);
        await PlaybackStatesRetainFullRuntime(fixture);
        await UnknownCoordinatesLeaveDurationUnavailable(fixture);
        await MalformedManifestsLeaveDurationUnavailable(fixture);
        await GenerationChangesProtectActiveTiming(fixture);
        var initialMenu = await MenuEvaluationPublishesStableWaitingState(fixture);
        await ScheduledMenuContinuationHasStableIdentity(fixture, initialMenu);
        await StillScreensAndTerminalStatesClearTiming(fixture);
        Console.WriteLine($"Passed {fixture.Count} duration checks.");
    }

    private static async Task FullRuntimeIsAvailableBeforePlayback(SessionFixture fixture)
    {
        fixture.ApplyNativeState("preparingPlayback", fixture.Playback);
        await fixture.AssertDuration(6120, "Exact native title coordinates publish full runtime via HTTP");
    }

    private static async Task TimelineTracksVerifiedOriginsAndReplacementStreams(SessionFixture fixture)
    {
        fixture.SetManifest(LinearManifest);
        fixture.ApplyNativeState("preparingPlayback", fixture.Playback);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "origin-pending", "Await actual origin");
        var identity = (await fixture.ReadSnapshot()).GetProperty("playback").GetProperty("titleIdentity");
        fixture.Assert(identity.GetProperty("discId").GetGuid() == fixture.DiscId && identity.GetProperty("titleNumber").GetInt32() == 2, "Authored identity is disc plus global title");
        fixture.ReportTitleOrigin(fixture.Playback, 1028.4);
        var timelineView = await fixture.ReadTimeline();
        fixture.Assert(timelineView.GetProperty("status").GetString() == "available" && timelineView.GetProperty("reasonCode").ValueKind == JsonValueKind.Null && timelineView.GetProperty("mapping").GetProperty("titleOffsetSeconds").GetDouble() == 1028.4, "Verified mapping has explicit null reason and exact offset");
        fixture.ReportTitleOrigin(Guid.NewGuid(), 40);
        fixture.ReportTitleOrigin(fixture.Playback, 40, gen: 0);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("mapping").GetProperty("titleOffsetSeconds").GetDouble() == 1028.4, "Obsolete identity or generation cannot move timeline");
        fixture.ApplyNativeState("playing", fixture.Playback);
        fixture.ApplyNativeState("awaitingCompletion", fixture.Playback);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("status").GetString() == "available", "Completion keeps current mapping");
        // Once a unit loses its mapping, later timing signals must not resurrect it.
        fixture.ReportTitleOrigin(fixture.Playback, null, "timestamp-discontinuity");
        fixture.ReportTitleOrigin(fixture.Playback, 1028.4);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("mapping").ValueKind == JsonValueKind.Null, "Invalidation is explicit and terminal for unit");
        await fixture.AssertDuration(6120, "Invalidated mapping retains runtime");
        // The restored origin can rewind; it must replace the old stream offset rather than reuse it.
        Guid replacement = Guid.NewGuid();
        fixture.ApplyNativeState("preparingPlayback", replacement);
        fixture.ReportTitleOrigin(fixture.Playback, 999);
        fixture.ReportTitleOrigin(replacement, 1027.2);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("mapping").GetProperty("titleOffsetSeconds").GetDouble() == 1027.2, "Replacement uses restored origin including rewind");
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("playback").GetProperty("titleIdentity").GetRawText() == identity.GetRawText(), "Title identity survives replacement");
        fixture.ReportTitleOrigin(replacement, 1028);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "timestamp-discontinuity", "Offset cannot silently change in same unit");
    }

    private static async Task MeasuredRangesRespectPlaybackIdentity(SessionFixture fixture)
    {
        fixture.SetManifest(LinearManifest);
        Guid playback = Guid.NewGuid();
        fixture.ApplyNativeState("preparingPlayback", playback);
        var ranges = new[] { new { outputStartSeconds = 0d, outputEndSeconds = 2d, titleStartSeconds = 100d, titleEndSeconds = 102d } };
        fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback, ranges });
        var timeline = await fixture.ReadTimeline();
        fixture.Assert(timeline.GetProperty("mapping").GetProperty("type").GetString() == "piecewise", "Measured output publishes the version two contract");
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("capabilities").GetProperty("titleTimelineVersion").GetInt32() == 2, "Advertises timeline contract version");
        fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 0, playbackId = playback, ranges = Array.Empty<object>() });
        fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = Guid.NewGuid(), ranges = Array.Empty<object>() });
        fixture.Assert((await fixture.ReadTimeline()).GetRawText() == timeline.GetRawText(), "Stale identities cannot replace measured ranges");
        fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback, ranges = new[] { ranges[0], ranges[0] } });
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("mapping").ValueKind == JsonValueKind.Null, "Overlapping output ranges fail closed");
        fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback, ranges });
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("status").GetString() == "available", "New complete coverage can recover after a missing or malformed range snapshot");
        fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid());
        fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback, ranges });
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("mapping").ValueKind == JsonValueKind.Null, "Replacement never inherits prior output ranges");
    }

    private static async Task MeasuredTimelineRecoversWithoutLosingRuntime(SessionFixture fixture)
    {
        fixture.SetManifest(LinearManifest);
        var playback = Guid.NewGuid();
        fixture.ApplyNativeState("preparingPlayback", playback);
        fixture.ApplyNativeState("playing", playback);
        long revision = (await fixture.ReadSnapshot()).GetProperty("revision").GetInt64();
        var ranges = new[] { new { outputStartSeconds = 0, outputEndSeconds = 2, titleStartSeconds = 100, titleEndSeconds = 102 } };
        fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback, ranges });
        foreach (var (payload, nativeReason, expected) in new (object, string?, string)[]
        {
            (Array.Empty<object>(), "measurement-failed", "measurement-failed"),
            (new { unexpected = true }, null, "invalid-ranges"),
            (new[] { new { outputEndSeconds = 2 } }, null, "invalid-ranges"),
            (new[] { ranges[0], ranges[0] }, null, "invalid-ranges"),
            (Array.Empty<object>(), null, "origin-pending")
        })
        {
            fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback, ranges = payload, reasonCode = nativeReason });
            var unavailable = await fixture.ReadTimeline();
            fixture.Assert(unavailable.GetProperty("reasonCode").GetString() == expected && unavailable.GetProperty("mapping").ValueKind == JsonValueKind.Null,
                "Unavailable measurement drops the previous map and reports " + expected);
            await fixture.AssertDuration(6120, "Verified runtime survives " + expected);
            fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback, ranges });
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("status").GetString() == "available", "Later ranges recover from " + expected);
        }
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("revision").GetInt64() == revision,
            "Measurement failure and recovery leave the command revision alone");
    }

    private static async Task TimelineUpdatesPreserveCommandRevision(SessionFixture fixture)
    {
        fixture.SetManifest(LinearManifest);
        Guid playback = Guid.NewGuid();
        fixture.ApplyNativeState("preparingPlayback", playback);
        fixture.ApplyNativeState("playing", playback);
        long revision = (await fixture.ReadSnapshot()).GetProperty("revision").GetInt64();
        // A user opens the filter picker, then publication advances before selection.
        foreach (double end in new[] { 2d, 4d, 6d })
            fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback,
                ranges = new[] { new { outputStartSeconds = 0d, outputEndSeconds = end, titleStartSeconds = 100d, titleEndSeconds = 100d + end } } });
        var snapshot = await fixture.ReadSnapshot();
        fixture.Assert(snapshot.GetProperty("revision").GetInt64() == revision, "Display-only timeline publication must not invalidate an open filter picker");
        fixture.Assert(snapshot.GetProperty("playback").GetProperty("titleTimeline").GetProperty("mapping").GetProperty("ranges")[0].GetProperty("outputEndSeconds").GetDouble() == 6,
            "Status publishes fresh timeline ranges even with an unchanged command revision");
        // Selecting the current filter exercises the real HTTP command guard without a native process.
        using var accepted = await fixture.SelectCurrentFilter(revision, playback);
        fixture.Assert(accepted.IsSuccessStatusCode, "Filter command remains valid after repeated timeline updates");
        long currentRevision = (await fixture.ReadSnapshot()).GetProperty("revision").GetInt64();
        fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid());
        using var rejected = await fixture.SelectCurrentFilter(currentRevision, playback);
        fixture.Assert(rejected.StatusCode == System.Net.HttpStatusCode.Conflict &&
            (await rejected.Content.ReadAsStringAsync()).Contains("stale-revision"), "Actual playback transitions still reject stale commands");
    }

    private static async Task NonlinearTitlesRejectTimelineMappings(SessionFixture fixture)
    {
        foreach (string invalid in new[] { LinearManifest.Replace("\"angles\":1", "\"angles\":2"), LinearManifest.Replace("\"commandNumber\":0", "\"commandNumber\":1"), LinearManifest.Replace("\"stillSeconds\":0", "\"stillSeconds\":255") })
        {
            fixture.SetManifest(invalid);
            fixture.ApplyNativeState("preparingPlayback", fixture.Playback);
            fixture.ReportTitleOrigin(fixture.Playback, 0);
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "nonlinear-title", "Ambiguous authored navigation rejects native offset");
        }
    }

    private static async Task EmbeddedDiscFixturesValidateAuthoredNavigation(SessionFixture fixture)
    {
        foreach (string resource in typeof(DurationChecks).Assembly.GetManifestResourceNames().Where(n => n.Contains("Fixtures.TitleTimeline.")))
        {
            using var stream = typeof(DurationChecks).Assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            string manifestJson = reader.ReadToEnd();
            var node = JsonNode.Parse(manifestJson)!;
            var titleNode = node["disc"]!["titles"]![0]!;
            int titleNumber = titleNode["number"]!.GetValue<int>(), titleSetNumber = titleNode["titleSet"]!.GetValue<int>();
            double runtime = resource.EndsWith("logopolis.json") ? 5902.377035 : resource.EndsWith("robot.json") ? 5893.045368 : 5635.277932;
            await FixtureOriginsSurvivePauseAndReplacement(fixture, resource, manifestJson, titleNumber, titleSetNumber, runtime);
            await UnsupportedCellCommandsRejectTiming(fixture, manifestJson, titleNumber, titleSetNumber);
            await NonterminalPostCommandsRejectTiming(fixture, manifestJson, titleNumber, titleSetNumber);
            await UnsupportedRegisterAssignmentsRejectTiming(fixture, manifestJson, titleNumber, titleSetNumber);
            await InvalidCellCommandReferencesRejectTiming(fixture, manifestJson, titleNumber, titleSetNumber);
            await SupportedMenuExitAndNopAllowTiming(fixture, manifestJson, titleNumber, titleSetNumber);
        }
    }

    // Origins cover beginning, chapter entry, saved resume, and a replacement rewound to its restored checkpoint.
    private static async Task FixtureOriginsSurvivePauseAndReplacement(SessionFixture fixture, string resource, string manifestJson, int titleNumber, int titleSetNumber, double runtime)
    {
        fixture.SetManifest(manifestJson);
        Guid previousUnit = Guid.Empty;
        foreach (double origin in new[] { 0d, 600d, 1289.1667326666666, 1288d })
        {
            Guid unit = Guid.NewGuid();
            fixture.ApplyNativeState("preparingPlayback", unit, title: titleNumber, titleSet: titleSetNumber, pgc: 1, chapter: origin == 0 ? 1 : 4);
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "origin-pending", resource + " reaches origin validation");
            fixture.ReportTitleOrigin(previousUnit, 999);
            fixture.ReportTitleOrigin(unit, origin);
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("mapping").GetProperty("titleOffsetSeconds").GetDouble() == origin, resource + " accepts only current beginning/chapter/resume/replacement origin");
            await fixture.AssertDuration(runtime, resource + " excludes terminal dummy cell from playable duration");
            fixture.ApplyNativeState("playing", unit);
            fixture.SetSessionField("Paused", true);
            fixture.Assert((await fixture.ReadSnapshot()).GetProperty("paused").GetBoolean() && (await fixture.ReadTimeline()).GetProperty("status").GetString() == "available", "Pause retains mapping");
            fixture.SetSessionField("Paused", false);
            previousUnit = unit;
        }
        fixture.ApplyNativeEvent(new { state = "starting", generation = 1 });
        fixture.Assert(fixture.ReadSessionField("TitleIdentity") is null, "Menu navigation clears identity before new unit");
    }

    // DVD VM command bytes deliberately exercise unsafe navigation; a plausible runtime does not prove linear timing.
    private static async Task UnsupportedCellCommandsRejectTiming(SessionFixture fixture, string manifestJson, int titleNumber, int titleSetNumber)
    {
        foreach (string badCommand in new[] { "201100000000040D", "2001000000000401", "2004000000000001", "not-a-command", "200100000000940D" })
        {
            var bad = JsonNode.Parse(manifestJson)!;
            bad["disc"]!["titleSets"]![0]!["programChains"]![0]!["cellCommands"]![0] = badCommand;
            fixture.SetManifest(bad.ToJsonString());
            fixture.ApplyNativeState("preparingPlayback", fixture.Playback, title: titleNumber, titleSet: titleSetNumber, pgc: 1);
            fixture.ReportTitleOrigin(fixture.Playback, 0);
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "nonlinear-title", "Unsupported/conditional/malformed cell command rejected");
        }
    }

    private static async Task NonterminalPostCommandsRejectTiming(SessionFixture fixture, string manifestJson, int titleNumber, int titleSetNumber)
    {
        foreach (string badPost in new[] { "3002000000010000", "3006000000000000", "2004000000000001", "3018000001830000", "7100000800010000" })
        {
            var bad = JsonNode.Parse(manifestJson)!;
            bad["disc"]!["titleSets"]![0]!["programChains"]![0]!["postCommands"]![2] = badPost;
            fixture.SetManifest(bad.ToJsonString());
            fixture.ApplyNativeState("preparingPlayback", fixture.Playback, title: titleNumber, titleSet: titleSetNumber, pgc: 1);
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "nonlinear-title", "Tail requires provable terminal menu exit");
        }
    }

    private static async Task UnsupportedRegisterAssignmentsRejectTiming(SessionFixture fixture, string manifestJson, int titleNumber, int titleSetNumber)
    {
        foreach (string assignment in new[] { "7110000C00090000", "7200000C00090000", "7800000C00090000", "7101000C0009000D", "6900000C00FF0000" })
        {
            var bad = JsonNode.Parse(manifestJson)!;
            bad["disc"]!["titleSets"]![0]!["programChains"]![0]!["postCommands"]![0] = assignment;
            fixture.SetManifest(bad.ToJsonString());
            fixture.ApplyNativeState("preparingPlayback", fixture.Playback, title: titleNumber, titleSet: titleSetNumber, pgc: 1);
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "nonlinear-title", "Unsafe or malformed register operation is rejected: " + assignment);
        }
    }

    private static async Task InvalidCellCommandReferencesRejectTiming(SessionFixture fixture, string manifestJson, int titleNumber, int titleSetNumber)
    {
        foreach (int reference in new[] { -1, 999 })
        {
            var bad = JsonNode.Parse(manifestJson)!;
            bad["disc"]!["titleSets"]![0]!["programChains"]![0]!["cells"]![0]!["commandNumber"] = reference;
            fixture.SetManifest(bad.ToJsonString());
            fixture.ApplyNativeState("preparingPlayback", fixture.Playback, title: titleNumber, titleSet: titleSetNumber, pgc: 1);
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "nonlinear-title", "Out-of-range command reference is unavailable");
        }
    }

    private static async Task SupportedMenuExitAndNopAllowTiming(SessionFixture fixture, string manifestJson, int titleNumber, int titleSetNumber)
    {
        var menuJump = JsonNode.Parse(manifestJson)!;
        menuJump["disc"]!["titleSets"]![0]!["programChains"]![0]!["postCommands"]![2] = "3006000000430000";
        fixture.SetManifest(menuJump.ToJsonString());
        fixture.ApplyNativeState("preparingPlayback", fixture.Playback, title: titleNumber, titleSet: titleSetNumber, pgc: 1);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "origin-pending", "Decoded menu jump works without matching a disc-specific byte string");
        var nop = JsonNode.Parse(manifestJson)!;
        nop["disc"]!["titleSets"]![0]!["programChains"]![0]!["cellCommands"]![0] = "0000000000000000";
        fixture.SetManifest(nop.ToJsonString());
        fixture.ApplyNativeState("preparingPlayback", fixture.Playback, title: titleNumber, titleSet: titleSetNumber, pgc: 1);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "origin-pending", "Referenced NOP is supported");
    }

    private static async Task TitleChangesAndMenusUpdateIdentity(SessionFixture fixture)
    {
        fixture.SetManifest(LinearManifest.Replace("\"number\":2", "\"number\":9"));
        fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid(), title: 9);
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("playback").GetProperty("titleIdentity").GetProperty("titleNumber").GetInt32() == 9, "Trailer changes authored identity");
        fixture.ApplyNativeState("preparingPlayback", fixture.Playback, domain: 8);
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("playback").GetProperty("titleIdentity").ValueKind == JsonValueKind.Null && (await fixture.ReadTimeline()).GetProperty("mapping").ValueKind == JsonValueKind.Null, "Menu identity and mapping are explicitly unavailable");
    }

    private static JsonNode TitleExitManifest()
    {
        var manifest = JsonNode.Parse(LinearManifest)!;
        var titles = manifest["disc"]!["titles"]!.AsArray();
        var chains = manifest["disc"]!["titleSets"]![0]!["programChains"]!.AsArray();
        titles[0]!["titleWithinSet"] = 1;
        titles[0]!["linearDurationSeconds"] = 27.48;
        var target = titles[0]!.DeepClone();
        target["number"] = 10; target["titleWithinSet"] = 2; target["pgcs"] = new JsonArray(4);
        target["linearDurationSeconds"] = 26.48; target["chapters"]![0]!["pgc"] = 4;
        titles.Add(target);
        var targetChain = chains[0]!.DeepClone();
        targetChain["number"] = 4; targetChain["cells"]![0]!["seconds"] = 26.48;
        chains.Add(targetChain);
        // Star Wars' opening title: LinkTailPGC skips the small trailing cell,
        // then an unconditional JumpVTS_TT enters a different authored title.
        var chain = chains[0]!;
        chain["cells"]![0]!["seconds"] = 27;
        chain["cells"]![0]!["commandNumber"] = 1;
        var trailing = chain["cells"]![0]!.DeepClone();
        trailing["number"] = 2; trailing["seconds"] = .48; trailing["commandNumber"] = 0;
        chain["cells"]!.AsArray().Add(trailing);
        chain["cellCommands"] = new JsonArray("200100000000000D");
        chain["postCommands"] = new JsonArray("3003000000020000");
        return manifest;
    }

    private static async Task TerminalTitleExitUsesIndependentTimelines(SessionFixture fixture)
    {
        fixture.SetManifest(TitleExitManifest().ToJsonString());
        Guid source = Guid.NewGuid(), destination = Guid.NewGuid();
        fixture.ApplyNativeState("preparingPlayback", source);
        fixture.ReportTitleOrigin(source, 0);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("status").GetString() == "available", "Proven terminal title exit permits source timing");
        await fixture.AssertDuration(27, "Terminal exit excludes the unplayed trailing cell");
        fixture.ApplyNativeState("preparingPlayback", destination, title: 10, pgc: 4);
        fixture.ReportTitleOrigin(source, 20);
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "origin-pending", "Title destination cannot inherit source mapping or late events");
        fixture.ReportTitleOrigin(destination, 0);
        var playback = (await fixture.ReadSnapshot()).GetProperty("playback");
        fixture.Assert(playback.GetProperty("titleIdentity").GetProperty("titleNumber").GetInt32() == 10 &&
            playback.GetProperty("titleTimeline").GetProperty("mapping").GetProperty("titleOffsetSeconds").GetDouble() == 0,
            "Destination has fresh authored identity and independently verified zero origin");
        await fixture.AssertDuration(26.48, "Destination reports its own runtime");
        foreach (string command in new[] { "3013000000020000", "3003000000010000", "3003000000030000", "3003000000020001", "2004000000000001" })
        {
            var bad = TitleExitManifest();
            bad["disc"]!["titleSets"]![0]!["programChains"]![0]!["postCommands"]![0] = command;
            fixture.SetManifest(bad.ToJsonString()); fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid());
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "nonlinear-title", "Conditional/self/missing/malformed/internal title exit rejected: " + command);
        }
        foreach (bool duplicate in new[] { false, true })
        {
            var bad = TitleExitManifest(); var titles = bad["disc"]!["titles"]!.AsArray();
            if (duplicate) titles.Add(titles[1]!.DeepClone()); else titles[1]!["pgcs"] = new JsonArray(3);
            fixture.SetManifest(bad.ToJsonString()); fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid());
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "nonlinear-title", "Ambiguous or same-PGC target rejected");
        }
    }

    private static async Task ForwardPostCommandBranchesPermitMeasuredTiming(SessionFixture fixture)
    {
        var manifest = TitleExitManifest();
        var chain = manifest["disc"]!["titleSets"]![0]!["programChains"]![0]!;
        // Jungle Book title 15 uses two forward comparisons and exits to
        // either a different title or a video-manager menu after LinkTailPGC.
        var post = new JsonArray("00A1000800630013", "7100000F00630000", "6100000C00810000", "6100000D00820000",
            "0000000000000000", "7100000000010000", "3023000000020C00", "7100000000020000",
            "0000000000000000", "7100000000030000", "0000000000000000", "0000000000000000",
            "0000000000000000", "00D1000E00010011", "7100000F00630000", "3008000401C00000",
            "7100000E012C0000", "3008000F01C00000", "7100000E00640000", "3008001501C00000");
        chain["postCommands"] = post;
        fixture.SetManifest(manifest.ToJsonString());
        var playback = Guid.NewGuid();
        fixture.ApplyNativeState("preparingPlayback", playback);
        fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback,
            ranges = new[] { new { outputStartSeconds = 0, outputEndSeconds = 1, titleStartSeconds = 0, titleEndSeconds = 1 } } });
        await fixture.AssertDuration(27, "Safe post-command branches retain authored runtime up to the tail cell");
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("status").GetString() == "available",
            "Measured ranges can publish for the verified authored title");

        foreach (var (index, invalid) in new[] { (13, "00D1000E00010001"), (0, "00A1000800630015"),
            (6, "3023000000010C00"), (19, "0000000000000000") })
        {
            var original = post[index]!.GetValue<string>();
            post[index] = invalid;
            fixture.SetManifest(manifest.ToJsonString());
            fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid());
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "nonlinear-title",
                "A reachable loop, invalid target, re-entry or missing exit rejects timing: " + invalid);
            post[index] = original;
        }
    }

    private static async Task PostCommandRegisterMasksPermitMeasuredTiming(SessionFixture fixture)
    {
        var manifest = TitleExitManifest();
        var chain = manifest["disc"]!["titleSets"]![0]!["programChains"]![0]!;
        // 20,000 Leagues Under the Sea title 1 masks two registers before calling a VMGM menu.
        var post = new JsonArray("6100000100810000", "7900000100010000", "6100000200820000",
            "7900000200470000", "7100000303E80000", "3008000701C00000");
        chain["postCommands"] = post;
        fixture.SetManifest(manifest.ToJsonString());
        var playback = Guid.NewGuid();
        fixture.ApplyNativeState("preparingPlayback", playback);
        fixture.ApplyNativeEvent(new { signal = "titleTimeline", generation = 1, playbackId = playback,
            ranges = new[] { new { outputStartSeconds = 0, outputEndSeconds = 1, titleStartSeconds = 0, titleEndSeconds = 1 } } });
        await fixture.AssertDuration(27, "Register masks preserve authored runtime up to the tail cell");
        fixture.Assert((await fixture.ReadTimeline()).GetProperty("status").GetString() == "available",
            "A register-only bitwise AND before a proven menu exit allows measured timing");

        foreach (var (index, invalid) in new[] { (1, "790100010001000D"), (5, "0000000000000000") })
        {
            var original = post[index]!.GetValue<string>();
            post[index] = invalid;
            fixture.SetManifest(manifest.ToJsonString());
            fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid());
            fixture.Assert((await fixture.ReadTimeline()).GetProperty("reasonCode").GetString() == "nonlinear-title",
                "A linked register operation or missing terminal exit still rejects timing: " + invalid);
            post[index] = original;
        }
    }

    private static async Task PlaybackStatesRetainFullRuntime(SessionFixture fixture)
    {
        fixture.SetManifest(DurationManifest);
        fixture.ApplyNativeState("preparingPlayback", fixture.Playback);
        fixture.ApplyNativeState("playing", fixture.Playback);
        await fixture.AssertDuration(6120, "Playing event retains duration without timing data changes");
        fixture.ApplyNativeState("awaitingCompletion", fixture.Playback);
        await fixture.AssertDuration(6120, "Encoder completion retains runtime until viewer completion");
        var snapshot = await fixture.ReadSnapshot();
        fixture.Assert(snapshot.GetProperty("capabilities").GetProperty("subtitles").GetBoolean(), "Session advertises DVD-menu-controlled subtitle burn-in");
        fixture.Assert(snapshot.GetProperty("capabilities").GetProperty("titleTimeline").GetBoolean()
            && !snapshot.GetProperty("playback").GetProperty("canSeek").GetBoolean(), "Timeline contract is advertised without enabling seeking");
        fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid(), chapter: 4);
        await fixture.AssertDuration(6120, "Chapter entry reports full runtime");
    }

    private static async Task UnknownCoordinatesLeaveDurationUnavailable(SessionFixture fixture)
    {
        foreach (var coords in new[] { (9, 1, 3, 2), (2, 9, 3, 2), (2, 1, 9, 2), (2, 1, 3, 1), (0, 1, 3, 2) })
        {
            fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid(), title: coords.Item1, titleSet: coords.Item2, pgc: coords.Item3, domain: coords.Item4);
            await fixture.AssertDuration(null, "Mismatched or menu coordinates have explicit null duration: " + coords);
        }
        fixture.ApplyNativeEvent(new
            { state = "preparingPlayback", generation = 1, playbackId = Guid.NewGuid() });
        await fixture.AssertDuration(null, "Helper events without optional title coordinates remain playable");
    }

    private static async Task MalformedManifestsLeaveDurationUnavailable(SessionFixture fixture)
    {
        foreach (string json in new[] {
            "{}", """{"disc":{"titles":[]}}""",
            DurationManifest.Replace("6120", "null"), DurationManifest.Replace("6120", "0"), DurationManifest.Replace("6120", "-1"),
            DurationManifest.Replace("6120", "\"invalid\""), DurationManifest.Replace("6120", "1e999"),
            DurationManifest.Replace("[3]", "[3,4]"), DurationManifest.Replace("[3]", "[]"), DurationManifest.Replace("[3]", "\"invalid\""),
            """{"disc":{"titles":[{"number":2,"titleSet":1,"pgcs":[3]}]}}""",
            """{"disc":{"titles":[{"number":2,"titleSet":1,"pgcs":[3],"linearDurationSeconds":6120},{"number":2,"titleSet":1,"pgcs":[3],"linearDurationSeconds":6120}]}}"""
        })
        {
            fixture.SetManifest(json);
            fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid());
            await fixture.AssertDuration(null, "Missing, malformed or ambiguous manifest does not fail playback");
        }
    }

    private static async Task GenerationChangesProtectActiveTiming(SessionFixture fixture)
    {
        fixture.SetManifest(DurationManifest);
        fixture.ApplyNativeState("preparingPlayback", fixture.Playback);
        fixture.SetSessionField("NativeGeneration", 2L);
        fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid(), generation: 1, title: 9);
        await fixture.AssertDuration(6120, "Old generation cannot replace current duration");
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("playback").GetProperty("playbackId").GetGuid() == fixture.Playback, "Old generation cannot replace playback identity");
        fixture.ApplyNativeState("starting", null, generation: 2);
        fixture.Assert(fixture.ReadSessionField("DurationSeconds") is null, "Navigation clears duration");
        fixture.ApplyNativeState("playing", Guid.NewGuid(), generation: 2);
        await fixture.AssertDuration(null, "Replacement playback never inherits prior duration");
        fixture.ApplyNativeState("preparingPlayback", Guid.NewGuid(), generation: 2);
        fixture.ApplyNativeState("stopped", null, generation: 1);
        await fixture.AssertDuration(6120, "Stale terminal event cannot clear active timing");
    }

    private static async Task<JsonElement> MenuEvaluationPublishesStableWaitingState(SessionFixture fixture)
    {
        fixture.ApplyNativeEvent(new { state = "menu", generation = 2 });
        var initialMenu = await fixture.ReadSnapshot();
        fixture.Assert(initialMenu.GetProperty("automaticContinuation").ValueKind == JsonValueKind.Null, "Inactive timer explicitly null over HTTP");
        fixture.Assert(initialMenu.GetProperty("menuContinuation").ValueKind == JsonValueKind.Null, "Legacy helper does not imply waiting for input");
        Guid menuInstance = Guid.NewGuid();
        fixture.ApplyNativeEvent(new { state = "menu", generation = 2, menuInstance, menuContinuation = new { menuInstance, state = "pending" } });
        var evaluating = await fixture.ReadSnapshot();
        fixture.Assert(evaluating.GetProperty("menuContinuation").GetProperty("state").GetString() == "pending", "Menu exposes pending evaluation");
        fixture.ApplyNativeEvent(new { state = "menu", generation = 2, menuInstance, menuContinuationEvaluated = true, menuContinuation = new { menuInstance, state = "waitingForInput" } });
        var waiting = await fixture.ReadSnapshot();
        fixture.Assert(waiting.GetProperty("menuContinuation").GetProperty("state").GetString() == "waitingForInput" && waiting.GetProperty("automaticContinuation").ValueKind == JsonValueKind.Null, "No-timer completion explicitly waits for input");
        fixture.Assert(waiting.GetProperty("revision").GetInt64() > evaluating.GetProperty("revision").GetInt64(), "No-timer completion publishes a revision");
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("revision").GetInt64() == waiting.GetProperty("revision").GetInt64(), "Waiting menu polling does not change revision");
        fixture.ApplyNativeEvent(new { state = "menu", generation = 2, menuInstance = Guid.NewGuid(), menuContinuationEvaluated = true });
        fixture.ApplyNativeEvent(new { state = "menu", generation = 1, menuInstance, menuContinuationEvaluated = true });
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("revision").GetInt64() == waiting.GetProperty("revision").GetInt64(), "Obsolete instance and generation completions ignored");
        return initialMenu;
    }

    private static async Task ScheduledMenuContinuationHasStableIdentity(SessionFixture fixture, JsonElement initialMenu)
    {
        Guid menuInstance = Guid.NewGuid();
        fixture.ApplyNativeEvent(new { state = "menu", generation = 2, menuInstance, menuContinuation = new { menuInstance, state = "pending" } });
        Guid timerId = Guid.NewGuid();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
        var timing = new { timerId, expiresUtc = deadline };
        fixture.ApplyNativeEvent(new { state = "menu", generation = 2, menuInstance, menuContinuationEvaluated = true, menuContinuation = new { menuInstance, state = "scheduled" }, automaticContinuation = timing });
        var scheduled = await fixture.ReadSnapshot();
        var polled = await fixture.ReadSnapshot();
        fixture.Assert(scheduled.GetProperty("menuContinuation").GetProperty("state").GetString() == "scheduled" && scheduled.GetProperty("menuContinuation").GetProperty("menuInstance").GetGuid() == menuInstance, "Scheduled evaluation and timer published atomically");
        fixture.Assert(scheduled.GetProperty("revision").GetInt64() > initialMenu.GetProperty("revision").GetInt64(), "Scheduling publishes a new revision");
        fixture.Assert(scheduled.GetProperty("revision").GetInt64() == polled.GetProperty("revision").GetInt64(), "Polling clock does not increment revision");
        fixture.Assert(polled.GetProperty("automaticContinuation").GetProperty("timerId").GetGuid() == timerId &&
            polled.GetProperty("automaticContinuation").GetProperty("expiresUtc").GetDateTimeOffset() == deadline, "Polling preserves timer identity/deadline");
        fixture.Assert(polled.GetProperty("serverTimeUtc").GetDateTimeOffset() >= scheduled.GetProperty("serverTimeUtc").GetDateTimeOffset(), "Snapshot samples current server time");
        fixture.ApplyNativeEvent(new { state = "starting", generation = 1 });
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("automaticContinuation").GetProperty("timerId").GetGuid() == timerId, "Stale events cannot clear timer");
        fixture.ApplyNativeEvent(new { state = "starting", generation = 2 });
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("automaticContinuation").ValueKind == JsonValueKind.Null, "Continuation/navigation clears descriptor");
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("menuContinuation").ValueKind == JsonValueKind.Null, "Navigation clears menu evaluation");
        fixture.ApplyNativeEvent(new { state = "menu", generation = 2, menuInstance, menuContinuationEvaluated = true });
        fixture.Assert((await fixture.ReadSnapshot()).GetProperty("state").GetString() == "starting", "Late completion cannot restore menu after navigation");
    }

    private static async Task StillScreensAndTerminalStatesClearTiming(SessionFixture fixture)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
        fixture.ApplyNativeEvent(new { state = "still", generation = 2, seconds = 5, expiresUtc = (DateTimeOffset?)deadline });
        var finite = await fixture.ReadSnapshot();
        fixture.Assert(finite.GetProperty("still").GetProperty("seconds").GetInt32() == 5 && finite.GetProperty("automaticContinuation").ValueKind == JsonValueKind.Null, "Finite still stays separate from menu timing");
        fixture.ApplyNativeEvent(new { state = "still", generation = 2, seconds = 255, expiresUtc = (DateTimeOffset?)null });
        fixture.Assert(fixture.ReadSessionField("StillUntil") is null, "Indefinite still keeps null deadline");
        fixture.ApplyNativeState("stopped", null, generation: 2);
        fixture.Assert(fixture.ReadSessionField("DurationSeconds") is null, "Terminal state clears runtime");
    }

    // The HTTP contract is exercised against a registered session without launching a DVD helper.
    // Keep private-session reflection here so scenario methods describe events and observable results.
    private sealed class SessionFixture : IDisposable
    {
        private readonly HttpClient client;
        private readonly DvdSessionManager manager;
        private readonly Type sessionType;
        private readonly IDictionary registry;
        private readonly MethodInfo apply;
        private readonly object session;
        private readonly LibraryStore store;
        private readonly Guid id = Guid.NewGuid();
        private readonly Guid libraryId = Guid.NewGuid();
        public Guid DiscId { get; } = Guid.NewGuid();
        public Guid Playback { get; } = Guid.NewGuid();
        public int Count { get; private set; }

        public SessionFixture(HttpClient client, IServiceProvider services)
        {
            this.client = client;
            manager = services.GetRequiredService<DvdSessionManager>();
            var type = typeof(DvdSessionManager);
            sessionType = type.GetNestedType("Session", BindingFlags.NonPublic)!;
            registry = (IDictionary)type.GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
            apply = type.GetMethod("ApplyNativeEvent", BindingFlags.NonPublic | BindingFlags.Instance)!;
            string owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("duration-check")));
            session = Activator.CreateInstance(sessionType, id, owner, DiscId.ToString("D"),
                Path.Combine(services.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>().TempDirectory, "starfin-dvd-sessions", id.ToString("N")))!;
            store = services.GetRequiredService<LibraryStore>();
            store.Update(c => c.Libraries.Add(new() { Id = libraryId, Name = "Duration fixture", Path = services.GetRequiredService<ImportPaths>().Root,
                Discs = [new() { Id = DiscId, Name = "Fixture", State = "ready", ManifestPath = "fixture-only.json" }] }));
            SetManifest(DurationManifest);
            SetSessionField("NativeGeneration", 1L);
            registry.Add(id, session);
            client.DefaultRequestHeaders.Add("X-Test-User", "duration-check");
        }

        public void Assert(bool value, string why)
        {
            if (!value) throw new Exception(why);
            Count++;
        }

        public void SetSessionField(string key, object? value) => sessionType.GetField(key)!.SetValue(session, value);
        public object? ReadSessionField(string key) => sessionType.GetField(key)!.GetValue(session);
        public void SetManifest(string json) => SetSessionField("Disc", new DvdDisc(DiscId.ToString("D"), "Fixture", "", default, true, "fixture", JsonSerializer.Deserialize<JsonElement>(json), _ => null));
        public void ApplyNativeEvent(object value) => apply.Invoke(manager, [session, JsonSerializer.SerializeToElement(value)]);

        public void ApplyNativeState(string state, Guid? pid, long generation = 1, int title = 2, int titleSet = 1, int pgc = 3, int domain = 2, int chapter = 1)
        {
            var node = new JsonObject { ["state"] = state, ["generation"] = generation, ["title"] = title,
                ["titleSet"] = titleSet, ["pgc"] = pgc, ["domain"] = domain, ["chapter"] = chapter };
            if (pid.HasValue) node["playbackId"] = pid.Value;
            ApplyNativeEvent(node);
        }

        public void ReportTitleOrigin(Guid pid, double? offset, string? reason = null, long gen = 1) =>
            ApplyNativeEvent(new { signal = "titleTimeline", generation = gen, playbackId = pid, titleOffsetSeconds = offset, reasonCode = reason });

        public async Task<JsonElement> ReadSnapshot()
        {
            using var response = await client.GetAsync($"/jellyfin/Starfin/Dvd/Discs/{DiscId}/Sessions/{id}");
            response.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        }

        public async Task<JsonElement> ReadTimeline() => (await ReadSnapshot()).GetProperty("playback").GetProperty("titleTimeline");

        public Task<HttpResponseMessage> SelectCurrentFilter(long revision, Guid playback) => client.PostAsync(
            $"/jellyfin/Starfin/Dvd/Discs/{DiscId}/Sessions/{id}/Commands",
            new StringContent(JsonSerializer.Serialize(new { requestId = Guid.NewGuid(), action = "setFilter", revision,
                playbackId = playback, positionSeconds = 1d, filterId = "none" }), Encoding.UTF8, "application/json"));

        public async Task AssertDuration(double? expected, string why)
        {
            var actual = (await ReadSnapshot()).GetProperty("playback").GetProperty("durationSeconds");
            Assert(expected is null ? actual.ValueKind == JsonValueKind.Null : actual.GetDouble() == expected, why);
        }

        public void Dispose()
        {
            client.DefaultRequestHeaders.Remove("X-Test-User");
            registry.Remove(id);
            store.Update(c => c.Libraries.RemoveAll(l => l.Id == libraryId));
        }
    }
}
