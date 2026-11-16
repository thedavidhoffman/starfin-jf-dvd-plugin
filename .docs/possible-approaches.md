> Historical milestone notes. For current behavior and removed demo paths, see [0.1.18 migration](demo-removal.md). Prepared-map results below are not evidence of generic navigation support.

# Possible approaches

**Status:** architecture notes reconciled with the recovered [discussion summary](discussion-summary.md). Options A and C together reflect the final recommendation in the chat; B reflects the earlier, more ambitious proposal. Detailed contract and experiment suggestions below remain proposals.

## Technical grounding

DVD playback involves logical structures and navigation, so concatenating VOB files is not a general solution. FFmpeg's `dvdvideo` demuxer accepts ISO inputs and selects titles or program-chain coordinates. It requires a build with libdvdnav and libdvdread support; its availability in a particular Jellyfin installation must be checked. It does not implement decryption. [FFmpeg formats documentation](https://www.ffmpeg.org/ffmpeg-formats.html#dvdvideo)

VideoLAN's libdvdnav encapsulates DVD virtual-machine state and exposes playback blocks and navigation events, including support for menus and angles. This makes it a candidate for a server-side navigation engine, rather than a ready-made client API. [VideoLAN developer documentation](https://images.videolan.org/developers/libdvdnav.html)

Jellyfin supports plugins and points developers to a plugin template. That establishes a starting point, but does not prove that the required playback integration can be achieved entirely through plugin hooks. Verify those hooks against the selected server version. [Jellyfin plugin documentation](https://jellyfin.org/docs/general/server/plugins/)

## A. Disc catalog with a native Starfin UI

Inspect the ISO and expose a normalized catalog of titles, chapters, available tracks, and supported selections. Starfin renders its own lists and detail screens. Resolve each selection on the server into an appropriate playback source.

This is a proposed starting point because the UI and data contract can be explored without reproducing every original menu interaction. However, title numbers alone may not provide meaningful names or distinguish a feature from an extra. Disc authoring can also make a static catalog incomplete. Preserve source identifiers, allow unknown labels, and avoid treating longest-title heuristics as authoritative.

Candidate implementation: a libdvdread-based inspector plus a separately validated playback path. Test FFmpeg's DVD demuxer as one playback candidate; do not assume arbitrary title selection is already exposed by Jellyfin.

## B. Server-side DVD navigation with a custom client interface

Maintain a navigation engine on the server, using libdvdnav as a candidate. Starfin sends user actions and receives the resulting presentation state and playable media. The original DVD execution state stays on the server.

This could preserve conditional navigation that a static catalog misses. The integration would need to define sessions, button selection, menu imagery, timing, still frames, track changes, and stream transitions. Navigation events do not automatically become a useful JSON menu model: translating them into the Starfin UI is a separate research task.

Prototype one menu transition before committing to this approach. Measure interaction latency and verify that two clients never share mutable navigation state.

## C. Preprocessed or curated disc representation

Analyze each ISO ahead of playback and store a manifest, optional menu artwork, and optional derived playable media. Allow curated labels or mappings where inspection cannot infer the intended experience.

This could simplify runtime behavior and make the Roku interface predictable. Costs include preprocessing time, storage, invalidation, and the possibility that flattened assets lose dynamic disc behavior. Treat the manifest as derived data tied to the source disc and parser version. Decide whether generated media is necessary through measurement rather than assuming every ISO must be converted.

This can complement either approach A or B; it is also useful for creating controlled sandbox fixtures.

## Shared contract proposal

Keep descriptive metadata separate from playback requests. A future schema could carry a schema version, disc identity, supported capabilities, titles, chapters, track information, and opaque selection IDs. Add menu or navigation fields only when their behavior is defined.

Clients should submit opaque IDs, not filesystem paths or executable arguments. The server should resolve them within the authorized library item. A playback response would supply the selected media source and relevant timing information; exact fields and endpoints remain undecided.

For static inspection, cache by source identity and parser version. For live navigation, isolate state by authenticated playback session. Treat malformed inputs, cancellation, helper crashes, and resource limits as production engineering requirements.

## Proposed experiments and decision gates

1. Evaluate the Open Video Menu / DVD Tamer reuse lead from the conversation, including its actual format, code, license, and integration requirements. No dependency has been selected.
2. Choose a Jellyfin version and examine its plugin template, item discovery, endpoint, and playback extension points.
3. Inspect a small set of known discs: a simple feature, multiple titles, and a disc with branching or unusual menus. Compare results with a reference player.
4. Prove title selection and chapter seeking through the intended Jellyfin-to-Roku playback path. Check the actual FFmpeg build and target device behavior.
5. Create a minimal versioned manifest and a Starfin UI prototype for the same fixture.
6. If original menu behavior is required, test a libdvdnav session and menu transition before expanding the schema.
7. Choose in-process native interop versus a separate helper based on portability, deployment, failure isolation, and dependency licensing review.

The chat's final recommendation combines A and C: inspect an ISO once, generate a reusable manifest and menu assets, and present native Starfin controls. Start with playback, static artwork, chapters, extras, and track selection; add animated backgrounds and music later. Keep B as a higher-fidelity alternative that requires a separate feasibility demonstration. Exact APIs, schema, runtime versions, and helper deployment remain undecided.
