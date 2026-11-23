using System.Text.Json;
using System.Text.Json.Nodes;

static class SessionResponseChecks
{
    public static void Run()
    {
        StatesExposeTheirPresentation();
        UnavailableTimingRetainsExplicitNulls();
        FilterAcknowledgmentIsIndependentOfRendering();
        ReturnedMenusAreDetachedFromSessionState();
        MenuProjectionPreservesAssetsAndButtons();
        InvalidMenuAssetsAreRejected();
        Console.WriteLine("PASS 6 session response unit scenarios");
    }

    private static void StatesExposeTheirPresentation()
    {
        foreach (string state in new[] { "playing", "awaitingCompletion", "menu", "still", "stopped", "failed" })
        {
            using var f = new SessionPresentationFixture();
            f.SeedPlayback();
            f.Set("State", state);
            bool playback = state is "playing" or "awaitingCompletion";
            if (!playback) f.Set("Playback", null);
            f.Set("StillSeconds", 5);
            f.Set("StillUntil", DateTimeOffset.Parse("2026-11-23T12:00:00Z"));
            var response = f.Snapshot();
            Require(response.GetProperty("state").GetString() == state, state + " exposes state");
            Require(response.TryGetProperty("playback", out var stream) == playback, state + " playback visibility");
            Require(response.TryGetProperty("menu", out _) == (state == "menu"), state + " menu visibility");
            Require(response.TryGetProperty("still", out var still) == (state == "still"), state + " still visibility");
            Require(response.GetProperty("transport").GetProperty("canPause").GetBoolean() == playback, state + " pause availability");
            Require((response.GetProperty("automaticContinuation").ValueKind != JsonValueKind.Null) == (state == "menu") &&
                (response.GetProperty("menuContinuation").ValueKind != JsonValueKind.Null) == (state == "menu"), state + " continuation visibility");
            if (playback)
            {
                Require(stream.GetProperty("playbackId").GetGuid() == (Guid)f.Get("Playback")!, state + " playback identity");
                Require(stream.GetProperty("playlistPath").GetString() == response.GetProperty("statusPath").GetString() + $"/Media/{f.Get("Playback"):D}/index.m3u8", state + " playlist route");
                Require(stream.GetProperty("encodingComplete").GetBoolean() == (state == "awaitingCompletion"), state + " source completion");
                Require(!stream.GetProperty("canSeek").GetBoolean() && stream.GetProperty("durationSeconds").GetDouble() == 120, state + " informational runtime only");
            }
            if (state == "still") Require(still.GetProperty("seconds").GetInt32() == 5 && still.GetProperty("expiresUtc").GetDateTimeOffset() == (DateTimeOffset)f.Get("StillUntil")!, "Still exposes authored duration and deadline");
        }
    }

    private static void UnavailableTimingRetainsExplicitNulls()
    {
        using var f = new SessionPresentationFixture();
        f.Set("State", "playing"); f.Set("Playback", Guid.NewGuid());
        // IgnoreNull matches the API serializer: these fields must still exist.
        var stream = f.Snapshot().GetProperty("playback");
        Require(stream.GetProperty("durationSeconds").ValueKind == JsonValueKind.Null && stream.GetProperty("titleIdentity").ValueKind == JsonValueKind.Null, "Unknown runtime and identity remain explicit nulls");
        var timing = stream.GetProperty("titleTimeline");
        Require(timing.GetProperty("status").GetString() == "unavailable" && timing.GetProperty("reasonCode").GetString() == "origin-pending" && timing.GetProperty("mapping").ValueKind == JsonValueKind.Null, "Unavailable timing exposes reason and null mapping");
        Require(f.Snapshot().GetProperty("filterChange").ValueKind == JsonValueKind.Null, "Absent acknowledgment is explicit null");
    }

    private static void FilterAcknowledgmentIsIndependentOfRendering()
    {
        foreach (var (state, rendered) in new[] { ("pending", true), ("accepted", false), ("accepted", true), ("rejected", true) })
        {
            using var f = new SessionPresentationFixture();
            f.SeedPlayback();
            f.Set("AppliedFilter", rendered ? "mono" : "grain");
            Guid requestId = Guid.NewGuid();
            string? reason = state == "rejected" ? "filter-checkpoint-unavailable" : null;
            f.Set("LastFilterChange", SessionPresentationFixture.Record("FilterChangeResult", requestId, state, reason, reason, "private-fingerprint", 409));
            var response = f.Snapshot();
            var change = response.GetProperty("filterChange");
            Require(change.GetProperty("requestId").GetGuid() == requestId && change.GetProperty("state").GetString() == state, state + " acknowledgment identity");
            Require(change.GetProperty("errorCode").GetString() == reason, state + " acknowledgment reason");
            Require(response.GetProperty("filter").GetProperty("pending").GetBoolean() == !rendered, state + " rendering status independent of acknowledgment");
            Require(!change.TryGetProperty("Fingerprint", out _) && !change.TryGetProperty("fingerprint", out _) && !change.TryGetProperty("statusCode", out _), "Internal acknowledgment bookkeeping is not exposed");
        }
    }

