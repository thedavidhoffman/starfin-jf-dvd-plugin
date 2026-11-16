# DVD library imports — 0.1.12 Windows

**0.1.15 navigation update:** Scans now generate menu actions and can upgrade old manifests without re-encoding media. See [Scanner menu actions](menu-action-generation.md) for supported behavior and remaining client integration. References to uninterpreted navigation below describe the original import milestone.

**0.1.13 correction:** The installed Jellyfin server uses PascalCase for model properties, unlike the original test host. That caused the library page to fail during initial loading and leave Add Folder disabled in 0.1.12. Import API responses now explicitly use camelCase with stable null fields. Regression checks run with Jellyfin's naming/null defaults and inspect exact property names for library, save, scan and log responses. Refresh status can also recover a failed initial page load. Install `Starfin.Dvd.Plugin-0.1.13-win-x64.zip` for this fix.

The settings page now supports adding multiple server folders, saving them, and starting a background scan for a saved library. Each root folder is one library, initially named after that folder. Discovery includes `.iso` files in subfolders, but subfolders are not separate libraries or navigation levels. Browse uses the Jellyfin server filesystem; paths can also be typed, including UNC paths accessible to the server account.

The two existing embedded demos, their reviewed menu maps, and their Starfin routes remain unchanged. Scanned libraries are a separate import foundation: no new Starfin catalog/playback routes, automatic DVD navigation interpretation, metadata-provider lookup, posters, or custom library labels/artwork are introduced in this version. New titles use their ISO filename without the extension. Year and poster fields remain empty.

**0.1.14 folder picker:** Add folder now opens Jellyfin's `Dashboard.DirectoryBrowser` dialog directly. Selecting a folder adds an unsaved compact library row; cancelling adds nothing. Change starts the dialog at that row's folder. Directory-only selection does not request write access. Page exit closes the dialog and stale callbacks are ignored. The custom inline browser and `Folders` endpoint have been removed.

## Using it

1. Install the complete `Starfin.Dvd.Plugin-0.1.14-win-x64.zip` while Jellyfin is stopped. This version adds the shared scanner assembly and its DiscUtils dependencies; copying only the plugin DLL is insufficient.
2. Open Starfin DVD settings, add one or more folders under **DVD libraries**, and select **Save libraries**. Existing prepared-demo paths remain in their separate section and are not automatically imported as libraries.
3. Select **Scan** beside a saved library. The page displays the current disc/operation, counts and per-disc results. You may leave the page; the job continues on the server. Reopening it reconnects to the current status. **Cancel scan** stops current processing and retains previously published results.
4. **View Log** opens recent entries from both retained files, in chronological order. **Load older entries** crosses the rotation boundary; **Refresh** returns to recent activity. **Clear Log** asks for confirmation, clears both files, and allows subsequent scan events to continue normally.

## Persistence and processing

Data lives in `IApplicationPaths.DataPath/starfin-dvd`, not the plugin installation directory:

```text
starfin-dvd/
    libraries.json
    logs/
        log.txt
        log.1.txt
    discs/
        <disc-id>/
            <generation-id>/
                manifest.json
                images/
                menus/
    staging/                 # unfinished generation directories, removed after completion
```

Temporary extracted VOB cells use `IApplicationPaths.TempDirectory/starfin-dvd-import/<generation-id>` and are removed after conversion. The generation layer lets the plugin finish a disc before atomically switching its catalog entry to the new manifest. A failure or cancellation retains the previous manifest/assets. Old generations are removed after successful publication. Startup cleans abandoned staging/temp generations and records interrupted discs for retry; scans do not resume automatically.

`libraries.json` is versioned `starfin-dvd-libraries/1`. It records stable library/disc GUIDs, source locations, source size/modification time, processing profile, IFO fingerprint, state/error, completion time and relative manifest path. GUIDs survive rescans; disc identity is retained for the same relative ISO path in the same library. Renaming/moving an ISO is currently treated as a new entry, with the old entry marked missing. The IFO hash is structural evidence, not a full-file checksum or a cross-library deduplication key.

Library saves are blocked during a scan. Duplicate/overlapping roots are rejected to avoid ambiguous membership. Removing a library disables it without deleting assets/history; re-adding the same path restores its ID. Changing an existing library root retains its ID and marks its entries unverified until rescanning. Missing/offline paths can be saved. Linked directories and files are skipped to avoid cycles and traversing outside the chosen tree.

