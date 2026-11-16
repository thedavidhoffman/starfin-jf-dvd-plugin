> Historical milestone notes. For current behavior and removed demo paths, see [0.1.18 migration](demo-removal.md). Prepared-map results below are not evidence of generic navigation support.

# Buck Rogers navigation — 0.1.17

The first Buck Rogers scan extracted assets successfully but produced a partial
map with no `initialScreen`. There are several VTS root menus, and the main menu
uses register assignments, conditional branches, command-only PGCs and multiple
cells. A unique-root heuristic and individual unconditional commands were insufficient.

`MenuCommandExplorer` now provides a bounded fallback when reviewed profiles and
the original static resolver cannot produce a starting menu. It follows a unique
VMGM title-menu entry, carrying register state through pre/post/cell/button command
sequences. It supports assignment, saturating addition, bitwise AND, comparisons,
goto, selected jumps/links, program/cell navigation and LinkTailPGC. Command operand
layouts were checked against the [libdvdnav decoder](https://github.com/xbmc/libdvdnav/blob/master/src/vm/decoder.c).
The implementation does not embed a Buck Rogers-specific map or fingerprint rule.

Each reachable menu/register state becomes an ordinary screen with the existing
`navigate`, `select` and `unsupported` actions. Different states may share the same
image/video. Screen IDs are deterministic, and Starfin must use them as opaque IDs.
Limits are 512 steps per command path and 256 screens per graph. Unknown player
registers, unsupported commands, invalid targets and cycles are not guessed.

## Scope and results

For the supplied Buck Rogers disc, the generated starting screen is VTS 1 / PGC 14 /
cell 2. Its main Play All button selects title 3. The episode menu resolves the two
individual selections to titles 1 and 2 and Play All to title 3. Setup and return
navigation resolve too. The graph has 25 supported button actions and 12 unsupported
actions across state-specific screens; those remaining actions are subtitle choices.
They are repeated instances of three subtitle choices, not 12 different missing features.

The manifest intentionally remains `navigationStatus: partial`. Starfin should
render a partial manifest when `initialScreen` exists, and display unsupported
buttons as unavailable. It must not reject every partial map. This update adds no
new action vocabulary or endpoint requirements.

This is a menu-session model, not a complete DVD virtual machine. It uses explicit
defaults: menu/audio/subtitle language matching the sole title-menu language, first
audio track, subtitles off, angle 1, and zeroed general registers with an unconditional
first-play assignment prefix applied. It requests the title menu directly rather
than playing startup titles. Other system registers remain unknown. It skips
noninteractive transition video while following its commands, and stops at the first
interactive cell. Timed transitions, resume state, playback-time register updates,
automatic return routing after a title, subtitle playback and changing highlights
remain outside this model. Existing reviewed Robots/Raiders maps are unchanged.

## Installation and rescan

Install the complete 0.1.17 package and restart Jellyfin, then click Scan for the
DVD library. Navigation profile `starfin-menu-actions/2` forces an upgrade from the
previous profile. Unchanged source files and valid extracted assets reuse their
images/videos; the scanner publishes a new manifest generation. Reopen the title
in Starfin to obtain the fresh manifest/asset URLs. No installed server data was
changed during development.

## Validation

- A persisted structural fixture (no DVD video/images) verifies exact Play All and
  episode targets, returns, setup limitations, deterministic IDs, valid destinations,
  command cycles and unknown-register refusal.
- An isolated copy of the installed import successfully upgraded with unchanged
  asset hashes, paths and sizes; the next scan skipped the current result.
- Local HTTP checks exercised the upgraded scanned manifest, asset ranges, a live
  menu stream and ISO Play All streaming, with authenticated playlists/segments.
- Existing parser and Robots/Raiders fixture regressions passed.

Device rendering, loop appearance and returning from content still need Starfin/Roku
verification. HTTP checks use the local test authentication handler, not the running
Jellyfin server.
