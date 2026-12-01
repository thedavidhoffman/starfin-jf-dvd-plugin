using Starfin.Dvd.Plugin.Artwork;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Starfin.Dvd.Plugin.Playback;

public sealed partial class DvdSessionManager
{
    // Called with Session.Sync held. Projections detach mutable menu JSON so callers
    // cannot change session state after the lock is released.
    private static class SessionResponses
    {
        public static JsonObject RevisionState(Session s)
        {
            // Compare the actual response contract, including detached menu JSON,
            // rather than event payloads or freshly allocated object references.
            var result = JsonSerializer.SerializeToNode(Build(s))!.AsObject();
            result.Remove("revision");
            result.Remove("serverTimeUtc");
            // Menu identity also governs command validity before an evaluation
            // is available to expose it through menuContinuation.
            result["menuInstance"] = s.MenuInstance;
            return result;
        }

        public static JsonObject BuildMenu(JsonElement manifest, JsonElement menu)
        {
            int vts = menu.GetProperty("Vts").GetInt32(); uint sector = menu.GetProperty("Sector").GetUInt32();
            var matches = manifest.GetProperty("disc").GetProperty("menuAssets").EnumerateArray().Where(a =>
                a.GetProperty("titleSet").GetInt32() == vts && a.GetProperty("firstSector").GetUInt32() <= sector && a.GetProperty("lastSector").GetUInt32() >= sector).ToArray();
            if (matches.Length != 1)
                throw new InvalidOperationException($"Menu asset is absent or ambiguous. Rescan this disc. " +
                    $"Asset title set={vts}, reported title set={menu.GetProperty("ReportedVts")}, " +
                    $"domain={menu.GetProperty("Domain")}, PGC={menu.GetProperty("Pgc")}, " +
                    $"cell={menu.GetProperty("Cell")}, sector={sector}, matches={matches.Length}.");
            var asset = matches[0];
            var discInfo = manifest.GetProperty("disc");
            var video = vts == 0 ? discInfo.GetProperty("videoManagerMenuVideo") : discInfo.GetProperty("titleSets").EnumerateArray().Single(x => x.GetProperty("number").GetInt32() == vts).GetProperty("menuVideo");
            // Tiny auto-action buttons can be authored routing steps (The Aristocats),
            // not broken hitboxes. Preserve autoAction for client focus handling rather
            // than filtering by size or requiring OK. See docs/menu-auto-action.md.
            var buttons = new JsonArray();
            foreach (var b in menu.GetProperty("navigation").GetProperty("Buttons").EnumerateArray().Where(b => b.GetProperty("Group").GetInt32() == 1))
                buttons.Add(new JsonObject { ["id"] = b.GetProperty("Number").GetInt32(), ["x"] = b.GetProperty("X").GetInt32(), ["y"] = b.GetProperty("Y").GetInt32(),
                    ["width"] = b.GetProperty("Width").GetInt32(), ["height"] = b.GetProperty("Height").GetInt32(), ["up"] = b.GetProperty("Up").GetInt32(),
                    ["down"] = b.GetProperty("Down").GetInt32(), ["left"] = b.GetProperty("Left").GetInt32(), ["right"] = b.GetProperty("Right").GetInt32(),
                    ["autoAction"] = b.GetProperty("AutoAction").GetBoolean() });
            string? Field(string key) => asset.TryGetProperty(key, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
            if (Field("image") == null) throw new InvalidOperationException("Menu image was not extracted. Rescan the disc.");
            return new JsonObject { ["assetId"] = Field("id"), ["imagePath"] = Field("image"), ["videoPath"] = Field("previewVideo"), ["loopPath"] = Field("previewLoop"),
                ["highlightSheet"] = DvdMenuHighlights.Select(asset, menu),
                ["sourceWidth"] = video.GetProperty("width").GetInt32(), ["sourceHeight"] = video.GetProperty("height").GetInt32(), ["aspectRatio"] = video.GetProperty("aspectRatio").GetString(),
                ["selectedButton"] = menu.GetProperty("selectedButton").GetInt32(), ["buttons"] = buttons };
        }
        public static object Build(Session s)
        {
            string route = $"{s.Disc.Route}/Sessions/{s.Id:D}";
            return new { schemaVersion = "starfin-dvd-session/1", sessionId = s.Id, revision = s.Revision, state = s.State, error = s.Error, errorCode = s.ErrorCode,
                serverTimeUtc = DateTimeOffset.UtcNow,
                filter = new { selectedId = s.SelectedFilter, appliedId = s.AppliedFilter, pending = s.SelectedFilter != (s.AppliedFilter ?? "none"), playbackId = s.Playback, appliesFromSeconds = s.FilterPosition },
                filterChange = JsonSerializer.SerializeToElement(s.LastFilterChange is { } change
                    ? new { requestId = change.RequestId, state = change.State, errorCode = change.ErrorCode, message = change.Message } : null),
                // JsonElement preserves explicit JSON null even with IgnoreNull serialization.
                menuContinuation = JsonSerializer.SerializeToElement(s.State == "menu" ? s.MenuContinuation : null),
                automaticContinuation = JsonSerializer.SerializeToElement(s.State == "menu" ? s.AutomaticContinuation : null),
                statusPath = route, commandPath = route + "/Commands", heartbeatPath = route + "/Heartbeat", stopPath = route,
                heartbeatIntervalSeconds = 30, idleTimeoutSeconds = 120, paused = s.Paused,
                capabilities = new { canPause = true, canSeek = false, canResume = s.UserId != Guid.Empty, subtitles = true, angleSwitching = false, dvdMenu = true,
                    transportVersion = 1, menuSynchronization = true, filterSelection = true, returnToLastMenu = true, previous = false, next = false, chapterSelection = false, titleTimeline = true, titleTimelineVersion = 2 },
                transport = new { canPause = s.Playback != null && s.State is ("playing" or "awaitingCompletion"),
                    canRequestMenu = s.State is "menu" or "playing" or "awaitingCompletion" or "still",
                    canReturnToLastMenu = s.State is "menu" or "playing" or "awaitingCompletion" or "still",
                    hasMenuCheckpoint = s.HasMenuCheckpoint },
                resume = new { saveIntervalSeconds = 15, status = s.BookmarkStatus },
                menu = s.State == "menu" ? s.Menu?.DeepClone() : null,
                playback = s.Playback is Guid playback ? new PlaybackView(playback, route + $"/Media/{playback:D}/index.m3u8",
                    "hls", false, s.State == "awaitingCompletion", false, true, s.DurationSeconds, JsonSerializer.SerializeToElement(s.TitleIdentity), JsonSerializer.SerializeToElement(s.TitleTimeline)) : null,
                still = s.State == "still" ? new { seconds = s.StillSeconds, expiresUtc = s.StillUntil } : null };
        }
        private sealed record PlaybackView(Guid playbackId, string playlistPath, string streamFormat, bool loop,
            bool encodingComplete, bool canSeek, bool canPause,
            [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] double? durationSeconds, JsonElement titleIdentity, JsonElement titleTimeline);
    }
}
