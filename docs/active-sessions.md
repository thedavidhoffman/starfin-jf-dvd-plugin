# Active DVD sessions

The plugin configuration **Sessions** tab lists live DVD sessions, including client/device,
authenticated Jellyfin user, disc name and authored title number (when known), state,
selected/applied filter, and last activity. The visible client column shows device
name, app name, and version; device IDs remain in the API and diagnostic logs rather
than the row text. It covers this plugin's DVD playback only.

`GET /Starfin/Dvd/Configuration/ActiveSessions` requires elevated Jellyfin access and
returns `{ "sessions": [...] }` with `Cache-Control: no-store`. See `openapi.yaml` for
the response contract. The manager copies an allowlisted snapshot under each session's
lock; the controller resolves current user names after those locks are released.
Snapshots never touch activity timestamps or extend session leases. Stopped, failed,
and resource-released sessions are excluded. A disconnected device remains visible
until normal session cleanup (currently a 120-second inactivity timeout).

The tab refreshes every five seconds after the previous request completes while both
the page and tab are visible. Returning triggers an immediate refresh. Existing rows
remain during refresh; failures preserve the previous snapshot with a stale warning.
Each session request has a ten-second deadline, including reading its response body.
A timeout preserves the list with a stale warning and retries after five seconds.
Leaving the page or hiding the tab cancels the in-flight session request.
Responses belonging to an earlier page/tab lifecycle are discarded. The status area
shows initial loading and refresh errors, and clears after a successful refresh;
the refresh interval is explained only in the introductory text.

State is server-observed: preparing until client startup acknowledgement, playing or
paused after acknowledgement, DVD menu, or still frame. An encoder reaching the end
does not imply the device has finished consuming the stream. Buffering is not inferred.
Unknown users/devices are labeled explicitly; the authored title number is not an
episode name. Filter names come from the discovery catalog, with IDs as a fallback.

Client metadata is captured from Jellyfin's parsed authorization context when the
session is created. Missing metadata remains supported. Device IDs are diagnostic
labels, not proof of identity and not session ownership keys. Existing Roku requests
already send this metadata; no Roku change is required for this view.

When playback diagnostics are enabled, HTTP request events additionally include
`userId`, `deviceId`, `deviceName`, `client`, and `clientVersion`. Device fields are
limited to 256 characters and stripped of control characters. Tokens, authorization
headers, and full request URLs are never included. Session ownership and command
authorization continue to use the existing authenticated token logic.
