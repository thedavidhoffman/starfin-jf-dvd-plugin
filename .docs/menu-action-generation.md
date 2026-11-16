# Scanner menu-action generation

Version 0.1.17 adds a [bounded register-state interpreter](buck-rogers-navigation.md)
when the original static resolver cannot find an initial screen. It resolves Buck
Rogers without a title-specific map. The static resolver described below remains
the first generic path; its restrictions no longer describe the entire scanner.

Scanning now builds navigation after asset extraction and before atomic publication. Imported manifests retain raw DVD structure and add `menuMap`, `initialScreen`, `navigationProfile`, `navigationStatus` and a `navigation` report containing supported/unsupported button counts and issues. Maps use the existing demo action vocabulary; coordinates and directional neighbors remain in the raw menu assets.

## Reviewed discs and static interpretation

The shared scanner embeds the existing Robots and Raiders reviewed menu maps. An exact IFO fingerprint match selects the profile. Validation checks extracted screen images, button membership, aliases, screen references, title/chapter selections and audio tracks. Labels, focus targets, hidden automatic buttons and actions are preserved. A mismatched profile fails the import and retains previous results. `reviewed` does not mean full DVD VM compatibility: subtitle/Info Text intents and existing unsupported actions remain explicitly reported.

For other discs, the bounded static resolver handles exact unconditional forms of LinkPGCN, JumpTT from VMGM, JumpVTS_TT, JumpVTS_PTT, JumpSS to a VMGM PGC, immediate highlighted-button selection with a menu link, and immediate audio selection optionally followed by a resolvable menu link. Command-only forwarding is limited to 32 steps. Operands were checked against [libdvdnav's command decoder](https://github.com/xbmc/libdvdnav/blob/master/src/vm/decoder.c).

Conditional/register-dependent behavior, cycles, missing targets, multiple entry commands, multi-cell screens and changing highlights are not guessed. Direct title actions reject multi-angle/nonlinear targets. A unique statically resolvable root menu becomes `initialScreen`; otherwise it is null with an explanation. Unknown artwork labels are “Button N.” Generic status is `resolved-static`, `partial`, or `unsupported`. No timed DVD VM transitions are emulated.

## Existing imports

Install the complete 0.1.17 Windows package and scan each library again. Imports with an older `navigationProfile` will be refreshed to `starfin-menu-actions/2`. If source size/time, media-processing profile and asset inventory still match, images/videos are copied into a new generation and only navigation/manifest metadata is rebuilt. FFmpeg re-encoding is unnecessary for that upgrade. Later unchanged scans skip normally. Failures/cancellation retain the previous generation.

Library records also contain `navigationProfile`, `navigationStatus`, `supportedButtons` and `unsupportedButtons`; settings displays those results. Logs record the interpretation stage, coverage and unresolved actions. Navigation and media profiles are versioned independently.

On-disk import manifests retain `playbackAvailable: false`; the [client API projection](scanned-library-client.md) calculates current availability and serves scanned libraries, assets and playback. The two embedded demos and their routes remain unchanged.

## Verification

Real isolated imports generated the exact reviewed maps for both discs: Robots has 114 supported actions and four unsupported playback intents; Raiders has 150 supported actions and seven unsupported actions/intents. Import checks exercised unchanged skipping, navigation-only upgrades without re-encoding, and cancellation preserving previous assets. Command-level checks cover reviewed-map equivalence, missing reviewed images, direct links, title/chapter resolution, audio, focus targets, conditional commands, cycles, missing chapters and changing snapshots. No installed server data was changed.
