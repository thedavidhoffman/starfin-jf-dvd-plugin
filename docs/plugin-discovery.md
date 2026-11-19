# Plugin discovery

`/Info` replaces the original `/Version` endpoint in Windows package **0.1.41**.
Plugin and helper Release builds passed with no warnings or errors. This contract
has passed isolated authenticated HTTP checks; device/deployment checks are separate.
No compatibility alias is retained.

Starfin can detect the loaded plugin and read its version without loading libraries:

```http
GET {serverBaseUrl}/Starfin/Dvd/Info
Authorization: MediaBrowser ...
```

Preserve the configured Jellyfin base path (for example,
`https://server/jellyfin/Starfin/Dvd/Info`). Any authenticated user can call it;
administrator privileges are not required.

Successful response: **200 OK**, `Content-Type: application/json`,
`Cache-Control: no-store`:

```json
{ "version": "<loaded-plugin-version>", "homeImageTag": "<current-home-artwork-tag>" }
```

The version comes from the loaded plugin assembly in the same three-part format
as the About page. The example is not a fixed response. This endpoint does not
read library data, probe FFmpeg, or start a native helper. It works with no libraries
configured and confirms plugin availability, not library or playback readiness.
It reads only artwork settings and checks the referenced home file's existence.
The default tag is derived once per process from the embedded image bytes; discovery
does not extract or resize images, scan discs, or prepare playback.

- **404:** Discovery endpoint unavailable. The plugin could be absent, disabled,
  malfunctioned, or an older build without this endpoint. Check the configured base path.
- **401/403:** Authentication/access failure; do not interpret as plugin absence.
- **5xx or network failure:** Server/connectivity error; do not interpret as plugin absence.

Starfin calls `/Info` after authentication with a three-second client timeout, then
requests `Starfin/Dvd/Images/Home?tag=<homeImageTag>&width=600` directly. Treat the
tag as opaque and URL-encode it. Request `Starfin/Dvd/Libraries` only when the user
opens DVDs. Use each library's supplied `artworkPath` and each title's supplied
`posterPath`. No startup catalog fetch is needed.

`homeImageTag` uses the same source as the current Home `artworkPath` query value.
A concurrent artwork update can naturally occur between requests; the next `/Info`
request retrieves the new tag. Image tags identify the source artwork; HTTP ETags
identify the actual served bytes, including resizing. These are distinct validators.
