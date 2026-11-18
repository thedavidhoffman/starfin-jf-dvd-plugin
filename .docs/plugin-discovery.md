# Plugin discovery

First packaged in plugin version **0.1.36**.

Starfin can detect the loaded plugin and read its version without loading libraries:

```http
GET {serverBaseUrl}/Starfin/Dvd/Version
Authorization: MediaBrowser ...
```

Preserve the configured Jellyfin base path (for example,
`https://server/jellyfin/Starfin/Dvd/Version`). Any authenticated user can call it;
administrator privileges are not required.

Successful response: **200 OK**, `Content-Type: application/json`,
`Cache-Control: no-store`:

```json
{ "version": "0.1.36" }
```

The version comes from the loaded plugin assembly in the same three-part format
as the About page. The example is not a fixed response. This endpoint does not
read library data, probe FFmpeg, or start a native helper. It works with no libraries
configured and confirms endpoint availability, not playback readiness.

- **404:** Discovery endpoint unavailable. The plugin could be absent, disabled,
  malfunctioned, or an older build without this endpoint. Check the configured base path.
- **401/403:** Authentication/access failure; do not interpret as plugin absence.
- **5xx or network failure:** Server/connectivity error; do not interpret as plugin absence.

After successful discovery, request `Starfin/Dvd/Libraries` for the catalog.
There is no capabilities payload in this endpoint.
