# Artwork and unified image routes

First packaged in Windows plugin version **0.1.39**.

The configuration page has Libraries, Artwork, Logs and About tabs. Artwork follows
the approved mockup, without custom/default status labels. The home card and each
enabled library show a preview and Change image button. The Library cards section
(including its divider and description) appears only with two or more enabled
libraries, matching Starfin navigation. Home artwork is always available. Hiding
the section does not remove artwork for a remaining library. Reset to default appears
only when a custom reference exists. Upload/reset save immediately. The local
file picker selects an image from the administrator's computer, not the server.

JPEG/PNG uploads are limited to 10 MB, 8192 pixels per side and 40 megapixels.
The server verifies signatures, dimensions and processing through Jellyfin before
publishing the original upload. Unsupported or invalid images do not replace the
existing reference. Previews use 16:9 areas and contain the image without stretching
or cropping. Uploading a 16:9 image is recommended; no crop editor is included.

## Storage and lifecycle

The original fourth image selected during design (cyan/violet disc, no DVD logo)
is `src/Starfin.Dvd.Plugin/Assets/default-library.png`, embedded in the DLL. It is
the shared default for home and library cards. A versioned source copy is recreated
under Jellyfin's cache as needed for its image processor. It is not a custom upload.

```text
<Jellyfin data>/starfin-dvd/artwork/
  artwork.json
  home/<image-id>.jpg-or-png
  libraries/<library-id>/<image-id>.jpg-or-png
```

Generated UUID filenames prevent overwrites and provide persistent custom image tags.
The default tag is `default-` plus the SHA-256 of the bundled image, computed once
per process. Changing the bundled image changes its tag automatically. Successful
uploads publish a new UUID tag, even for identical bytes; reset restores the default
tag. Failed validation/publication leaves the previous reference unchanged. Files
are copied completely before their references are atomically published under the
store lock. Library artwork remains keyed by library ID.
Artwork settings are atomically replaced after the file is ready. Library images
are keyed by library ID; renaming preserves artwork, and ISO scans do not alter it.
Replacement/reset retires the previous file with a one-hour grace period.
Saving library removal queues background deletion of that library's generated artwork without the grace
period; canceled folder edits have no effect. Failed deletions are persisted and
retried at startup/every five minutes. Unreferenced generated uploads from interrupted
writes are also collected. Home artwork and unrelated files are not deleted by
library removal.

## Client handoff

Authenticated GET/HEAD routes:

```http
GET /Starfin/Dvd/Images/Home
GET /Starfin/Dvd/Images/Libraries/{libraryId}
GET /Starfin/Dvd/Images/Titles/{metadataId}/Poster
```

All support optional `width=1..2048`, preserving aspect ratio through Jellyfin's
image cache. Originals are not resized on disk. Home and enabled library images
fall back to the shared default. Unknown/disabled library IDs return 404.
Title posters keep their existing missing/visibility behavior (no generic poster
fallback). Library/title image responses use `Cache-Control: private, max-age=3600`.

Home artwork returns a quoted SHA-256 ETag for the actual image bytes (after resizing,
when requested). Without a nonempty `tag` parameter its cache policy is
`private, no-cache`: clients may store the image but must revalidate before reuse.
With a nonempty `tag` parameter it retains `private, max-age=3600`.
`width` alone does not make a URL versioned. Authenticated GET/HEAD requests with
a matching `If-None-Match` receive 304 with ETag/cache headers and no image body;
clients reuse the image they cached. Changed bytes return 200 with the current
image and ETag. Identical bytes keep the same ETag even after re-upload/reset.

Starfin's primary strategy is versioned URLs. Read `homeImageTag` from authenticated
`Starfin/Dvd/Info`, then request `Starfin/Dvd/Images/Home?tag=<homeImageTag>&width=600`.
No catalog fetch, automatic ETag revalidation, or random session parameter is needed
at startup. Unversioned Home requests retain ETag revalidation for other consumers;
a client without cached image bytes must make an unconditional request.

`GET Starfin/Dvd/Libraries` now returns top-level `artworkPath` for the home image,
plus `artworkPath` on each library. The individual library response also includes
`artworkPath`. Paths include `?tag=...` and are relative to the server base, like
poster paths. Use the supplied paths, append `&width=600` if desired, and preserve
the Jellyfin base path and Authorization header.

The exact image URL shapes are:

```text
Starfin/Dvd/Images/Home?tag=<homeImageTag>
Starfin/Dvd/Images/Libraries/{libraryId}?tag=<libraryImageTag>
Starfin/Dvd/Images/Titles/{metadataId}/Poster?tag=<posterImageTag>
```

Poster tags use the persisted poster filename identity, not metadata modification
time. Unchanged artwork tags survive renames, scans and restarts. Only `tag` is
recognized for image versioning; `v` is not a compatibility alias. A Home request
with only `v` is therefore unversioned. Supplied tags are cache keys, not requests
to retrieve historical images: these endpoints serve current artwork.

**The old `Starfin/Dvd/Metadata/{metadataId}/Poster` route is removed.** All returned
`posterPath` values now use `Images/Titles/.../Poster`. Refresh client catalog/metadata
to discard old cached URLs. No metadata migration or ISO rescan is required. Clients
that construct old URLs must change; clients using fresh supplied URLs need no
poster-specific routing logic. Starfin still needs UI work to use home/library images.

## Administrator API

Background cleanup retries failed artwork operations independently from generated
DVD data cleanup. A removed library's deletion job remains pending until both
parts succeed; source folders and ISO files are never deleted.

```http
GET    /Starfin/Dvd/Configuration/Artwork
PUT    /Starfin/Dvd/Configuration/Artwork/Home
DELETE /Starfin/Dvd/Configuration/Artwork/Home
PUT    /Starfin/Dvd/Configuration/Artwork/Libraries/{libraryId}
DELETE /Starfin/Dvd/Configuration/Artwork/Libraries/{libraryId}
```

Requires Jellyfin elevated permissions. PUT uses multipart form data with field
`image`; DELETE resets to the default. Responses contain `home: {name, imagePath,
canReset}` and `libraries: [{id, artwork: {name, imagePath, canReset}}]`.
Management responses disable caching. No local filesystem path is exposed here.


## Release status

Artwork shipped in 0.1.39; Home ETag handling and UI refinements in 0.1.40.
The `/Info` and `tag` contract shipped in 0.1.41.
