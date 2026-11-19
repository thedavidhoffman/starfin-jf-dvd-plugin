# Title metadata and artwork

After automatic matching or manual **Identify title**, Starfin DVD retrieves movie
or series details from Jellyfin's enabled providers using the selected provider
identifiers. The matched provider takes precedence; other configured providers can
fill missing fields when their returned identifiers agree. No separate provider
account or API key is configured in this plugin.

Details include original title, overview, tagline, dates, provider runtime, ratings,
genres, studios, production countries, tags, cast/crew credits and roles, provider
identifiers and external links. Series may include status, airing days/time; movies
may include collection information. Availability depends on what Jellyfin's
providers expose. Empty fields are valid. We do not fetch season/episode catalogs,
person biographies, or cast portraits. Provider runtime is descriptive metadata,
not the duration or seek timeline of the selected DVD content.

## Existing libraries and scans

Run the normal library scan to backfill existing identified titles. DVD extraction
is skipped when its existing assets are current. Details and artwork are shared by
the title's related discs/sides and attempted once per title per scan.

Successful enrichment is stored and reused. A provider returning no image of a
particular type is a successful empty result, not a reason to keep requesting it.
Failed stages and missing files retry on a later scan without re-identifying the
title. Failures are logged and do not make DVDs unavailable. There is no separate
Refresh metadata button and ordinary scans do not periodically refresh successful
metadata. Identifying a title again replaces its old details/artwork association.

## Artwork

One preferred image is stored for each available type: **Poster, Backdrop, Logo,
Banner, Thumb, Art, Disc, Box, BoxRear**. Selection follows Jellyfin's enabled
image-provider order and preferred metadata language, with neutral/English
fallbacks. Existing posters are retained during backfill. Alternative image
galleries, episode art and chapter images are not downloaded.

Original JPEG/PNG files are stored beside the shared title record at
`starfin-dvd/metadata/{metadataId}/`. PNG transparency is preserved. Downloads are
limited to 10 MiB each and validated through Jellyfin's image processor, with a
40-megapixel limit and maximum 16,384 pixels per dimension.

Files have immutable, content-based names. A complete file is published before the
metadata references it. Unchanged images retain their tags across scans/restarts.
Replaced files are eligible for cleanup one hour after they become unreferenced,
regardless of their original file timestamps. Reusing an image cancels its retirement.
Publishing or reusing an image and saving its reference are synchronized with
retirement cleanup; downloads and image validation happen outside that lock.
Superseded title metadata is also reference-checked and retired for one hour before
background cleanup; existing unreferenced metadata starts that grace period when discovered.

## Client contract

Library browsing (`GET /Starfin/Dvd/Libraries/{libraryId}`) returns lightweight
metadata: name, year, type, premiereDate, status and posterPath. Each disc entry
also exposes `premiereDate` and a relative `metadataPath`. Related discs share
the same metadata endpoint. Overview, credits, provider IDs and additional artwork
are excluded from browsing responses.

`premiereDate` is the provider's full movie release/series premiere date, or null
when unavailable. It is not the DVD edition's release date. Clients can sort on
this field and use `year` as a fallback without inventing a displayed month/day.

Fetch `GET /Starfin/Dvd/Titles/{metadataId}/Metadata` for the full stored metadata
object, including name/year/type/overview, provider IDs, identification status,
posterPath and:

- `details`: the title details object, or null before successful enrichment.
- `artwork`: a map from artwork type to a relative, tagged image URL. Missing
  types are omitted. `artwork.Poster` matches the existing `posterPath`.
- `detailsMessage` and `artworkMessage`: nullable enrichment warnings.

The endpoint requires Jellyfin authentication and returns 404 for unknown records
or titles without a visible disc in an enabled library. It reads stored data only;
it does not initiate provider calls or scanning. Disc-manifest and administrator
configuration responses continue to include full metadata.

Example:

```json
{
  "name": "Example Title",
  "year": 1982,
  "details": {
    "tagline": "An example tagline",
    "genres": ["Adventure"],
    "runtimeSeconds": 5400,
    "people": [{"name": "Example Actor", "type": "Actor", "role": "Captain", "sortOrder": 0, "providerIds": {}}]
  },
  "artwork": {
    "Backdrop": "Starfin/Dvd/Images/Titles/00000000-0000-0000-0000-000000000001/Backdrop?tag=artwork-backdrop-example"
  }
}
```

Request images using `GET` or `HEAD` on
`/Starfin/Dvd/Images/Titles/{metadataId}/{imageType}`, with the usual authenticated
MediaBrowser request. Append `width=...` (1–2048) to use Jellyfin's image cache for
aspect-preserving resizing. Responses contain image bytes and use private
one-hour caching. The URLs are relative to the configured Jellyfin base path;
use the supplied tag as-is. Originals are not resized on disk.

Unknown types, unavailable files and titles without a visible disc in an enabled
library return 404. No new frontend behavior is required for existing poster
cards; richer title displays can consume the new fields as needed. Full schemas
are in [OpenAPI](openapi.yaml).
