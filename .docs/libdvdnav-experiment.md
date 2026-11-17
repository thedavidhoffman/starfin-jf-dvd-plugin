# Pinocchio: native navigation experiment

## Outcome

libdvdnav 7.0.0 successfully executed all three first-screen button commands that
our `starfin-menu-actions/4` scanner marks unsupported. This establishes a working
C# â†’ native DVD navigation path, without adding subtraction/division to our VM.
The first screen is the English / FranÃ§ais / EspaÃ±ol language selector.

The harness was built and run on Windows x64 using libdvdread 7.1.1 and libdvdcss
1.6.0 from MSYS2 UCRT64. Module-path reports confirm those DLLs loaded from the
isolated experiment directory. No plugin code, installed data, or packages changed.

## Observed routes

Each branch starts from a freshly opened ISO. Startup reaches VTS 2, PGC 4, cell 1,
sector 419, matching existing asset `menu-vts02-s419-e447` exactly. Geometry and
button commands are read from the returned NAV sector, not a title-specific map.

All three choices initially start title 11, chapter 1 (VTS 4 / PGC 1). Spanish selects
physical audio stream 1; English and French initially use stream 0. This is the
first content encountered, **not a claim that title 11 is the feature movie**.

Automatic continuation was traced separately. It executes further titles and
language-dependent branches, but all three runs exhausted the 100,000-event budget
before reaching another interactive menu. Those results are inconclusive, not errors
or proof of a navigation loop. For example, English traversed titles 11, 12, 38, 17,
39, and 26 within that budget; French took a different sequence.

For a bounded follow-up, a separate run explicitly issued the DVD Root Menu command
after title 11 began. That command starts title 2 before reaching these menus:

| First button | Root-menu location | Existing extracted asset |
|---|---|---|
| 1 â€” English | VTS 1 / PGC 22 / cell 2 | `menu-vts01-s5436-e19633` |
| 2 â€” FranÃ§ais | VTS 1 / PGC 22 / cell 5 | `menu-vts01-s77651-e91806` |
| 3 â€” EspaÃ±ol | VTS 1 / PGC 22 / cell 8 | `menu-vts01-s105846-e120029` |

Each has six buttons. Activating button 1 reaches title 14 / chapter 1 (VTS 6 / PGC 2),
again an initial playback destination rather than proof of feature playback.
Activating button 2 reaches another interactive menu:

- English: VTS 1 / PGC 26 / cell 1, `menu-vts01-s32883-e33678`.
- French and Spanish: VTS 1 / PGC 25 / cell 1, `menu-vts01-s32205-e32315`.

The root-menu call is an explicit experiment input. It must not be silently inserted
into a production scanner as if the DVD naturally skipped its startup videos.

## Fit with Starfin

The public API provides enough information for the tested **individual transitions**:
NAV button data, VTS/domain changes, PGC/program/cell, sector, current title/chapter,
and active physical streams. Menu destinations can be matched to existing assets by
VTS and sector; those transitions can become `navigate` actions. Content endpoints
have enough location information to propose a `play` target, but stream identifiers
still need translation to the plugin's playback contract.

It is **not yet a drop-in static manifest compiler**. The language selection changes
retained VM state, which affects subsequent titles and menu cells. Streaming only the
first returned title with today's playback endpoint would not execute its DVD
postcommands or retain that session. A menu image/sector alone is not a safe identity
for all possible VM states.

The public header offers session duplication (`dvdnav_dup`), but this experiment
uses fresh sessions and input replay. Duplication fidelity, complete state identity,
serialization, counter/random behavior, and safe graph deduplication were not tested.
Do not claim the public API is sufficient to exhaustively compile arbitrary DVDs.

Recommendation: continue with a native navigation adapter, retaining current asset
extraction and library/UI infrastructure. Prove session branching/state handling and
playback completion next. A server-owned navigation session is the more direct fit
for full DVD behavior; scan-time compilation remains possible for bounded subsets,
but needs further evidence. Do not replace the production scanner based on this one
disc or add the two arithmetic operators merely to bypass this architectural issue.

## Verification and reproduction

- Final harness build: 0 warnings, 0 errors.
- 16 runs: 13 reached the expected menu/content endpoint; 3 automatic-continuation
  runs reached the documented event cap. No harness error outcomes.
- All inspected menu endpoints matched exactly one existing extracted asset.
- Final warm-cache traces: first screen 79 events; first choices 87; root-menu routes
  5,354â€“5,357; deeper interactions 5,361â€“7,045. These are fast-forward data reads,
  not measurements of streaming startup, decoding, or on-device responsiveness.
- No image/audio decoding, Roku checks, production scanning, plugin rebuild/package,
  or deployment was performed.

Source: [experiment harness and instructions](../tools/Libdvdnav.Experiment/README.md).
Local full traces: `artifacts/libdvdnav-experiment/{results,continuations,root-continuations,deeper}`.
Dependencies and provenance: `tools/Libdvdnav.Experiment/native-packages.lock.json`; native
headers and licenses remain under `artifacts/libdvdnav-experiment/packages`.
