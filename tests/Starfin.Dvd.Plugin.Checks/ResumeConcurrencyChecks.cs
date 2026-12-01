using Starfin.Dvd.Plugin.Configuration;
using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Playback;
using Starfin.Dvd.Plugin.Controllers;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

static class ResumeConcurrencyChecks
{
    public static Task Run(DvdSessionManager manager, DvdBookmarkStore store, DvdDisc disc,
        JsonElement checkpoint, ImportPaths paths, Guid user) =>
        new Scenarios(manager, store, disc, checkpoint, paths, user).Run();

    // Each scenario owns its pipe-peer fixture. Only assertion accounting is shared.
    private sealed class Scenarios(DvdSessionManager manager, DvdBookmarkStore store, DvdDisc disc,
        JsonElement checkpoint, ImportPaths paths, Guid user)
    {
        private int count;
        private void Check(bool value, string reason) { if (!value) throw new Exception(reason); count++; }
        private async Task Reject(Task task, string code)
        {
            try { await task; throw new Exception("Expected " + code); }
            catch (PlaybackException e) { Check(e.Code == code, "Expected " + code + ", received " + e.Code); }
        }

        public async Task Run()
        {
            await ProgressReportsReachPacingIndependentlyOfBookmarks();
            await StartupAcknowledgmentReleasesOnlyCurrentPlayback();
            await DiagnosticsRespectLiveToggleAndProtectSecrets();
            NativeFailureDetailsSurviveCleanup();
            EquivalentNativeStateRetainsRevisionAndAcknowledgesNavigation();
            EquivalentNativeMenusRetainRevisionUntilSelectionChanges();
            MenuTimingAndIdentityPublishRevisions();
            StillDeadlinePublishesRevision();
            await DuplicateStopWaitsForFinalCheckpoint();
            await RetirementReleasesRegistrationAndRejectsStartRetry();
            await StaleReportCannotStartCheckpoint();
            await StaleNavigationCannotSaveCheckpoint();
            await NavigationRevisionChangesWhileCheckpointIsPending();
            await LateCheckpointCannotOverwriteReplacement();
            await ContinuationRetainsLastValidResume();
            await FilterReplacementPreservesStateAndTimeoutBudget();
            await FilterAcknowledgmentsRemainPollableAfterTimeout();
            await ShaderReplacementPreservesPauseAndSelection();
            await ButtonReturnsResolvedNavigation();
            await ButtonIgnoresStaleNavigation();
            await ButtonTimeoutRemainsPollable();
            await ButtonWaitEndsWhenSessionStops();
            await MenuReportsPreserveNavigation();
            await MenuReportsRejectInvalidIdentity();
            await IdentifiedButtonSurvivesMenuStatusRevision();
            await IdentifiedMenuFilterSurvivesSelectionRevision();
            Console.WriteLine($"Resume concurrency checks passed: {count}");
        }

        private Fixture MenuFixture()
        {
            var f = new Fixture(manager, store, disc, paths, user);
            f.Set("State", "menu");
            f.Set("Menu", System.Text.Json.Nodes.JsonNode.Parse("{\"buttons\":[{\"id\":1}]}")!.AsObject());
            return f;
        }

        private void EquivalentNativeStateRetainsRevisionAndAcknowledgesNavigation()
        {
            using var f = new Fixture(manager, store, disc, paths, user);
            var state = new { state = "playing", generation = 1, playbackId = f.Playback, paused = false, hasMenuCheckpoint = true };
            f.Event(state);
            long revision = f.Get<long>("Revision");
            var changed = f.Get<DateTimeOffset>("Changed");
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Set("NavigationCompletion", (1L, completion));
            f.Event(state);
            Check(f.Get<long>("Revision") == revision && f.Get<DateTimeOffset>("Changed") == changed,
                "Equivalent native playback retains revision and transition timestamp");
            Check(completion.Task.IsCompletedSuccessfully, "Equivalent state still acknowledges pending navigation");
            f.Event(new { state = "playing", generation = 1, playbackId = f.Playback, paused = true, hasMenuCheckpoint = true });
            Check(f.Get<long>("Revision") == revision + 1, "Pause changes publish a revision even with the same state name");
            f.Event(new { state = "playing", generation = 0, playbackId = Guid.NewGuid() });
            Check(f.Get<long>("Revision") == revision + 1, "Stale native generations cannot publish revisions");
            f.Event(new { state = "playing", generation = 1, playbackId = Guid.NewGuid(), paused = true, hasMenuCheckpoint = true });
            Check(f.Get<long>("Revision") == revision + 2, "New playback identity publishes a revision");
        }

        private void EquivalentNativeMenusRetainRevisionUntilSelectionChanges()
        {
            var manifest = JsonSerializer.Deserialize<JsonElement>("""
                {"disc":{"menuAssets":[{"id":"menu-1","titleSet":0,"firstSector":10,"lastSector":20,"image":"menu.jpg"}],
                "videoManagerMenuVideo":{"width":720,"height":480,"aspectRatio":"4:3"}}}
                """);
            var menuDisc = new DvdDisc(disc.DiscId, disc.Name, disc.SourcePath, disc.SourceModifiedUtc,
                disc.SourceCurrent, disc.Generation, manifest, disc.OpenAsset);
            using var f = new Fixture(manager, store, menuDisc, paths, user);
            var instance = Guid.NewGuid();
            object State(int selectedButton) => new { state = "menu", generation = 1, menuInstance = instance,
                paused = false, hasMenuCheckpoint = true,
                menuContinuation = new { menuInstance = instance, state = "waitingForInput", selectionSequence = 0 },
                menu = new { Vts = 0, ReportedVts = 0, Domain = 1, Pgc = 1, Cell = 1, Sector = 10, selectedButton,
                    navigation = new { Buttons = new[] {
                        new { Group = 1, Number = 1, X = 10, Y = 20, Width = 100, Height = 40, Up = 1, Down = 2, Left = 1, Right = 2, AutoAction = false },
                        new { Group = 1, Number = 2, X = 120, Y = 20, Width = 100, Height = 40, Up = 1, Down = 2, Left = 1, Right = 2, AutoAction = false }
                    } } } };

            f.Event(State(1));
            long revision = f.Get<long>("Revision");
            var changed = f.Get<DateTimeOffset>("Changed");
            var firstMenu = f.Get<System.Text.Json.Nodes.JsonObject>("Menu");
            Check(firstMenu["selectedButton"]!.GetValue<int>() == 1 && firstMenu["buttons"]!.AsArray().Count == 2,
                "Native menu event projects its selected button and both selectable buttons");
            // Reconstruct through the real event boundary, after previous state is captured.
            f.Event(State(1));
            Check(!ReferenceEquals(firstMenu, f.Get<object>("Menu")), "Equivalent native event rebuilds the menu projection");
            Check(f.Get<long>("Revision") == revision && f.Get<DateTimeOffset>("Changed") == changed,
                "Equivalent reconstructed menu retains revision and transition timestamp");

            f.Event(State(2));
            Check(f.Get<System.Text.Json.Nodes.JsonObject>("Menu")["selectedButton"]!.GetValue<int>() == 2,
                "Changed native selection reaches the projected menu");
            Check(f.Get<long>("Revision") == revision + 1, "Changing only selectedButton publishes exactly one revision");
            changed = f.Get<DateTimeOffset>("Changed");
            f.Event(State(2));
            Check(f.Get<long>("Revision") == revision + 1 && f.Get<DateTimeOffset>("Changed") == changed,
                "Repeated selected menu retains revision and transition timestamp");
        }

        private void MenuTimingAndIdentityPublishRevisions()
        {
            using var f = MenuFixture();
            var instance = Guid.NewGuid(); var timer = Guid.NewGuid();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            object State(Guid menu, DateTimeOffset expires, long sequence) => new { state = "menu", generation = 1, menuInstance = menu,
                automaticContinuation = new { timerId = timer, expiresUtc = expires },
                menuContinuation = new { menuInstance = menu, state = "scheduled", selectionSequence = sequence } };
            f.Event(State(instance, deadline, 0));
            long revision = f.Get<long>("Revision");
            f.Event(State(instance, deadline, 0));
            Check(f.Get<long>("Revision") == revision, "Equivalent menu timing retains revision");
            f.Event(State(instance, deadline.AddSeconds(1), 0));
            Check(f.Get<long>("Revision") == ++revision, "A changed timer deadline publishes a revision");
            f.Event(State(instance, deadline.AddSeconds(1), 1));
            Check(f.Get<long>("Revision") == ++revision, "Selection acknowledgment publishes a revision");
            f.Event(State(Guid.NewGuid(), deadline.AddSeconds(1), 0));
            Check(f.Get<long>("Revision") == ++revision, "New authored menu identity publishes despite identical artwork");
        }

        private void StillDeadlinePublishesRevision()
        {
            using var f = new Fixture(manager, store, disc, paths, user);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            f.Event(new { state = "still", generation = 1, seconds = 10, expiresUtc = deadline });
            long revision = f.Get<long>("Revision");
            f.Event(new { state = "still", generation = 1, seconds = 10, expiresUtc = deadline });
            Check(f.Get<long>("Revision") == revision, "Duplicate still event retains revision");
            f.Event(new { state = "still", generation = 1, seconds = 10, expiresUtc = deadline.AddSeconds(1) });
            Check(f.Get<long>("Revision") == revision + 1, "Changed still deadline publishes a revision");
        }

        private static DvdSessionCommand Button(Fixture f) => new()
        {
            RequestId = Guid.NewGuid(), Action = "button", Button = 1, Revision = f.Get<long>("Revision")
        };

        private async Task MenuReportsPreserveNavigation()
        {
            using var f = MenuFixture();
            await f.WaitForPeerReady();
            var instance = Guid.NewGuid(); f.Set("MenuInstance", instance);
            var command = new DvdSessionCommand { RequestId = Guid.NewGuid(), Action = "menuState", MenuInstance = instance,
                MenuSequence = 2, Button = 1, PositionSeconds = 0.4, Revision = -1 };
            long revision = f.Get<long>("Revision"), generation = f.Get<long>("NativeGeneration");
            var snapshot = JsonSerializer.SerializeToElement(await f.Send(command));
            var sent = await f.ReadRequest();
            Check(sent.GetProperty("menuInstance").GetGuid() == instance && sent.GetProperty("menuSequence").GetInt64() == 2 &&
                sent.GetProperty("positionSeconds").GetDouble() == 0.4, "Menu report preserves instance, sequence and presentation elapsed time");
            Check(snapshot.GetProperty("state").GetString() == "menu" && f.Get<long>("NativeGeneration") == generation &&
                f.Get<long>("Revision") == revision, "Selection reports do not navigate or invalidate current native work");
            await f.Send(command);
            Check(f.Get<long>("Revision") == revision, "Duplicate report is accepted without navigation");
        }

        private async Task IdentifiedMenuFilterSurvivesSelectionRevision()
        {
            using var f = MenuFixture();
            await f.WaitForPeerReady();
            var instance = Guid.NewGuid(); f.Set("MenuInstance", instance);
            f.Set("Playback", null!); f.Set("CheckpointEligible", false); f.Set("SelectedFilter", "mono");
            DvdSessionCommand Select(Guid? menu) => new() { RequestId = Guid.NewGuid(), Action = "setFilter",
                FilterId = "none", MenuInstance = menu, Revision = -1 };
            await Reject(f.Send(Select(Guid.NewGuid())), "stale-menu");
            await Reject(f.Send(Select(null)), "stale-revision");
            var mixed = Select(instance); mixed.PlaybackId = Guid.NewGuid();
            await Reject(f.Send(mixed), "stale-menu");
            var command = Select(instance);
            var result = f.Send(command);
            await f.ReadRequest();
            f.Event(new { signal = "filterResult", requestId = command.RequestId, generation = 1,
                accepted = true, filterId = "none", restart = false });
            var snapshot = JsonSerializer.SerializeToElement(await result);
            Check(snapshot.GetProperty("state").GetString() == "menu" && f.Get<string>("SelectedFilter") == "none",
                "Menu filter choice survives a selection revision without starting playback");
            Check(f.Get<long>("NativeGeneration") == 1, "Menu filter choice retains the current native generation");
        }

        private async Task MenuReportsRejectInvalidIdentity()
        {
            using var f = MenuFixture();
            var instance = Guid.NewGuid(); f.Set("MenuInstance", instance);
            DvdSessionCommand Report() => new() { RequestId = Guid.NewGuid(), Action = "menuState", MenuInstance = instance, MenuSequence = 1, Button = 1 };
            var stale = Report(); stale.MenuInstance = Guid.NewGuid();
            await Reject(f.Send(stale), "stale-menu");
            var sequence = Report(); sequence.MenuSequence = 0;
            await Reject(f.Send(sequence), "invalid-menu-sequence");
            var button = Report(); button.Button = 2;
            await Reject(f.Send(button), "invalid-button");
            var elapsed = Report(); elapsed.PositionSeconds = -1;
            await Reject(f.Send(elapsed), "invalid-position");
            f.Set("State", "starting");
            await Reject(f.Send(Report()), "stale-menu");
        }

        private async Task IdentifiedButtonSurvivesMenuStatusRevision()
        {
            using var f = MenuFixture();
            await f.WaitForPeerReady();
            var instance = Guid.NewGuid(); f.Set("MenuInstance", instance);
            var button = Button(f); button.MenuInstance = instance; button.Revision = -1;
            var result = f.Send(button);
            var sent = await f.ReadRequest();
            Check(sent.GetProperty("menuInstance").GetGuid() == instance, "Activation retains the menu shown to the viewer");
            f.Event(new { state = "preparingPlayback", generation = 2, playbackId = Guid.NewGuid(), domain = 2 });
            Check(JsonSerializer.SerializeToElement(await result).GetProperty("state").GetString() == "preparingPlayback",
                "Harmless selection/timer revisions do not discard OK on the same menu");
        }

        private async Task ButtonReturnsResolvedNavigation()
        {
            foreach (string outcome in new[] { "preparingPlayback", "menu", "still", "failed" })
            {
                using var f = MenuFixture();
                await f.WaitForPeerReady();
                var command = Button(f);
                var result = f.Send(command);
                await f.ReadRequest();
                Check(!result.IsCompleted, "Button waits for native navigation, not its starting acknowledgment");
                f.Event(new { state = outcome, generation = 2, playbackId = Guid.NewGuid(), domain = 2,
                    seconds = 5, expiresUtc = DateTimeOffset.UtcNow.AddSeconds(5) });
                var snapshot = JsonSerializer.SerializeToElement(await result);
                Check(snapshot.GetProperty("state").GetString() == outcome, "Button returns authoritative " + outcome);
                Check(f.Get<object?>("NavigationCompletion") is null, "Navigation waiter is released after acknowledgment");
                if (outcome != "failed")
                    Check(JsonSerializer.SerializeToElement(await f.Send(command)).GetProperty("revision").GetInt64() == snapshot.GetProperty("revision").GetInt64(),
                        "Duplicate button returns snapshot without activating again");
            }
        }

        private async Task ButtonIgnoresStaleNavigation()
        {
            using var f = MenuFixture();
            await f.WaitForPeerReady();
            var result = f.Send(Button(f));
            await f.ReadRequest();
            f.Event(new { state = "menu", generation = 1 });
            f.Event(new { state = "starting", generation = 2 });
            Check(!result.IsCompleted && f.Get<string>("State") == "starting", "Old generation and starting do not resolve button intent");
            f.Event(new { state = "preparingPlayback", generation = 2, playbackId = Guid.NewGuid(), domain = 2 });
            Check(JsonSerializer.SerializeToElement(await result).GetProperty("state").GetString() == "preparingPlayback", "Current navigation resolves the button wait");
        }

        private async Task ButtonTimeoutRemainsPollable()
        {
            using var f = MenuFixture();
            await f.WaitForPeerReady();
            var result = f.Send(Button(f));
            await f.ReadRequest();
            var snapshot = JsonSerializer.SerializeToElement(await result.WaitAsync(TimeSpan.FromSeconds(3)));
            Check(snapshot.GetProperty("state").GetString() == "starting", "Slow navigation returns starting without claiming content");
            Check(f.Get<object?>("NavigationCompletion") is null, "Timeout releases the navigation waiter");
            f.Event(new { state = "preparingPlayback", generation = 2, playbackId = Guid.NewGuid(), domain = 2 });
            Check(f.Get<string>("State") == "preparingPlayback", "Late result remains available to status polling");
        }

        private async Task ButtonWaitEndsWhenSessionStops()
        {
            using var f = MenuFixture();
            await f.WaitForPeerReady();
            var result = f.Send(Button(f));
            await f.ReadRequest();
            manager.Stop("resume-check", disc.DiscId, f.Id);
            await Reject(result, "session-ended");
            Check(f.Get<object?>("NavigationCompletion") is null, "Stopping releases the navigation waiter");
        }

        private async Task ProgressReportsReachPacingIndependentlyOfBookmarks()
        {
            foreach (string pacingFilter in new[] { "none", "grain" })
            using (var f = new Fixture(manager, store, disc, paths, user))
            {
                f.Set("SelectedFilter", pacingFilter); f.Set("LastSavedPosition", 0d);
                var progress = f.Request("progress", 1);
                await f.Send(progress);
                var forwarded = await f.ReadRequest(includeBuffer: true);
                Check(forwarded.GetProperty("action").GetString() == "bufferPosition" && forwarded.GetProperty("positionSeconds").GetDouble() == 1,
                    "Pacing receives reports skipped by bookmark save interval");
                await f.Send(progress); // An idempotent retry must not forward twice.
                f.Set("UserId", Guid.Empty);
                await f.Send(f.Request("progress", 5));
                forwarded = await f.ReadRequest(includeBuffer: true);
                Check(forwarded.GetProperty("positionSeconds").GetDouble() == 5, "Pacing works without bookmark eligibility and ignores duplicate commands");
                var old = f.Request("progress", 8); old.PlaybackId = Guid.NewGuid();
                await Reject(f.Send(old), "stale-playback");
                await f.Send(f.Request("progress", 10));
                Check((await f.ReadRequest(includeBuffer: true)).GetProperty("positionSeconds").GetDouble() == 10, "Old playback reports never reach pacing");
            }
        }

        private async Task StartupAcknowledgmentReleasesOnlyCurrentPlayback()
        {
            foreach (string filter in new[] { "none", "grain" })
            using (var f = new Fixture(manager, store, disc, paths, user))
            {
                f.Set("SelectedFilter", filter); f.Set("UserId", Guid.Empty);
                string directory = Path.Combine(f.Get<string>("Directory"), f.Playback.ToString("N"));
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "index.m3u8"), SessionPlaylistChecks.Playlist(15, false));
                string Playlist() => System.Text.Encoding.UTF8.GetString(manager.Media("resume-check", disc.DiscId, f.Id, f.Playback, "index.m3u8").Data);
                Check(Playlist() == SessionPlaylistChecks.Playlist(3, false), filter + " pins startup before acknowledgment");
                await f.Send(f.Request("progress", 0));
                Check(!(await f.ReadRequest(true)).GetProperty("started").GetBoolean() && Playlist() == SessionPlaylistChecks.Playlist(3, false), "Progress does not acknowledge startup");
                var started = f.Request("started", null);
                await f.Send(started);
                Check((await f.ReadRequest(true)).GetProperty("started").GetBoolean(), "Started reaches native buffer without bookmark eligibility");
                Check(Playlist() == SessionPlaylistChecks.Playlist(15, false), filter + " acknowledgment releases playlist");
                await f.Send(started);
                Guid old = f.Playback;
                f.Set("Playback", Guid.NewGuid());
                string replacement = Path.Combine(f.Get<string>("Directory"), f.Playback.ToString("N"));
                Directory.CreateDirectory(replacement);
                File.WriteAllText(Path.Combine(replacement, "index.m3u8"), SessionPlaylistChecks.Playlist(5, false));
                var stale = f.Request("started", null); stale.PlaybackId = old;
                await Reject(f.Send(stale), "stale-playback");
                Check(Playlist() == SessionPlaylistChecks.Playlist(3, false), "Replacement cannot inherit old acknowledgment");
                f.Set("Paused", true);
                await f.Send(f.Request("started", null));
                Check((await f.ReadRequest(true)).GetProperty("playbackId").GetGuid() == f.Playback, "Duplicate and stale starts do not forward extra acknowledgments");
                Check(Playlist() == SessionPlaylistChecks.Playlist(5, false) && f.Get<bool>("Paused"), "Paused replacement releases startup without unpausing");
            }
        }

        private void NativeFailureDetailsSurviveCleanup()
        {
            var logField = typeof(DvdSessionManager).GetField("log", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var previousLog = logField.GetValue(manager);
            var capture = new DiagnosticLogger();
            var failureLog = new OperationLog(paths, capture, () => false);
            logField.SetValue(manager, failureLog);
            try
            {
                using var f = new Fixture(manager, store, disc, paths, user);
                f.Set("LastDiagnostic", "DVD reader diagnostic\nsecond line");
                f.Event(new { state = "failed", generation = 0, error = "Stale failure" });
                Check(capture.Messages.Count == 0, "Stale native failures are not logged");
                f.Event(new { state = "failed", generation = 1, error = "Unable to open DVD menu", errorCode = "native-start-failed" });
                Check(f.Get<bool>("ResourcesReleased"), "Native failure still releases session resources");
                string line = failureLog.Read(null).Lines.Single(x => x.Contains($"DVD session {f.Id}: failed;"));
                Check(line.Contains(" | ERROR | ") && line.Contains(disc.DiscId), "Native failure persists severity and disc context with diagnostics disabled");
                using var detail = JsonDocument.Parse(line[(line.IndexOf("failed; ", StringComparison.Ordinal) + 8)..]);
                Check(detail.RootElement.GetProperty("error").GetString() == "Unable to open DVD menu"
                    && detail.RootElement.GetProperty("errorCode").GetString() == "native-start-failed"
                    && detail.RootElement.GetProperty("stderrTail").GetString() == "DVD reader diagnostic\nsecond line",
                    "Native error message, code and available stderr survive cleanup in the operation log");
                Check(capture.Messages.Single().Contains("native-start-failed") &&
                    capture.Levels.Single() == Microsoft.Extensions.Logging.LogLevel.Error,
                    "Jellyfin receives native failure details at error severity");
            }
            finally { logField.SetValue(manager, previousLog); }
        }

        private async Task DiagnosticsRespectLiveToggleAndProtectSecrets()
        {
            var logField = typeof(DvdSessionManager).GetField("log", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var previousLog = logField.GetValue(manager);
            bool diagnosticsEnabled = false;
            var capture = new DiagnosticLogger();
            var diagnosticLog = new OperationLog(paths, capture, () => diagnosticsEnabled);
            logField.SetValue(manager, diagnosticLog);
            try
            {
                using var f = new Fixture(manager, store, disc, paths, user);
                var bufferLog = typeof(DvdSessionManager).GetMethod("LogBufferDiagnostic", BindingFlags.Instance | BindingFlags.NonPublic)!;
                bufferLog.Invoke(manager, [f.Session, "DVD buffer diagnostic: disabled sentinel"]);
                Check(capture.Messages.Count == 0, "Buffer diagnostics respect disabled toggle");
                diagnosticsEnabled = true;
                bufferLog.Invoke(manager, [f.Session, "DVD buffer diagnostic: enabled sentinel"]);
                Check(capture.Messages.Any(m => m.Contains("enabled sentinel")), "Buffer diagnostics observe live toggle");
                capture.Messages.Clear(); diagnosticsEnabled = false;
                var controller = new DvdSessionController(manager) { ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
                    { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() } };
                var media = controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "index.m3u8");
                Check(media is Microsoft.AspNetCore.Mvc.UnauthorizedResult && capture.Messages.Count == 0, "Diagnostics disabled preserves HLS rejection without verbose logging");
                diagnosticsEnabled = true;
                controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "index.m3u8");
                Check(capture.Messages.Any(m => m.Contains("hls-request") && m.Contains("401")), "HLS status logged when diagnostics enabled");
                const string token = "diagnostic-test-token";
                f.Set("Owner", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))));
                controller.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                    [new System.Security.Claims.Claim("Jellyfin-Token", token)], "test"));
                string mediaDirectory = Path.Combine(f.Get<string>("Directory"), f.Playback.ToString("N"));
                Directory.CreateDirectory(mediaDirectory);
                File.WriteAllBytes(Path.Combine(mediaDirectory, "segment-1.ts"), new byte[2048]);
                File.WriteAllText(Path.Combine(mediaDirectory, "index.m3u8"), "#EXTM3U\n");
                Check(controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "segment-1.ts") is Microsoft.AspNetCore.Mvc.FileContentResult,
                    "Diagnostic HLS segment retains its response");
                Check(controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "index.m3u8") is Microsoft.AspNetCore.Mvc.FileContentResult,
                    "Diagnostic HLS playlist retains its response");
                Check(controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "segment-999.ts") is Microsoft.AspNetCore.Mvc.ObjectResult { StatusCode: 503 },
                    "Diagnostic missing media retains retry status");
                Check(capture.Messages.All(m => !m.Contains(token)), "HLS authentication token excluded");
                f.Set("Owner", "resume-check");
                Check(capture.Messages.Any(m => m.Contains("response-prepared") && m.Contains("2048")), "HLS log identifies prepared bytes without claiming delivery");
                f.Set("LastSavedPosition", 0d);
                var throttled = f.Request("progress", 1);
                await f.Send(throttled);
                await f.Send(throttled);
                Check(capture.Messages.Any(m => m.Contains("skipped-save-interval")) && capture.Messages.Any(m => m.Contains("duplicate")), "Throttled and duplicate reports explained");
                var save = f.Request("progress", 20);
                var pending = f.Send(save); await f.ReadRequest(); f.Reply(save, checkpoint); await pending;
                Check(capture.Messages.Any(m => m.Contains("\"outcome\":\"saved\"") &&
                    m.Contains("\"rawStreamMinusSavedPgcSeconds\":-3251.3") && m.Contains("\"titleTimelineStatus\":")),
                    "Resume diagnostics retain signed raw clock difference and timeline context without treating different origins as an error");
                Check(capture.Messages.Any(m => m.Contains("\"outcome\":\"saved\"") && m.Contains("3271.3") && m.Contains("reportedStreamPositionSeconds\":20")), "Saved DVD position distinguished from reported stream position");
                var rejected = f.Request("progress", 40);
                pending = f.Send(rejected); await f.ReadRequest(); f.Reply(rejected, null); await pending;
                Check(capture.Messages.Any(m => m.Contains("\"outcome\":\"unavailable\"")), "Unavailable checkpoint logged");
                var timeout = f.Request("progress", 60);
                pending = f.Send(timeout); await f.ReadRequest(); await pending;
                Check(capture.Messages.Any(m => m.Contains("timed-out")), "Checkpoint timeout logged");
                var stale = f.Request("progress", 70); stale.PlaybackId = Guid.NewGuid();
                await Reject(f.Send(stale), "stale-playback");
                Check(capture.Messages.Any(m => m.Contains("stale-playback")), "Stale playback report logged");
                Check(capture.Messages.All(m => !m.Contains("resume-check") && !m.Contains(Convert.ToBase64String(checkpoint.GetProperty("Native").GetBytesFromBase64()))), "Diagnostics exclude owner token and native checkpoint payload");
                diagnosticsEnabled = false;
                int before = capture.Messages.Count;
                await f.Send(f.Request("progress", 21));
                manager.LogMediaRequest(Guid.Parse(disc.DiscId), f.Id, f.Playback, "segment-2.ts", 200, 2048, 1);
                Check(capture.Messages.Count == before, "Disabling diagnostics affects the active session immediately");
                Check(diagnosticLog.Read(null, 500).Lines.Any(l => l.Contains("hls-request")), "Diagnostics also reach plugin operation log");
            }
            finally { logField.SetValue(manager, previousLog); }
        }

        private async Task DuplicateStopWaitsForFinalCheckpoint()
        {
            // Hold the helper reply so the duplicate really overlaps the final save.
            using (var f = new Fixture(manager, store, disc, paths, user))
            {
                var command = f.Request("stop", 16);
                var first = f.Send(command);
                await f.ReadRequest();
                var duplicate = f.Send(command);
                var conflict = f.Send(new DvdSessionCommand { RequestId = command.RequestId,
                    Action = "stop", PlaybackId = f.Playback, PositionSeconds = 32 });
                Check(!duplicate.IsCompleted && !conflict.IsCompleted && !f.Get<bool>("ResourcesReleased"),
                    "Overlapping retries cannot tear down an outstanding final save");
                f.Reply(command, checkpoint);
                await Task.WhenAll(first, duplicate).WaitAsync(TimeSpan.FromSeconds(5));
                await Reject(conflict, "request-id-conflict");
                Check(f.Get<bool>("ResourcesReleased") && store.Load(user, disc).HasValue,
                    "Final checkpoint survives stop and its duplicate");
                Check(f.Get<double>("LastSavedPosition") == 16, "Conflicting retry cannot save a different position");
            }
        }

        private async Task RetirementReleasesRegistrationAndRejectsStartRetry()
        {
            using var f = new Fixture(manager, store, disc, paths, user);
            var registryLock = typeof(DvdSessionManager).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
            var sessionLock = f.Get<object>("Sync");
            Task stop;
            lock (registryLock)
            {
                stop = Task.Run(() => manager.Stop("resume-check", disc.DiscId, f.Id));
                Check(SpinWait.SpinUntil(() =>
                {
                    if (!Monitor.TryEnter(sessionLock)) return true;
                    Monitor.Exit(sessionLock);
                    return stop.IsCompleted;
                }, TimeSpan.FromSeconds(5)), "Stop reaches the retirement boundary");
                Check(!stop.IsCompleted && !f.Get<bool>("ResourcesReleased"),
                    "Stop cannot unpublish or release a session while a start reservation owns the registry lock");
            }
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            await Reject(Task.Run(() => manager.Start("resume-check", disc.DiscId, f.Id, user)), "session-expired");
        }

        private async Task StaleReportCannotStartCheckpoint()
        {
            using (var f = new Fixture(manager, store, disc, paths, user))
            {
                var stale = f.Request("progress", 20);
                f.Set("Playback", Guid.NewGuid());
                // Exercise the second lock directly: validation happened for the old
                // stream, then a native event replaced it before saving could begin.
                var save = (Task)typeof(DvdSessionManager).GetMethod("SaveBookmarkAndExecute", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(manager, [f.Session, "resume-check", disc.DiscId, f.Id, stale])!;
                await Reject(save, "stale-playback");
                Check(f.Get<Dictionary<Guid, TaskCompletionSource<JsonElement?>>>("CheckpointRequests").Count == 0,
                    "Stale report never requests a checkpoint for replacement playback");
            }
        }

        private async Task StaleNavigationCannotSaveCheckpoint()
        {
            using var f = new Fixture(manager, store, disc, paths, user);
            var command = f.Request("menu", 20);
            command.Revision = f.Get<long>("Revision") - 1;
            var rejected = f.Send(command);
            Check(rejected.IsCompleted, "Stale revision is rejected before requesting the helper checkpoint");
            await Reject(rejected, "stale-revision");
            Check(f.Get<double>("LastSavedPosition") == -15, "Rejected navigation leaves progress unchanged");
        }

        private async Task NavigationRevisionChangesWhileCheckpointIsPending()
        {
            using var f = new Fixture(manager, store, disc, paths, user);
            var command = f.Request("returnToLastMenu", 20);
            command.Revision = f.Get<long>("Revision");
            var pending = f.Send(command);
            Check((await f.ReadRequest()).GetProperty("action").GetString() == "checkpoint",
                "Current navigation requests the final checkpoint");
            f.Event(new { signal = "filterApplied", generation = 1, playbackId = f.Playback, filterId = "none", positionSeconds = 0 });
            f.Reply(command, checkpoint);
            await Reject(pending, "stale-revision");
            Check(f.Get<double>("LastSavedPosition") == -15, "A revision change during the checkpoint wait prevents the write");
        }

        private async Task LateCheckpointCannotOverwriteReplacement()
        {
            using (var f = new Fixture(manager, store, disc, paths, user))
            {
                store.Save(user, disc, f.Id, f.Playback, checkpoint, true);
                var old = f.Request("progress", 20);
                var pending = f.Send(old);
                await f.ReadRequest();
                f.Set("Playback", Guid.NewGuid());
                // A late helper response must not overwrite progress after navigation.
                f.Get<Dictionary<Guid, TaskCompletionSource<JsonElement?>>>("CheckpointRequests")[old.RequestId]
                    .SetResult(checkpoint);
                await Reject(pending, "stale-playback");
                Check(f.Get<double>("LastSavedPosition") == -15, "Late response is discarded after playback replacement");
            }
        }

        private async Task ContinuationRetainsLastValidResume()
        {
            using (var f = new Fixture(manager, store, disc, paths, user))
            {
                store.Save(user, disc, f.Id, f.Playback, checkpoint, true);
                // Actual completion marks a new native transport unit as continuation.
                f.Set("State", "awaitingCompletion");
                await f.Send(f.Request("complete", null));
                await f.ReadRequest();
                var next = Guid.NewGuid();
                f.Event(new { state = "preparingPlayback", playbackId = next, generation = 2, domain = 2 });
                f.Event(new { state = "playing", playbackId = next, generation = 2 });
                var started = f.Request("started", 0);
                var pending = f.Send(started);
                await f.ReadRequest();
                Check(store.Load(user, disc).HasValue, "Automatic unit transition retains prior checkpoint while saving");
                f.Reply(started, null);
                await pending;
                Check(store.Load(user, disc).HasValue, "Unmappable continuation retains previous valid resume");
                var progress = f.Request("progress", 15);
                pending = f.Send(progress);
                await f.ReadRequest();
                f.Reply(progress, checkpoint);
                await pending;
                Check(f.Get<double>("LastSavedPosition") == 15, "Continuation can replace progress once mapping is valid");
            }
        }

        private async Task FilterReplacementPreservesStateAndTimeoutBudget()
        {
            using (var f = new Fixture(manager, store, disc, paths, user))
            {
                DvdSessionCommand Select(string id, double? position = 20) => new() {
                    RequestId = Guid.NewGuid(), Action = "setFilter", FilterId = id,
                    Revision = f.Get<long>("Revision"), PlaybackId = f.Playback, PositionSeconds = position };
                var capabilityField = typeof(DvdSessionManager).GetField("filterCapabilities", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var realCapabilities = capabilityField.GetValue(manager);
                using var unavailable = new DvdFilterCapabilities(_ => Task.FromResult(new FilterProbeResult(false, "Unavailable", "fixture")), _ => { }, TimeProvider.System);
                await FilterCapabilityChecks.Completed(unavailable);
                using var checking = new DvdFilterCapabilities(async token => { await Task.Delay(30000, token); return new(true, "", ""); }, _ => { }, TimeProvider.System);
                try
                {
                    capabilityField.SetValue(manager, unavailable);
                    await Reject(f.Send(Select("grain")), "filters-unavailable");
                    await f.Send(Select("none"));
                    Check(f.Get<string>("State") == "playing" && f.Get<string>("SelectedFilter") == "none", "Unavailable shader request retains stream; None stays selectable");
                    capabilityField.SetValue(manager, checking);
                    await Reject(f.Send(Select("grain")), "filters-checking");
                    await f.Send(Select("none"));
                    // Admission precedes helper availability and session reservation.
                    await Reject(Task.Run(() => manager.Start("resume-check", disc.DiscId, Guid.NewGuid(), user, filterId: "grain")), "filters-checking");
                    capabilityField.SetValue(manager, unavailable);
                    await Reject(Task.Run(() => manager.Start("resume-check", disc.DiscId, Guid.NewGuid(), user, filterId: "grain")), "filters-unavailable");
                    f.Set("SelectedFilter", "grain");
                    await f.Send(Select("grain")); // An existing selection is a no-op, not a new probe requirement.
                    var disable = Select("none");
                    var disableTask = f.Send(disable); await f.ReadRequest();
                    f.Event(new { signal = "filterResult", requestId = disable.RequestId, generation = 1, accepted = false, reason = "filter-checkpoint-unavailable" });
                    await Reject(disableTask, "filter-checkpoint-unavailable"); // None reached native validation despite unavailable Vulkan.
                    f.Set("SelectedFilter", "none");
                }
                finally { capabilityField.SetValue(manager, realCapabilities); await checking.StopAsync(default); }
                await Reject(f.Send(Select("unknown")), "invalid-filter");
                await Reject(f.Send(Select("grain", null)), "invalid-position");
                var command = Select("grain");
                var task = f.Send(command); await f.ReadRequest();
                f.Event(new { signal = "filterResult", requestId = command.RequestId, generation = 1, accepted = false, reason = "filter-checkpoint-unavailable" });
                await Reject(task, "filter-checkpoint-unavailable");
                Check(f.Get<string>("SelectedFilter") == "none" && f.Get<string>("State") == "playing", "Unavailable checkpoint retains existing playback and filter");
                f.Set("Paused", true);
                command = Select("grain"); task = f.Send(command); await f.ReadRequest();
                f.Set("Changed", DateTimeOffset.UtcNow.AddMinutes(-2));
                var restartAcceptedAt = DateTimeOffset.UtcNow;
                f.Event(new { signal = "filterResult", requestId = command.RequestId, generation = 1, accepted = true, restart = true, nextGeneration = 2 });
                await task;
                f.Sweep(); // No subsequent native state event has refreshed the startup clock yet.
                Check(f.Get<DateTimeOffset>("Changed") >= restartAcceptedAt && f.Get<string>("State") == "starting"
                    && !f.Get<bool>("ResourcesReleased") && f.Get<bool>("Paused"),
                    "Filter restart gets a fresh timeout budget and survives immediate maintenance while paused");
                Check(f.Get<Guid?>("Playback") == null && f.Get<long>("NativeGeneration") == 2 && f.Get<bool>("Paused"), "Resolution switch replaces playback generation and preserves pause");
                await f.Send(command); // Idempotent even though playback was replaced.
                var next = Guid.NewGuid();
                f.Event(new { state = "preparingPlayback", playbackId = next, generation = 2, domain = 2, paused = true });
                f.Event(new { state = "playing", playbackId = next, generation = 2, paused = true });
                f.Event(new { signal = "filterApplied", playbackId = next, generation = 2, filterId = "grain", positionSeconds = 0d });
                await Reject(f.Send(Select("mono", null)), "invalid-position");
                command = Select("mono", 2); task = f.Send(command); await f.ReadRequest();
                f.Event(new { signal = "filterResult", requestId = command.RequestId, generation = 2, accepted = true, restart = true, nextGeneration = 3 });
                await task;
                Check(f.Get<Guid?>("Playback") is null && f.Get<string>("SelectedFilter") == "mono" && f.Get<string?>("AppliedFilter") is null, "Shader selection starts replacement playback");
                next = Guid.NewGuid();
                f.Event(new { state = "preparingPlayback", playbackId = next, generation = 3, domain = 2, paused = true });
                f.Event(new { signal = "filterApplied", playbackId = next, generation = 2, filterId = "saturation", positionSeconds = 1d });
                Check(f.Get<string?>("AppliedFilter") is null, "Old-generation application cannot change current filter");
                f.Event(new { signal = "filterApplied", playbackId = next, generation = 3, filterId = "mono", positionSeconds = 0d });
                Check(f.Get<string>("AppliedFilter") == "mono" && f.Get<double?>("FilterPosition") == 0, "Application reports replacement output timeline position");
                command = Select("none"); task = f.Send(command); await f.ReadRequest();
                f.Event(new { signal = "filterResult", requestId = command.RequestId, generation = 3, accepted = true, restart = true, nextGeneration = 4 });
                await task;
                Check(f.Get<string>("SelectedFilter") == "none" && f.Get<long>("NativeGeneration") == 4, "Disabling shader replaces the resolution too");
                f.Set("Changed", DateTimeOffset.UtcNow.AddSeconds(-46));
                f.Sweep();
                Check(f.Get<string>("State") == "failed" && f.Get<bool>("ResourcesReleased")
                    && f.Get<string>("Error") == "DVD session startup timed out.",
                    "A genuinely stalled filter replacement still fails after the existing 45-second timeout");
            }
        }

        private async Task FilterAcknowledgmentsRemainPollableAfterTimeout()
        {
            using (var f = new Fixture(manager, store, disc, paths, user))
            {
                JsonElement Snapshot() => JsonSerializer.SerializeToElement(manager.Status("resume-check", disc.DiscId, f.Id),
                    new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
                JsonElement Change() => Snapshot().GetProperty("filterChange");
                DvdSessionCommand Select(string id) => new() { RequestId = Guid.NewGuid(), Action = "setFilter", FilterId = id,
                    Revision = f.Get<long>("Revision"), PlaybackId = f.Playback, PositionSeconds = 2 };
                Check(Change().ValueKind == JsonValueKind.Null, "No filter command has an explicit null acknowledgment");
                f.Set("SelectedFilter", "grain"); f.Set("AppliedFilter", "grain");
                foreach (bool accept in new[] { true, false })
                {
                    f.Set("AppliedFilter", f.Get<string>("SelectedFilter"));
                    var command = Select(accept ? "mono" : "newpixie");
                    var task = f.Send(command); await f.ReadRequest();
                    long pendingRevision = f.Get<long>("Revision");
                    Check(Change().GetProperty("requestId").GetGuid() == command.RequestId && Change().GetProperty("state").GetString() == "pending"
                        && Change().GetProperty("errorCode").ValueKind == JsonValueKind.Null && Change().GetProperty("message").ValueKind == JsonValueKind.Null,
                        "Outstanding command is pollable with stable nullable fields");
                    Check(!Snapshot().GetProperty("filter").GetProperty("pending").GetBoolean(), "Rendering and command acknowledgment have independent pending states");
                    await Reject(task, "filter-change-pending"); // Exercise the real 10-second HTTP acknowledgment timeout.
                    Check(Change().GetProperty("state").GetString() == "pending", "Timeout does not falsely complete the command");
                    await Reject(f.Send(command), "filter-change-pending");
                    await Reject(f.Send(Select("saturation")), "filter-change-pending");
                    Check(Change().GetProperty("requestId").GetGuid() == command.RequestId, "Blocked requests cannot overwrite outstanding acknowledgment");
                    f.Event(new { signal = "filterResult", requestId = Guid.NewGuid(), generation = 1, accepted = true, restart = false });
                    f.Event(new { signal = "filterResult", requestId = command.RequestId, generation = 0, accepted = true, restart = false });
                    Check(Change().GetProperty("state").GetString() == "pending", "Unrelated or stale helper replies are ignored");
                    f.Event(new { signal = "filterResult", requestId = command.RequestId, generation = 1, accepted = accept, restart = false, reason = "filter-checkpoint-unavailable" });
                    Check(Change().GetProperty("state").GetString() == (accept ? "accepted" : "rejected") && f.Get<long>("Revision") > pendingRevision,
                        "Late acceptance or rejection advances session revision and remains pollable");
                    if (accept)
                    {
                        await f.Send(command);
                        Check(Snapshot().GetProperty("filter").GetProperty("pending").GetBoolean(), "Acceptance does not imply rendered frames have changed");
                    }
                    else
                    {
                        Check(Change().GetProperty("errorCode").GetString() == "filter-checkpoint-unavailable" && !string.IsNullOrWhiteSpace(Change().GetProperty("message").GetString()), "Late rejection exposes actionable error details");
                        await Reject(f.Send(command), "filter-checkpoint-unavailable");
                        Check(f.Get<string>("SelectedFilter") == "mono", "Late rejection retains selection");
                    }
                    string terminal = Change().GetRawText();
                    f.Event(new { signal = "filterApplied", playbackId = f.Playback, generation = 1, filterId = "mono", positionSeconds = 4 });
                    Check(Change().GetRawText() == terminal, "Rendering notifications do not erase command outcome");
                }
                var same = Select("mono"); await f.Send(same);
                Check(Change().GetProperty("requestId").GetGuid() == same.RequestId && Change().GetProperty("state").GetString() == "accepted", "Same-filter no-op exposes acceptance");
                var ending = Select("grain"); var pending = f.Send(ending); await f.ReadRequest();
                f.Event(new { state = "failed", generation = 1, error = "Injected helper failure" });
                await Reject(pending, "session-ended");
                Check(Change().GetProperty("requestId").GetGuid() == ending.RequestId && Change().GetProperty("errorCode").GetString() == "session-ended", "Terminal session resolves outstanding filter command");
            }
        }

        private async Task ShaderReplacementPreservesPauseAndSelection()
        {
            using (var f = new Fixture(manager, store, disc, paths, user))
            {
                f.Set("SelectedFilter", "grain"); f.Set("AppliedFilter", "grain"); f.Set("Paused", true);
                DvdSessionCommand Replace(double? position) => new() { RequestId = Guid.NewGuid(), Action = "setFilter", FilterId = "mono",
                    Revision = f.Get<long>("Revision"), PlaybackId = f.Playback, PositionSeconds = position };
                await Reject(f.Send(Replace(null)), "invalid-position");
                var originalPlayback = f.Playback;
                var rejected = Replace(2); var task = f.Send(rejected); await f.ReadRequest();
                f.Event(new { signal = "filterResult", requestId = rejected.RequestId, generation = 1, accepted = false, reason = "filter-checkpoint-unavailable" });
                await Reject(task, "filter-checkpoint-unavailable");
                Check(f.Playback == originalPlayback && f.Get<string>("SelectedFilter") == "grain" && f.Get<bool>("Paused"), "Unavailable shader replacement retains stream, selection and pause");
                var accepted = Replace(2); task = f.Send(accepted); await f.ReadRequest();
                f.Event(new { signal = "filterResult", requestId = accepted.RequestId, generation = 1, accepted = true, restart = true, nextGeneration = 2 });
                await task;
                Check(f.Get<Guid?>("Playback") is null && f.Get<string>("SelectedFilter") == "mono" && f.Get<bool>("Paused") && f.Get<long>("NativeGeneration") == 2,
                    "Shader replacement starts a fresh playback generation and preserves pause");
                await f.Send(accepted);
                var replacement = Guid.NewGuid();
                f.Event(new { state = "preparingPlayback", playbackId = replacement, generation = 2, domain = 2, paused = true });
                Check(f.Playback != originalPlayback, "Replacement publishes a different playback identity");
            }
        }
    }

    private sealed class DiagnosticLogger : Microsoft.Extensions.Logging.ILogger<OperationLog>
    {
        public List<string> Messages { get; } = [];
        public List<Microsoft.Extensions.Logging.LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            Levels.Add(level);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly DvdSessionManager manager;
        private readonly DvdDisc disc;
        private readonly IDictionary registry;
        private readonly Process peer;
        public Guid Id { get; } = Guid.NewGuid();
        public object Session { get; }
        public Guid Playback => Get<Guid?>("Playback")!.Value;
        public Fixture(DvdSessionManager manager, DvdBookmarkStore store, DvdDisc disc, ImportPaths paths, Guid user)
        {
            this.manager = manager; this.disc = disc;
            var type = typeof(DvdSessionManager).GetNestedType("Session", BindingFlags.NonPublic)!;
            Session = Activator.CreateInstance(type, Id, "resume-check", disc.DiscId, Path.Combine(paths.Scratch, Id.ToString("N")))!;
            Set("Disc", disc); Set("UserId", user); Set("Playback", Guid.NewGuid()); Set("State", "playing");
            Set("BookmarkStarted", true); Set("CheckpointEligible", true); Set("DurationSeconds", 4000d);
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true };
            start.ArgumentList.Add(typeof(ResumeConcurrencyChecks).Assembly.Location);
            start.ArgumentList.Add("--resume-command-sink");
            var workspace = Starfin.Dvd.OwnedWorkspace.Create(paths.Scratch, Id);
            Set("Workspace", workspace);
            peer = workspace.Start(start); Set("Process", peer);
            registry = (IDictionary)typeof(DvdSessionManager).GetField("sessions", Private)!.GetValue(manager)!;
            registry.Add(Id, Session);
            store.Claim(user, Guid.Parse(disc.DiscId), Id, Playback, false);
        }
        public T Get<T>(string name) => (T)Session.GetType().GetField(name)!.GetValue(Session)!;
        public void Set(string name, object value) => Session.GetType().GetField(name)!.SetValue(Session, value);
        public void Sweep() => typeof(DvdSessionManager).GetMethod("Sweep", Private)!.Invoke(manager, null);
        public DvdSessionCommand Request(string action, double? position) => new() {
            RequestId = Guid.NewGuid(), Action = action, PlaybackId = Playback, PositionSeconds = position };
        public Task<object> Send(DvdSessionCommand command) => manager.CommandAsync("resume-check", disc.DiscId, Id, command);
        public async Task WaitForPeerReady()
        {
            // Complete process startup before a navigation command starts its
            // production 500 ms deadline. Consume the echo outside session dispatch.
            string handshake = JsonSerializer.Serialize(new { action = "fixture-ready", requestId = Guid.NewGuid() });
            await peer.StandardInput.WriteLineAsync(handshake).WaitAsync(TimeSpan.FromSeconds(5));
            await peer.StandardInput.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
            string? reply = await peer.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (reply != handshake) throw new Exception("Fixture pipe peer did not acknowledge readiness.");
        }
        public async Task<JsonElement> ReadRequest(bool includeBuffer = false)
        {
            while (true)
            {
                var request = JsonSerializer.Deserialize<JsonElement>(await peer.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5))
                    ?? throw new Exception("Fixture pipe closed before checkpoint request"));
                if (includeBuffer || request.GetProperty("action").GetString() != "bufferPosition") return request;
            }
        }
        public void Event(object value) => typeof(DvdSessionManager).GetMethod("ApplyNativeEvent", Private)!
            .Invoke(manager, [Session, JsonSerializer.SerializeToElement(value)]);
        public void Reply(DvdSessionCommand command, JsonElement? checkpoint) => Event(new {
            signal = "checkpoint", requestId = command.RequestId, playbackId = command.PlaybackId, checkpoint });
        public void Dispose()
        {
            manager.Stop("resume-check", disc.DiscId, Id);
            registry.Remove(Id);
            // Manager owns asynchronous process disposal after Stop.
        }
    }
}
