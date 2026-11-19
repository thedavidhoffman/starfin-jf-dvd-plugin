# return-to-menu-0.1.27 ? development record

Public documentation: [current contract](../docs/return-to-menu.md).

## Internal lifecycle and installation

Native commands/events now carry an internal generation. Navigation increments
it before the plugin accepts further native events; queued events from an old
encoder cannot resurrect its playback ID. The helper changes generation only
after stopping the old worker, and cancellation-related pipe errors are not
reported as playback failures. Generation is not part of the public client API.

The original libdvdnav handle owns the shared disc reader. Active duplicate and
checkpoint handles are freed before that owner. Checkpoints are bounded to one
per session and disappear on session cleanup. Authentication, base paths,
heartbeats, media ownership and temporary session-file cleanup are unchanged.

Install the matching helper with the plugin: replace the **entire `dvdnav`
folder**, not just the plugin DLL. An old helper is rejected with an explicit
protocol-mismatch message. Existing scan assets are reusable; no rescan is needed.

## Verification status

Source implementation complete. The separate native experiment covered 270 paths
and 810 restore/reactivate cycles; see [experiment report](menu-return-experiment.md).
That result does not validate this integration. Plugin and native helper Release
builds succeeded with zero warnings/errors after build/package authorization.
The Windows x64 0.1.27 ZIP was created successfully. Focused integration tests
were not run, and no deployment has been performed.
Roku verification remains necessary for focus restoration, local video-event
filtering, return while paused, and menu preview presentation.