Only one scan runs at a time and ISOs are processed sequentially. One bad ISO does not stop subsequent discs. Unchanged successful entries are skipped when source size/time, processing profile and expected asset presence/sizes agree. This is a fast change detector, not a full ISO integrity check. Failed/cancelled entries retry on the next scan. Missing ISOs retain their data and become unavailable; incomplete/inaccessible folder enumeration never marks unseen files missing. No source ISO is modified.

The shared C# scanner reads UDF, IFO structures and NAV packets. It extracts interactive or sufficiently long menu cells, keeps still-menu images, and generates full-cell H.264/AAC MP4s using bundled FFmpeg. The import profile is `dvd-menu-h264-30fps-gop60-no-bframes-aac128/1`: 30 fps, fixed 60-frame closed GOP, no B-frames, AAC 128 kbps when audio exists, and MP4 fast-start metadata. Silent sources remain silent. One prepared MP4 per moving cell supports eventual direct fallback and HLS stream copying; two copies are unnecessary for new imports. The original demo fixtures retain their two existing versions.

The import manifest is `starfin-dvd-import/1`, containing IDs, generated time/profile, raw `disc` structure and an asset inventory with relative paths, sizes and SHA-256 hashes. It explicitly says `navigationStatus: uninterpreted` and `playbackAvailable: false`. Asset conversion failures prevent publication of that generation; details are logged. Individual conversions have a 30-minute timeout and cooperative cancellation kills FFmpeg and drains its bounded diagnostic output.

## Administrator API

All routes below start with `Starfin/Dvd/Configuration`, require Jellyfin's `RequiresElevation` policy, and are non-cacheable. The UI uses `ApiClient.getUrl` and its authenticated AJAX client, preserving server base paths. No ISO paths or logs are exposed to ordinary playback users.

| Method and suffix | Result |
| --- | --- |
| `GET Libraries` | Catalog, data location and current/last scan status |
| `PUT Libraries` | Save the complete enabled list of `{id, path}`; empty GUID means new entry |
| `POST Libraries/{libraryId}/Scan` | Start a saved library, return 202 and scan status; concurrent scan returns 409 |
| `GET Scan` | Current/last job, stage, disc, counts, start/finish times |
| `POST Scan/{jobId}/Cancel` | Cancel only the matching active job |
| `GET Log?before=…` | Up to 200 chronological lines, opaque `before` cursor and `hasOlder` |
| `DELETE Log` | Clear both log files; 204 on success |

Logs include UTC timestamps, severity, library ID, disc ID/name when known, scan/menu/extraction/encoding events, errors, skips, cancellation and summaries. Writes, reads, clearing and rotation share a lock. Rotation occurs before exceeding 5 MiB, keeping one previous file (approximately 10 MiB total). Individual entries are bounded; FFmpeg frame-by-frame output is not logged. File-log errors are reported to Jellyfin's normal logger and do not discard completed imports. Scan events are also written to Jellyfin's logger.

## Verification

Authorized checks used isolated directories under `artifacts/import-checks`, reading the two real ISOs without modifying the installed server. Both imported successfully: Robots produced 38 media assets (~54 MB), Raiders 63 (~99 MB), including cells beyond the manually reviewed demo screens. A second scan skipped both. Cancelling regeneration during FFmpeg encoding retained the old generation and cleaned temporary files. Sampled main-menu MP4s had full durations (~31.27 and ~45.57 seconds), H.264 at 30 fps with zero B-frames, and AAC audio.

Focused checks cover admin/non-admin/anonymous access, base paths, library persistence, invalid/overlapping paths, recursive discovery, failed/missing sources, removal/re-add identity, interrupted-scan recovery, retention of published generations, 5 MiB log rotation, cross-file paging, clearing, and concurrent logging/clear. Existing 147 plugin HTTP checks, 286 two-disc fixture checks and 13 parser checks passed. Configuration JavaScript passed syntax checking. Browser interaction on the actual Jellyfin settings page and Roku checks remain manual; no deployment was performed.

The 0.1.14 update passed 36 focused import checks under Jellyfin JSON defaults and page-script checks for adding, cancelling, changing, saving, scanning, duplicate/stale callbacks, page exit and base-path preservation. These use a dialog boundary double; visual verification against the installed Jellyfin client remains manual.
