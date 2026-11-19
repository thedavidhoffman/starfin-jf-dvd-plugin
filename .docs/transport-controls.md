# transport-controls ? development record

Public documentation: [current contract](../docs/transport-controls.md).

## Status and verification

Packaged as 0.1.26 for Windows x64 on 2026-11-17 after build/package authorization.
Plugin and native helper Release builds succeeded with zero warnings/errors;
the package script verified bundled dependency hashes and managed assembly entries.
No rescan is needed. No tests added or changed, test suites run, deployment or
device checks performed for this change. Roku still needs
verification of local pause/buffering, menu navigation from pause, stale-event
handling, HLS authentication and cleanup when verification is authorized.
