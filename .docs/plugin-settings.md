# Plugin settings — 0.1.20

The configuration page has Libraries, Logs, and Diagnostics tabs. Libraries includes
scan progress/results and per-disc Identify controls. Add/change folders using Jellyfin's server directory picker,
save libraries, then scan. See [library imports](library-import.md).

Prepared-title location fields and per-demo status are removed. Unknown legacy XML
configuration fields are ignored; stored library definitions remain in `libraries.json`.
No path beside the plugin DLL is implicitly treated as an ISO library.

Admin-only `GET Starfin/Dvd/Configuration/Status` and `POST .../Refresh` return
`{reader:{state,path,message}}`. Refresh reruns capability discovery. No demo disc
list or default ISO directory is returned. Responses use camelCase and no-store.
Library and log endpoints retain compatibility; configuration Libraries adds a metadata dictionary.
See [metadata and Identify](metadata-0.1.20.md) for new routes. Frontend URLs preserve Jellyfin base paths.

The bundled FFmpeg is preferred, followed by Jellyfin's encoder and PATH candidates.
No machine-specific legacy FFmpeg path or executable override setting remains.
Menu preview streaming uses Jellyfin's encoder.
