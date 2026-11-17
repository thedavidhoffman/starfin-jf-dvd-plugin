# Plugin settings — 0.1.20

The configuration page has Libraries, Logs, and About tabs. Libraries now
uses the poster workspace design: a library selector, searchable title grid and a
selected-title dialog. Cards group by metadata ID within a library (disc
ID is the fallback when metadata has not been created). One Identify action
applies to the shared title; its disc/side rows expose paths and errors on demand.
Missing records are omitted. Unmatched titles and failed imports remain visible
with placeholder artwork and status badges. No movie/series overview is shown.

With no libraries, Add library opens Jellyfin's server folder picker, then a
confirmation dialog with the chosen path and Save changes. Saved empty libraries
show Ready to scan. The library manager uses compact folder rows with an icon-only
Remove library action (tooltip, accessible name and 44px target). Add library opens
Jellyfin's picker; there is no Change action. Cancel, Escape and the header close
button discard unsaved definitions. Save changes applies additions/removals; ISO
files are not deleted. Scanning remains a separate action. The dialog redesign has
received source review only, without a new build, automated checks or browser preview.
See [library imports](library-import.md).

During a scan, the catalog refreshes every two seconds so new results appear.
Unchanged catalog data does not rebuild the grid; selection, keyboard focus and
expanded disc details are preserved where possible. The scan banner names the
library being processed and exposes cancellation only while running. Leaving the
page stops polling and image downloads, not server scanning.

Posters load lazily via authenticated requests to the existing width-aware poster
endpoint. Object URLs are reused within the page and revoked on leaving. No token
is placed in an image URL. Logs retain their existing behavior.
The library selector shows folder-derived library names, not full paths, at 400px
on desktop and shrinks to fit smaller screens. Scan library and then Manage folders
sit immediately beside it. The visible Library label is omitted; the dropdown keeps
an accessible name. Counts appear beneath the toolbar. Search is also capped at
400px with Needs identification immediately beside it; both rows wrap when needed.
Full paths remain in Manage folders. Switching libraries clears the title selection
and search. On narrower screens the toolbar wraps and title details use a nearly full-screen
dialog. Native controls, visible focus and labels support keyboard use.

The permanent Refresh library button is removed. Catalog loading still occurs on
page entry, during scans and after folder/metadata saves. A failed catalog request
reveals Retry; a successful request hides it. Changes made elsewhere while idle are
picked up on reopening the page. This toolbar change received source review only.

Focused scripted UI checks passed after authorization: folder add/change/cancel/save,
scan guards, duplicate/stale callbacks, empty state, grouped cards, single Identify,
disc/side ordering, selection/detail preservation, search/filter, refresh removal,
cleanup and base paths. All four scripts in the local preview parse successfully.
These use DOM/API doubles and do not certify browser rendering or Jellyfin styling.

`node tests/config-preview.cjs` serves the actual page with isolated fixtures at
`http://127.0.0.1:8765/`; append `?empty` for first-run setup. It reads local poster
files when available but never calls Jellyfin or writes production data. Visual
verification passed in VS Code's integrated browser at desktop and narrow widths:
grouped posters, selected-title details with one Identify action, the Identify
dialog, and empty-library/add/save flows. A filter-checkbox spacing issue found
during preview was corrected. The preview supplies fixture APIs, a mock folder
picker and substitute Jellyfin styling; live Jellyfin integration remains unverified.
After separate build/package authorization, the redesign was built as Windows
package 0.1.30. Plugin and native helper Release builds completed without warnings
or errors. Deployment and live Jellyfin verification remain pending.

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

## About tab

About replaces Diagnostics with installed plugin version, plugin directory, plugin
data directory and the project link. Paths are selectable and wrap on narrow screens.
Third-party credits show FFmpeg, libdvdnav and libdvdread, with versions derived
from acquisition records embedded during the build. FFmpeg displays its base release
number (for example, 9.0.2), with the full build identifier in a tooltip; the About
API retains the full identifier. The expandable license/source
section identifies packaged license and DVD-library source locations, includes
libdvdcss attribution, and links to upstream FFmpeg build/source information.

Admin-only `GET Starfin/Dvd/Configuration/About` returns
`{version, pluginDirectory, dataDirectory, components:[{name, version, purpose, url}]}`
with no-store caching. Installation location comes from the loaded plugin assembly;
data location comes from `ImportPaths.Root`. Existing reader Status/Refresh endpoints
and backend discovery remain available, but the page no longer calls them.

The isolated preview includes the About response. This change received source/diff
review only; no build, package, automated checks or browser verification was performed.

After subsequent build/package authorization, About, the folder dialog and the
library dropdown toolbar were packaged as `Starfin.Dvd.Plugin-0.1.31-win-x64.zip`.
Both plugin and native helper Release builds completed with zero warnings and
errors. These UI changes still await browser/live Jellyfin verification; no
deployment or additional automated checks were performed.

## Title dialog (0.1.33)

The sidebar is removed. Selecting a poster opens a centered 620px native dialog;
on screens up to 600px it uses nearly the full viewport. The close control stays
outside the scrolling content. The gallery retains its full width. Close/Escape
restores the gallery scroll position and focus to the selected card, falling back
to the library selector if the card has disappeared. Page exit closes the dialog.
Identification opens its existing dialog above title details; closing it returns
focus to Identify title. Catalog refresh preserves expanded disc rows and detail
scroll position. Poster loading includes the dialog. No playback/API changes.

Source review and build/package are authorized for this change. Browser/device
verification and automated UI checks have not been run.
