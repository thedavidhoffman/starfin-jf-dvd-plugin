> Historical milestone notes. For current behavior and removed demo paths, see [0.1.18 migration](demo-removal.md). Prepared-map results below are not evidence of generic navigation support.

# Earlier discussion: Jellyfin DVD ISO Support

Source: [shared conversation](https://chatgpt.com/share/6af85044-493c-83ea-84f0-5e36246a8964), retrieved November 14, 2026. This is a paraphrased design history. Earlier assistant claims are not treated as independently verified technical facts.

## Owner's intent and progression

The owner first asked whether a Jellyfin plugin could provide DVD ISO playback with menus. They expressed a preference for the full DVD menu experience while remaining open to alternatives. They then asked whether they could build the server plugin and add the required menu and playback support to Starfin themselves.

The final user question explored whether a DVD-like approximation was practical even if complete animated, interactive DVD behavior was difficult. The assistant recommended a DVD importer and menu generator. The discussion therefore progressed from preserving original DVD navigation toward preserving the useful experience through a custom client interface.

The conversation used a Synology DS1520+ hosting/storage environment and Starfin on Roku as its deployment context. Treat hardware capacity and runtime compatibility as items to validate, not demonstrated results.

## Approaches actually discussed

| Approach | Role in the discussion | Main tradeoff |
| --- | --- | --- |
| Kodi reading ISO files over a network share | Suggested reference experience and alternative playback route | Does not deliver the desired Starfin-on-Roku integration. |
| Extract main movie and extras into ordinary files such as MKV | Fallback for access through Jellyfin | Loses the original interactive disc presentation. |
| Investigate Open Video Menu, ovmplayer, and DVD Tamer | Potential reuse or interoperability route | The chat described converted menu data (`.ovmz`) and experimental integrations; actual capabilities and licensing need inspection. |
| Custom server-side DVD navigation engine | Earlier ambitious plugin-plus-Starfin architecture | Must coordinate DVD state, menu video, highlights, remote actions, and playback transitions. |
| ISO importer plus reusable manifest and generated Starfin UI | Final assistant recommendation in response to the approximation question | Preserves selected disc features without promising all original DVD scripting and behavior. |

## Earlier architecture: live DVD navigation

The assistant proposed a C#/.NET Jellyfin plugin handling APIs, library integration, authentication, metadata, and sessions. A DVD engine, with libdvdnav as the suggested candidate, would interpret navigation. FFmpeg or a streaming component would prepare client-compatible video. Starfin would render presentation state and send remote-control actions to the server.

The proposed interaction loop was: remote action, server navigation update, returned menu/highlight/stream state, then client display or playback update. Difficulties included animated menu overlays, branching commands, timing, transition latency, and NAS processing load.

The assistant subsequently recommended placing native DVD processing in a separate service rather than putting everything inside the plugin. This was proposed for dependency management, crash isolation, and independent upgrades; it was not an implemented or finalized deployment choice.

## Final recommendation: importer and menu generator

Analyze the original ISO and produce a reusable manifest containing:

- Main-feature and extra-title selections.
- Chapter positions and optional scene thumbnails.
- Audio and subtitle stream information.
- Extracted static menu backgrounds or video loops.
- Disc identification metadata.

Starfin would use the manifest to render its own Play Movie, Scenes, Extras, and audio/subtitle controls. Original artwork, and eventually background video with music, could retain the disc's visual character while native controls provide the interaction. The illustrative Harry Potter screen in the chat was a mockup, not evidence of extracted artwork or a working player.

The proposed benefit was reusable import-time analysis instead of interpreting DVD commands on every menu interaction. Playback delivery would still need its own implementation and might require runtime processing.

## Incremental scope

The earlier full-navigation proposal progressed from enumeration and main-movie playback through static menus, animated menus, and ultimately broad virtual-machine compatibility. The final recommendation narrowed the practical starting scope:

1. Prove ISO inspection and main-feature playback on one known disc.
2. Present static menu artwork, chapter selection, and extras through native Starfin controls.
3. Expose audio and subtitle choices.
4. Add animated menu backgrounds and music once the basic experience works.

Complex DVD scripting was excluded from the approximation proposed by the assistant. Main-feature/extra identification, reliable title streaming, and coordination of background video with Roku controls were left as substantive challenges. The chat proposed starting with readable, unencrypted images.

## Unsettled and unverified points

There was no final schema, endpoint contract, implementation, benchmark, or dependency selection. The chat suggested researching [Open Video Menu](https://openvideomenu.org/) before building everything from scratch; this remains a research lead rather than a vetted dependency.

The earlier assistant also asserted particular Jellyfin/.NET versions and plugin capabilities. Those statements have not been validated against this environment and must not determine the project target automatically. Likewise, its broad claims about client limitations and third-party project maturity need current primary-source verification before implementation decisions.

The repository's sandbox-to-production ambition comes from the current project request. The conversation supplies the design direction and alternatives, not evidence that production feasibility has already been established.