    private static void ReturnedMenusAreDetachedFromSessionState()
    {
        using var f = new SessionPresentationFixture();
        f.SeedPlayback(); f.Set("State", "menu");
        object response = f.Response();
        // Mutate the actual returned node, not a serialized copy (which would
        // conceal a missing DeepClone in the response builder).
        var returned = (JsonObject)response.GetType().GetProperty("menu")!.GetValue(response)!;
        returned["buttons"]![0]!["id"] = 99;
        Require(((JsonObject)f.Get("Menu")!)["buttons"]![0]!["id"]!.GetValue<int>() == 1, "Returned nested menu mutation cannot alter session");
        ((JsonObject)f.Get("Menu")!)["buttons"]![0]!["id"] = 2;
        Require(returned["buttons"]![0]!["id"]!.GetValue<int>() == 99, "Later session mutation cannot change earlier response");
    }

    private static void MenuProjectionPreservesAssetsAndButtons()
    {
        foreach (int titleSet in new[] { 0, 1 })
        {
            var (manifest, menu) = MenuInputs(titleSet);
            var result = SessionPresentationFixture.Menu(manifest, menu);
            Require(result["assetId"]!.GetValue<string>() == "menu-1" && result["imagePath"]!.GetValue<string>() == "image.jpg" && result["videoPath"]!.GetValue<string>() == "menu.mp4" && result["loopPath"]!.GetValue<string>() == "loop.mp4", "Menu asset paths preserved");
            Require(result["sourceWidth"]!.GetValue<int>() == 720 && result["sourceHeight"]!.GetValue<int>() == (titleSet == 0 ? 480 : 576) && result["aspectRatio"]!.GetValue<string>() == "4:3", "Menu uses correct domain video dimensions");
            Require(result["selectedButton"]!.GetValue<int>() == 1 && result["buttons"]!.AsArray().Count == 1, "Menu selection retained and alternate button groups omitted");
            var button = result["buttons"]![0]!;
            foreach (var (field, expected) in new[] { ("id", 1), ("x", 10), ("y", 20), ("width", 1), ("height", 2), ("up", 3), ("down", 4), ("left", 5), ("right", 6) })
                Require(button[field]!.GetValue<int>() == expected, "Menu preserves button " + field);
            Require(button["autoAction"]!.GetValue<bool>(), "Tiny authored routing button retains auto-action");
        }
    }

    private static void InvalidMenuAssetsAreRejected()
    {
        foreach (string failure in new[] { "missing", "ambiguous", "missing-image" })
        {
            var (manifest, menu) = MenuInputs(0);
            var assets = manifest["disc"]!["menuAssets"]!.AsArray();
            if (failure == "missing") assets.Clear();
            else if (failure == "ambiguous") assets.Add(assets[0]!.DeepClone());
            else assets[0]!.AsObject().Remove("image");
            try { SessionPresentationFixture.Menu(manifest, menu); }
            catch (InvalidOperationException e)
            {
                Require(e.Message.Contains(failure == "missing-image" ? "Menu image was not extracted" : "absent or ambiguous") && e.Message.Contains("Rescan"), failure + " provides actionable menu error");
                continue;
            }
            throw new Exception(failure + " menu asset was accepted");
        }
    }

    private static (JsonNode Manifest, JsonNode Menu) MenuInputs(int titleSet)
    {
        var manifest = JsonNode.Parse("""
            {"disc":{"menuAssets":[{"id":"menu-1","titleSet":0,"firstSector":10,"lastSector":20,"image":"image.jpg","previewVideo":"menu.mp4","previewLoop":"loop.mp4"}],
            "videoManagerMenuVideo":{"width":720,"height":480,"aspectRatio":"4:3"},
            "titleSets":[{"number":1,"menuVideo":{"width":720,"height":576,"aspectRatio":"4:3"}}]}}
            """)!;
        var menu = JsonNode.Parse("""
            {"Vts":0,"ReportedVts":0,"Domain":1,"Pgc":1,"Cell":1,"Sector":10,"selectedButton":1,
            "navigation":{"Buttons":[{"Group":1,"Number":1,"X":10,"Y":20,"Width":1,"Height":2,"Up":3,"Down":4,"Left":5,"Right":6,"AutoAction":true},{"Group":2}]}}
            """)!;
        manifest["disc"]!["menuAssets"]![0]!["titleSet"] = titleSet;
        menu["Vts"] = titleSet;
        return (manifest, menu);
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
