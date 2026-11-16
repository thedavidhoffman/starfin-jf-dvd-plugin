# Jellyfin plugin POC: prepared DVD menus

Milestone 1 provides the existing Robots of Death fixture through Jellyfin. It
does not need the ISO, a library folder, or the inspector at runtime. Live menu
previews use Jellyfin's configured FFmpeg; existing static/MP4 routes do not.
The owner has confirmed the 0.1.1 plugin and initial Starfin menu POC work.
There is no automatic library entry.

Version 0.1.4 additionally offers optional content playback from the test ISO.
See [ISO playback and Starfin handoff](iso-playback-poc.md); this page describes
the original menu contract and its backward-compatible extensions.

## Build and package

Requires the repository's .NET 10 SDK and Python 3. The build references
`Jellyfin.Controller` and `Jellyfin.Model` **12.0.0**, with runtime assets excluded
as in the [official template](https://github.com/jellyfin/jellyfin-plugin-template).
The server supplies these assemblies. No server DLLs are included in the ZIP.

From the repository root:

```powershell
python scripts/Build-PluginFixture.py
dotnet build -c Release
dotnet run --project tests/Starfin.Dvd.Plugin.Checks -c Release
./scripts/Package-Plugin.ps1
```

If Python is not on PATH, pass its executable to `Package-Plugin.ps1 -Python`.
The source fixture is `artifacts/robots/disc.json`, its extracted `assets/`, and
`examples/robots-of-death.menu-map.json`. A fresh checkout must first recreate
those ignored artifacts using the existing inspector instructions. The fixture
builder never opens an ISO and validates the known fingerprint and menu targets.

Before standalone fixture generation, run `python scripts/Prepare-MenuRemux.py
--ffmpeg "C:\Program Files\Jellyfin\Server\ffmpeg.exe"` (on one line). The package
script performs this step automatically.

Generated `artifacts/plugin-fixture/` contains one manifest, 22 JPEGs, four original
MP4 previews and four prepared stream-copy previews. These are embedded in the plugin DLL, so installed servers need
only the package. Existing HTML POCs and inspection output are not modified.
The package script targets `artifacts/Starfin.Dvd.Plugin-0.1.6.zip`.
The owner reports version 0.1.3 menus working on Roku; 0.1.4 adds content playback.

## Install on a test Jellyfin 12.0 server

1. Stop that test server.
2. Use the existing Starfin DVD Demo folder inside the configured **plugins directory**
   (locally: `C:\ProgramData\Jellyfin\Server\plugins`). Preserve the ISO now stored there.
   For a fresh installation, create `Starfin DVD Demo_0.1.4.0`.
3. Extract the ZIP directly into that folder, overwriting DLL, `meta.json`, license and notice.
4. Start Jellyfin, check the dashboard's installed plugins and server log, then
   exercise the authenticated endpoints below.

Plugin ID: `ac620b96-557e-44ee-874f-59d66172a67b`. Package target ABI: `12.0.0.0`.
Uninstall by stopping the test server and removing the plugin files; move/preserve
the ISO first if deleting the whole folder.

Version 0.1.1 retargets both package references and target ABI to **12.0.0**,
matching the test server, after the 12.4-targeted 0.1.0 showed `NotSupported`.
The server installation was not modified during the rebuild. Build and HTTP harness checks
do not prove discovery/authentication in the actual server; that is the next
deployment check. The package includes local test-disc material and is not a
public plugin release.

## HTTP contract for Starfin

Version 0.1.2 adds optional live `previewLoop` URLs. See the
[continuous-menu contract](looping-menu-previews.md) for exact routes,
authentication, audio, lifecycle and pending device checks.

All routes require Jellyfin authentication, including images and video. Reuse
Starfin's existing Jellyfin session authentication for every request. Never bake
a server URL or token into the manifest. Paths below are relative to the
configured Jellyfin base URL, preserving a prefix such as `/jellyfin/`.

Use `Authorization: MediaBrowser Token="..."`. Jellyfin 12 disables legacy
headers such as `X-Emby-Token` unless legacy authorization is explicitly enabled;
do not depend on that compatibility setting. See the
[Jellyfin authentication implementation](https://github.com/jellyfin/jellyfin/blob/v12.0/Jellyfin.Server.Implementations/Security/AuthorizationContext.cs).

| Method and path | Response |
| --- | --- |
| `GET Starfin/Dvd/Demos` | Versioned catalog with one demo, its manifest path and source-dependent `playbackAvailable` |
| `GET Starfin/Dvd/Demos/robots-of-death-special-edition/Manifest` | Versioned manifest containing `disc`, `menuMap`, `assets`, `initialScreen` and limitations |
| `GET` / `HEAD Starfin/Dvd/Demos/robots-of-death-special-edition/Assets/{fileName}` | JPEG or MP4; supports byte ranges for previews |

Unknown discs/assets return 404. Only exact embedded media names are allowed;
the API never accepts a filesystem path. Authenticated demo access is available
to all authenticated users of the test server, independent of library access.
Production disc endpoints will need library-item permission checks.

Example from PowerShell: replace `YOUR_SESSION_TOKEN_OR_API_KEY` with your token directly; no environment variable is required.

```powershell
$base = 'http://localhost:8096/' # Include configured base path and trailing slash.
$headers = @{ Authorization = 'MediaBrowser Token="YOUR_SESSION_TOKEN_OR_API_KEY"' }
$catalog = Invoke-RestMethod ($base + 'Starfin/Dvd/Demos') -Headers $headers
$demo = Invoke-RestMethod ($base + $catalog.demos[0].manifestPath) -Headers $headers
$demo.menuMap.screens.home
Invoke-WebRequest ($base + $demo.assets[0].path) -Headers $headers -OutFile "$env:TEMP/starfin-menu.jpg"
```

`schemaVersion` is `starfin-dvd-demo/0.1`. `id` is the fixed demo ID; the original
IFO fingerprint remains in `disc.ifoSha256`. This is a provisional fixture
contract, not a general DVD VM or a permanent production API.

## Rendering and navigation

The manifest preserves the existing HTML POC's disc and menu-map field names.
`disc.menuAssets` includes only the 22 referenced screens, with `image` and
`previewVideo` replaced by authenticated API paths. Raw VOB paths are cleared.
`assets` supplies filenames, paths, MIME types, byte counts and SHA-256 hashes.

1. Open a temporary Starfin DVD demo entry, fetch the catalog and manifest,
   start at `initialScreen` (`home`).
2. Resolve `menuMap.screens[screen].assetId` in `disc.menuAssets`.
3. Display its image, or prefer `previewLoop` for continuous HLS with audio
   enabled, client looping disabled and no seeking. Retain the image during
   startup/buffering and on failure. `previewVideo` remains the finite MP4 fallback.
4. Use `navigation[0].buttons`, group 1, for button rectangles and directional
   neighbors. Join actions by the string form of the button number in
   `menuMap.screens[screen].buttons`.
5. Scale the rectangles from the menu video's source width/height into the
   displayed menu rectangle, respecting aspect ratio and letterboxing. Menu
   video attributes are in the matching `disc.titleSets[].menuVideo` (or
   `disc.videoManagerMenuVideo` for title set zero); see `renderScreen()` in
   `web/dvd-menu-app.js` for the working fixture reference.
6. Draw a focus overlay, follow `up/down/left/right`, activate on OK, and keep
   a local screen history for Back. Do not execute `commandHex` or infer playback
   from it; use the reviewed action map.

Keep menu state in Starfin: selected title/chapter, feature audio choice,
subtitle intent and Info Text intent. Initial values match POC 2: title 6,
chapter 1, audio 1, subtitles off, Info Text off. Actions are:

| Action | POC behavior |
| --- | --- |
| `navigate` | Open `screen`, resolving state-dependent aliases first |
| `select` | Select `title` and `chapter`, display a preview-only selection dialog |
| `audio` | Update the feature audio selection and show corresponding audio artwork |
| `subtitles` | Update subtitle intent and corresponding artwork |
| `infoText` | Update Info Text intent and corresponding extras artwork |
| `resume` | Display current selection; there is no movie session to resume |

Aliases follow the existing application: `audio` resolves to `audio1/2/3`,
`subtitles` to `subtitles-off/on`, and `extras2` to `extras2-off/on`.
See `action()`, `selectTitle()` and `request()` in `web/dvd-menu-app.js` for
exact field usage and preview selection semantics. Preserve feature audio
choice when visiting extras; validate actual track availability per title.
Subtitle and Info Text stream numbers remain unresolved, not guessed.

Before 0.1.4, selections were preview-only. Clients can now use the manifest's
optional `playback` capability to replace that stub; see the playback handoff.
The PDF screen is still artwork only; PDF files are not packaged.

## Validation and remaining work

`tests/Starfin.Dvd.Plugin.Checks` hosts the real controller in ASP.NET TestServer
with the real service registrator and embedded provider. It checks catalog and
manifest responses, 22 screens/30 assets, all asset hashes/MIME types, video
range/HEAD/invalid-range behavior, unknown IDs, traversal rejection and anonymous
denials. Its authentication handler is a test substitute; no token is bypassed
in the actual plugin.

The owner has confirmed installation, authenticated manifest delivery, and menu
navigation/preview playback on Roku. Milestone 2 now has local ISO-to-HLS checks;
Starfin content integration and Roku playback verification are next. Later,
replace the fixture provider with scanning/cache services while retaining the inspector.
