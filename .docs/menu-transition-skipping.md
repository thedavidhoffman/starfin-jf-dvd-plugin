# Menu transition skipping

After a menu button or DVD Menu command, native sessions now try to bypass
noninteractive video in VMGM/VTSM menu domains. This is the default, with no
configuration setting. Interactive language/setup choices and animated menu
backgrounds remain presented as before. First-play startup keeps its existing
opening-menu behavior. Returning to a saved menu still restores its checkpoint.

The helper duplicates the post-action VM and reads navigation without encoding
the intermediate media. It commits the copy only upon reaching an interactive
menu or the first NAV packet of title content. Title content is never skipped:
movies, episodes, extras and trailers authored in title domains retain playback.
libdvdnav executes the intervening commands and retains audio/language/register
state; there are no title-specific rules or guessed destinations.

The probe is bounded to 65,536 events and two seconds between native reads.
Repeated NAV locations, indefinite stills, forced activation, unknown/first-play
domains, authored stops, errors or exhausted budgets restore the original VM and
present the original media. Finite menu-domain stills and decoder waits can be
advanced during the probe. A duplicated reader can re-emit its initial NAV while
reopening the VOB, so loop detection counts repeats within the probe itself.
Cancellation also restores the original VM before propagating.

## Client contract

No endpoint, command, setting or response-schema change. Existing generation and
revision handling applies. A menu action may now move from `starting` directly
to `menu` instead of producing a transitional playback. Keep the previous menu
image visible while waiting, disable its buttons during that transition, and
apply the new menu when received. Selected content still produces normal HLS
playback. No rescan is required. Updating the native helper is required.

## Local verification

The focused `tools/Libdvdnav.TransitionCheck` runner compiles the production
engine and compares navigation against ordinary libdvdnav traversal. It uses
isolated duplicate VMs, no encoding, no Jellyfin server and read-only ISO access.
It checks endpoint VTS/domain/PGC/sector, selected button/audio/subpicture state,
and subsequent media payload hashes. Traversal is capped at three menu levels
and 60 actions per ISO; this is not exhaustive DVD compatibility testing.

November 17, 2026 results: **335 actions across nine ISOs**, **76 bypasses**,
**four conservative fallbacks**, all comparisons passed. Titles covered Robots
of Death, Raiders, Love Actually, three Buck Rogers discs, Pinocchio and both
Starship Troopers sides. Fallbacks occurred on Starship Troopers side 2.
Robots, Pinocchio and Starship Troopers side 1 had no eligible bypass in the
explored actions; title-domain clips remain intentionally untouched.

Build/run (Windows x64, installed .NET SDK):

```powershell
dotnet build tools/Libdvdnav.TransitionCheck -c Release --configfile tools/Libdvdnav.Experiment/NuGet.Config
Copy-Item tools/dvdnav/win-x64/*.dll tools/Libdvdnav.TransitionCheck/bin/Release/net10.0/
& tools/Libdvdnav.TransitionCheck/bin/Release/net10.0/Libdvdnav.TransitionCheck.exe 'X:\DVD ISO'
dotnet build src/Starfin.Dvd.NativeHost -c Release --no-restore
```

Helper and focused runner builds passed with zero warnings/errors. No plugin
package or deployment was performed for this change. Roku visual continuity and
buffering improvement require on-device verification after deployment.
