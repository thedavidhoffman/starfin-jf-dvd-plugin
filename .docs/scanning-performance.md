> Historical milestone notes. For current behavior and removed demo paths, see [0.1.18 migration](demo-removal.md). Prepared-map results below are not evidence of generic navigation support.

# Library scanning and cached retrieval

Measured November 14, 2026 with the Robots of Death ISO, Release build, .NET SDK 10.0.404, and an Intel Core i7-9700 desktop. The source was X:; this measurement does not establish the drive's underlying storage topology. The ISO had already been inspected repeatedly, so filesystem/storage caches were warm. These are observed desktop timings, not cold-storage or Synology performance guarantees.

## Measurements

Three independent console invocations, excluding build time:

| Stage | Observed time |
| --- | --- |
| Open ISO and UDF filesystem | 23–365 ms |
| Read IFOs and build title/chapter/track/menu-PGC structure | 52–112 ms |
| Scan menu cells for button/navigation data | 712–950 ms |
| Complete structure-only process, including startup and report output | 0.96–1.45 seconds |
| Complete process with menu extraction and preview conversion, one run | 18.81 seconds |
| Extraction and conversion portion of that run | 17.90 seconds |

The asset run generated 28 JPEGs and ten MP4 samples capped at 12 seconds, plus extracted source VOB cells. It did not transcode the main feature, decode the whole disc, execute DVD navigation, perform OCR, or build precise title playback indexes. Manual semantic review time is not included. Longer/full-loop exports would take additional time.

Data sizes from the fixture:

- ISO: 7,798,450,176 bytes (7.26 GiB).
- All IFO files: 245,760 bytes (240 KiB).
- Unique menu cells scanned: 268,920,832 bytes (256.46 MiB).
- Reviewed JSON manifest: 250,024 bytes (244.16 KiB).
- JPEGs: approximately 0.87 MiB total.
- Preview MP4s: approximately 15.70 MiB total.
- Retained extracted VOB cells: approximately 256.42 MiB, useful for debugging but not necessarily needed in a production cache.

Reading the saved JSON bytes averaged 0.77 ms over 100 warm local-file reads in PowerShell. This measures only file access, not JSON deserialization, database lookup, authentication, HTTP transfer, or Roku parsing. A cached API response should avoid reopening the ISO; actual endpoint latency remains to be measured.

Detailed timings are emitted as `timings.json` beside each run's `disc.json`. The benchmark artifacts live in ignored `artifacts/timing/`. Reproduce with the Release DLL rather than including `dotnet run` build time:

```powershell
dotnet build src/Starfin.Dvd.Inspect -c Release
dotnet src/Starfin.Dvd.Inspect/bin/Release/net10.0/Starfin.Dvd.Inspect.dll `
  'X:\090 - The Robots of Death (special edition).iso' artifacts/timing/example
```

Add `--ffmpeg <path>` to measure media extraction/conversion. Timing instrumentation does not flush OS or storage caches.

## Proposed plugin workflow

1. **Discover and queue.** During library scanning, identify new/changed ISO items and enqueue inspection. Avoid holding the Jellyfin library scan open for video conversion.
2. **Publish basic structure.** Read the small IFO tables and persist titles, chapters, stream choices, and inspection status. The current inspector includes menu scanning in the same call; splitting these stages into separate jobs is proposed work, not implemented behavior.
3. **Enrich in the background.** Read menu NAV data and generate a chosen home image first, then other assets as needed. Start with one worker on the NAS and measure before increasing concurrency.
4. **Serve cached data.** Starfin requests the stored representation and asset URLs. It should not trigger a new full inspection on every open. Report statuses such as queued, basic-ready, enriching, ready, needs-review, and failed.
5. **Index playback separately.** Accurate NAV-derived seek timing and any transcoding are additional jobs; do not confuse IFO inspection speed with playback preparation time.

For a prototype, one JSON manifest plus an asset directory per disc is sufficient. For a production plugin, a small SQLite index in the plugin's persistent data directory can track Jellyfin item identity, source fingerprint, status, versions, failures, and the stored manifest. Keep larger media assets in files. Neither storage integration nor queueing is implemented yet.

Use file identity/path, size, and last-write time for a cheap change check, plus parser/schema/asset-profile versions to trigger appropriate regeneration. Preserve reviewed labels separately from derived data. The current IFO hash guards annotations and can identify structural changes, but it is not a whole-disc content hash: equal IFOs do not prove equal VOB content. Support explicit rescan and avoid hashing every 7 GB ISO merely to serve cached metadata.

Publish updates atomically, invalidate work if the source changes during inspection, deduplicate concurrent jobs for the same disc, and retain last-good data with a stale/error status when appropriate. Resolve ISO paths on the server and enforce Jellyfin permissions on cached results and asset requests.

## Capacity interpretation

For 100 discs identical to this fixture, simple serial arithmetic gives roughly 1.6–2.4 minutes for structure-only runs or 31 minutes with the tested previews. These are illustrative projections from warm desktop measurements, not collection-wide estimates. Cold disks, network latency, NAS CPU load, authoring complexity, and larger menus can make first-time imports substantially slower.

The current menu scan reads about 256 MiB per disc for this fixture. On cold storage, that amount of I/O and its access pattern matter much more than the 240 KiB of IFO data. A future NAV-address-based scan may avoid reading every menu sector; it needs validation against changing button states before replacing the current scan.

Measure a representative batch on the actual server before setting service-level expectations. Cache hits should perform only change checks and stored-data reads; expensive enrichment should occur once per changed source or processing version.
