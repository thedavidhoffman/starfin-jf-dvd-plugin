# Startup playback correction — 0.1.23

The live Buck Rogers disc 2 session on November 17 started and encoded its first
unit successfully. Starfin then sent `playbackFailed`. The server intentionally
killed the helper, but its exit observer overwrote the original error with
"Native DVD helper exited." Failed sessions now retain their first error and
ignore late native events during shutdown.

Reproducing that startup unit produced one silent video frame (0.033367 seconds)
with `EXT-X-TARGETDURATION:0`. Finished playlists now use a minimum target of one
second. The frame, segment duration, timestamps, audio and playback quality are
unchanged. This is a focused Roku compatibility fix; device verification is still
needed to determine whether the very short clip itself needs different handling.

The authenticated HTTP startup checks cover all six local test discs and verify
positive target durations and preservation of client playback errors after helper
shutdown. Run with `--library-live --startup-only` against an isolated catalog.

The session contract remains `starfin-dvd-session/1`. No rescan or frontend API
change is required. Replace the full package while Jellyfin is stopped; this update
changes both the plugin and native helper. It includes the manifest assembly
allowlist that prevents Jellyfin from loading native DLLs as managed assemblies.
