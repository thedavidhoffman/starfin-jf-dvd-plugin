> Historical milestone notes. For current behavior and removed demo paths, see [0.1.18 migration](demo-removal.md). Prepared-map results below are not evidence of generic navigation support.

# Project goals

## Confirmed direction

The project owner's repository request establishes the following goals:

1. Use this repository as an experimental sandbox, with the possibility of evolving it into a production codebase.
2. Build a Jellyfin server plugin capable of reading a DVD ISO file.
3. Expose a custom representation of the DVD's structure to Starfin, a Roku client for Jellyfin.
4. Eventually add Starfin support for interpreting that representation and presenting it through a custom UI.

The server plugin and future client work are complementary. Producing a structure on the server does not by itself add a DVD interface to Starfin.

In the [earlier conversation](https://chatgpt.com/share/6af85044-493c-83ea-84f0-5e36246a8964), the owner preferred the full DVD menu experience but was open to alternatives. They then explicitly explored an approximation with animated backgrounds and interactive menus. The final assistant recommendation was an ISO importer producing a reusable manifest for native Starfin controls, with static artwork first and animated backgrounds/music later. This is the leading direction discussed, not a commitment to full DVD emulation.

## Proposed responsibility split

This split reflects the discussion's separation of server processing and client presentation, with additional implementation details still proposed.

| Component | Proposed responsibility |
| --- | --- |
| Jellyfin plugin | Associate an ISO with an authorized library item; coordinate inspection; expose disc metadata and playback selections. |
| DVD inspection component | Read disc structures and preserve enough source identifiers to resolve selections accurately. |
| Playback integration | Turn a selected DVD title or navigation state into media playable by the client. The exact Jellyfin integration needs a prototype. |
| Starfin Roku client | Discover support, render the custom disc UI, send selections, and handle playback and errors. |

## Proposed first milestone

Demonstrate one complete path on a known, readable test ISO: inspect the disc, return a versioned representation, display available titles and chapters in Starfin, and play the user's selection. Keep the first supported disc subset explicit.

Suggested acceptance criteria:

- Disc inspection produces repeatable identifiers and useful title/chapter information.
- Selecting different titles resolves to the corresponding content, rather than always playing a guessed main feature.
- Chapter selection and playback timing are verified against a reference player.
- Unsupported or unreadable discs produce useful errors.
- The server enforces library access for both inspection and playback.
- The client handles an unavailable plugin or unsupported schema version gracefully.

These criteria are proposed; no working plugin or Starfin implementation has been verified here.

## Decisions still needed

- Does "custom DVD structure" mean a simplified title/chapter catalog, a menu graph, live DVD navigation state, or a combination?
- How much original menu behavior must survive in the custom UI?
- Which Jellyfin versions, server operating systems, and Roku devices are initial targets?
- Should the sandbox support unencrypted images only at first?
- Where should derived metadata and optional playback assets live, and when should they be regenerated?
- How should resume, watched state, multiple titles, extras, audio tracks, subtitles, and angles behave?

Full DVD menu emulation and automatic identification of every extra are not established requirements. The final recommendation deferred complex DVD scripting and prioritized a useful approximation. Production readiness remains a longer-term ambition rather than an achieved property.
