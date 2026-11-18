# Code review hardening

Implemented November 17, 2026. This pass does not change the client API or
scanner profile, require a rescan, or change video/audio encoding quality.

## Changes

- Reader discovery retains a verified, existing FFmpeg executable while its
  five-minute capability cache refreshes. A completed unsuccessful refresh
  withdraws that cached result.
- Session registry locking only reserves capacity. Each session serializes its
  own state; media reads, helper termination, output draining and deletion run
  outside those locks. Helper pipe writes have a timeout.
- Failed/stopped sessions immediately release active capacity. Heartbeats cannot
  extend their two-minute terminal retention. Timer maintenance catches and logs
  failures, skips busy sessions and retries cleanup rather than overlapping sweeps.
- Native transcoding is separate from DVD VM interpretation. Stderr retention is
  bounded. Playlist readiness checks run at most ten times per second.
- Native playback uses a rolling HLS playlist of 90 segments, with 30 extra
  segments retained by FFmpeg before deletion (nominally three minutes plus one
  minute at the existing two-second segment target). Interrupted playback folders
  have a 60-second cleanup grace period. Old playback IDs remain invalid immediately.
  Session shutdown terminates the helper/process tree and removes owned temporary
  files with bounded retries. Failures are logged; startup cleanup remains a fallback.
- Catalog reads use a timestamp/length cache and indexed disc lookup. Returned
  records are detached copies. Manifest projections cache up to 128 immutable
  import generations; catalog changes invalidate the affected projection. Removed
  discs/libraries are checked before serving cached data.
- Metadata operations serialize per title instead of blocking all titles during
  provider requests. Old replacement posters are collected after a one-hour grace
  period, preserving the current poster and unrelated files.
- Core owns the IFO/NAV parsers. The inspection executable depends on Core;
  its legacy exporter is no longer compiled into the production Core assembly.
  The obsolete empty static-navigation builder and unused navigation counters/
  playable-title member were removed. Native helper source packaging follows the move.
- Title, identification and log UI lifecycle state is scoped to separate controllers.
  Closing the title dialog restores body scrolling synchronously, including page exit.
  Browser checks use actual DOM/native dialogs instead of inventing elements in a stub.

## Verification

Authorized scope: focused automated checks and build, using isolated artifact
directories. No installed Jellyfin data, deployment, package or device checks.

```powershell
dotnet build Starfin.Dvd.slnx -c Release --no-restore
dotnet run --project tests/Starfin.Dvd.Checks -c Release --no-build --no-restore
dotnet run --project tests/Starfin.Dvd.Import.Checks -c Release --no-build --no-restore
dotnet run --project tests/Starfin.Dvd.Metadata.Checks -c Release --no-build --no-restore
dotnet run --project tests/Starfin.Dvd.Plugin.Checks -c Release --no-build --no-restore
npm ci --prefix tests --ignore-scripts
node tests/folder-picker-checks.cjs
```

The browser checks use headless installed Microsoft Edge and a local fixture server.
Results: 13 parser, 36 import, 58 metadata, 21 hardening, 18 migration,
1 empty native-library client and 23 browser checks. The session cleanup regression
uses seeded session state, not a real DVD/helper process. No new full ISO scan or
long-running playback integration test was performed. Build: zero warnings/errors.
`--no-restore` uses already restored dependencies because the sandbox cannot read
the user's NuGet.Config during restore.

## Remaining verification and separate follow-ups

- Roku verification is required for rolling HLS: startup position, continuity past
  the first three minutes, pause/resume, completion and interrupted-menu navigation.
  Clients must retain the existing no-seek/session-event behavior. This change does
  not promise seek or resume support.
- Per-user DVD access policy remains explicitly deferred.
- Expanded native DVD coverage (timed/forced activation and button groups) remains
  a separate navigation feature, not a claim of full DVD specification coverage.
- FFmpeg redistribution source/license completion remains a separate release task.
  This pass does not change the bundled binary or claim distribution compliance.
