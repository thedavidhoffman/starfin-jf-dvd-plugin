# Generic menu interpretation — 0.1.19

This release removes the Robots state-limit failure and resolves the Raiders menu
entry using shared DVD rules. It contains no title names, fingerprint dispatch,
prepared maps, or per-disc overrides in production code.

## Interpreter changes

- The highlighted button (SPRM 8) is excluded from screen identity because every
  button activation writes its own highlight before executing commands. Destination
  focus remains on each navigation edge; two entries can share a screen and retain
  different focus targets.
- Completed reachable graphs undergo partition refinement. States merge only when
  media/button behavior and successor equivalence classes agree. Identical artwork
  is not enough. Different downstream titles, chapters, focus and audio actions
  remain distinct. Unreachable and rejected speculative states are removed.
- General-register bitwise OR and register-based SetSTN assignments are evaluated.
  Menu initialization can temporarily change stream registers and restore them;
  unsupported *net* subtitle/angle effects are rejected at the button boundary.
  Supported explicit audio changes emit the existing `audio` action.
- Known general-register dependencies of title-entry stream settings are detected.
  Deferred stream intents that playback cannot execute are reported as unsupported,
  rather than displayed as successful navigation. This is not a full content VM.
- Failure to resolve the title-menu entry retains its specific diagnostic. Post-title
  DVD commands are reported as requiring continuation support.

Command operand layouts were checked against the [libdvdnav command decoder](https://github.com/xbmc/libdvdnav/blob/master/src/vm/decoder.c).
The 256-state exploration and 512-step path limits remain unchanged. This is bounded
menu interpretation, not a complete DVD player or proof of every DVD behavior.

## Measured generic results

| Disc | Emitted states / distinct assets | Supported / unsupported button actions |
|---|---:|---:|
| Robots of Death | 18 / 18 | 94 / 4 |
| Raiders | 23 / 13 | 300 / 11 |

Both have a starting menu and `limitReached: false`. Counts include register-state
variants, not distinct physical DVD buttons. Robots' remaining actions involve
deferred audio/subtitle settings. Raiders retains unsupported subtitle/combined
stream choices and nonlinear title targets. Buck Rogers discs retain working
starting menus; equivalent states collapse, leaving three unsupported subtitle
choices per disc. All these manifests correctly remain `partial`.

Robots' authored Play All selects title 6 (the four-episode title); chapter choices
resolve to all six chapters of each episode, titles 2–5. Raiders' scene pages resolve
all 31 chapters of film title 1.

**Raiders' main Play button selects introductory title 2 first.** Its post-playback
commands subsequently lead to the film on a DVD player. The plugin currently streams
one selected title and does not perform that continuation. This release does not
silently substitute film title 1 or claim that the main Play button plays the whole
film. Film playback can be selected through its scene/chapter menu. Completing
authored title sequences is further generic scanner/playback work.

Menu animations still do not execute timed DVD transitions. Return-to-menu restores
client state; playback-time VM state, subtitles and nonlinear sequences are not
implemented. Some discs also contain authored utility buttons that need further
generic handling. Roku rendering and complete interaction flows still need testing.

## Upgrade and client contract

Install the complete 0.1.19 Windows package, restart Jellyfin, then scan the libraries.
Navigation profile `starfin-menu-actions/4` triggers regeneration while reusing valid
unchanged images/video. Disc/library IDs persist; menu state IDs and generation URLs
can change, so Starfin must refetch manifests after scanning.

No new action vocabulary is required. Continue honoring exact screen IDs, incoming
`focusButton`, explicit `audio` actions and unsupported reasons. The navigation report
adds optional `menuScreens`, `uniqueMenuAssets`, and `limitReached` fields. A non-null
initial screen permits rendering a partial map; it does not mean every action or
post-playback continuation is supported. Keep asset identity separate from state ID.

## Verification

Synthetic checks cover equivalent cycles, downstream differences, focus preservation,
unused-register state merging, temporary stream assignments, unknown-register refusal,
deferred stream intents, rejected-state rollback, limits and cancellation. Structural
checks assert exact chapter/playback targets and identical interpretation after changing
disc filename and fingerprint. No prepared map is consulted.

All five installed imports were copied into an isolated workspace, upgraded with
unchanged media inventories, then skipped by a subsequent unchanged scan. HTTP checks
exercise authenticated menu streams and default/alternate content targets, including
Raiders film playback from chapter selection, session ownership, heartbeat and cleanup.
These are local harness checks, not deployment or Roku verification.
