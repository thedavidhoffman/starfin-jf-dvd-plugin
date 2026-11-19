# Menu buttons that activate on selection

First packaged in plugin version **0.1.38**.

Native session responses now include a boolean `autoAction` on every
`menu.buttons[]` entry. The value comes directly from the current DVD NAV button
data; no title-specific rules or rectangle-size heuristics are used.

```json
{ "id": 7, "x": 680, "y": 440, "width": 21, "height": 21,
  "up": 7, "down": 7, "left": 7, "right": 7, "autoAction": true }
```

This is an additive change to `starfin-dvd-session/1`. Existing IDs, directional
links, rectangles and the `button` command remain unchanged. The helper already
supplies the flag; the plugin previously omitted it from the client projection.
No rescan is needed. This is distinct from timed/forced button activation, which
this change does not implement.

## Starfin handling

- Treat a missing flag as `false` for older plugin versions.
- When directional input selects a destination with `autoAction: true`, send the
  existing `button` command immediately with that button ID, current revision and
  a new request ID. Do not require OK or leave focus parked on its rectangle.
- Keep the button in the navigation graph: these small authored buttons execute
  commands that can change pages, selection or DVD register state.
- Disable additional menu actions while that command is pending and apply the
  returned session state through the normal revision/generation handling.
- Do not repeatedly activate from status polling, redraws or replayed snapshots.
  The trigger here is user directional selection, not merely receiving a menu.
- Normal buttons still require OK. Preserve command deduplication/retry behavior:
  retry the same request ID for the same command rather than creating duplicates.
