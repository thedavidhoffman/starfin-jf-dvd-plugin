# Return-to-last-menu checkpoint experiment

Run on 2026-11-17 using the bundled Windows x64 libdvdnav and six local DVD ISOs.
This is an isolated native experiment, not a plugin feature or frontend contract.

## Result

All 270 sampled button paths passed three checkpoint-restoration/activation cycles
each (810 cycles). Of those paths, 84 reached title content and 186 reached menus.
Each disc was capped at 45 button paths; this is bounded sampling, not exhaustive
coverage of all authored states.

| Disc | Paths | Paths reaching content |
| --- | ---: | ---: |
| Robots of Death | 45 | 25 |
| Raiders of the Lost Ark | 45 | 10 |
| Buck Rogers disc 1 | 45 | 13 |
| Buck Rogers disc 2 | 45 | 9 |
| Buck Rogers disc 3 | 45 | 9 |
| Pinocchio | 45 | 18 |

The harness selects a button without activating it, creates a checkpoint with
`dvdnav_dup`, then activates independent copies. It discards each advanced copy
and restores another from the same checkpoint. Restored identities compare
title/menu domain, title, PGC, program, chapter, NAV sector, selected button,
physical audio and subtitle streams. Repeated activations must reach identical
identities and, for content, produce identical SHA-256 hashes of MPEG blocks read
over the next 2,048 native events. This verifies the restored state can actually
read content again, rather than merely display saved identifiers.

Menu traversal includes submenus to depth three. A separate generic Root/Title
probe after opening-menu content choices discovers menus after language selection.
Pinocchio's English, French and Spanish selections reached three distinct menu
sectors (5436, 77651 and 105846); restoration preserved those destinations.
The Spanish initial choice repeatedly selected physical audio stream 1, while
English/French selected stream 0 for their initial content. Physical stream
numbers are not language labels; authored destinations select their own streams.

## Implementation implications

- This is sufficient evidence to proceed with plugin integration. Preserve the
  last interactive menu checkpoint, cached menu presentation and chosen button.
  Capture after selecting the button but before activating its DVD command.
- A checkpoint is a rollback to that menu's VM state, including its registers.
  Choices changed by subsequent authored commands are not merged back into it.
- Keep the original owner handle alive: duplicates share its disc reader. Release
  duplicates with `dvdnav_free_dup`, then close the owner last. Never substitute
  `dvdnav_close` for freeing a duplicate. These lifetime rules were exercised
  across the sampled repeated restores and cleanup without a native crash.
- Restoration should publish the saved menu directly, without reading ahead and
  potentially walking past it. Animated menu previews can restart normally.
- No-checkpoint behavior can retain the existing Root/Title request. That probe
  worked on these sampled opening-content branches, but is not universally
  guaranteed to find a root menu.

## What this does not prove

No plugin API, session-manager or native-host production behavior was changed.
The experiment reads DVD data without decoding/rendering it, skips still/wait
timing, and performs no HLS, FFmpeg or Roku playback. It does not validate safe
encoder cancellation, paused-session restoration, stale HTTP/video events,
snapshot revisions, timestamp continuity or device presentation. Those require
integration checks when implementing the command. It does not prove arbitrary
DVD compatibility, exact animation-time restoration, timer-register behavior
after long delays or preservation of changes made after leaving a checkpoint.

## Reproduction

Build the standalone harness (no plugin build required):

```powershell
dotnet build tools/Libdvdnav.MenuReturn -c Release --configfile tools/Libdvdnav.Experiment/NuGet.Config
& ./tools/Libdvdnav.MenuReturn/bin/Release/net10.0/Libdvdnav.MenuReturn.exe tools/dvdnav/win-x64 'X:\DVD ISO' artifacts/menu-return-experiment/results.json
```

Build completed with zero warnings/errors; the final experiment returned exit
code 0. Detailed results and console diagnostics are retained locally under
`artifacts/menu-return-experiment/`. No package or deployment was performed.
