# Open at the DVD menu — 0.1.24

Opening a session now walks authored startup through libdvdnav without encoding
or displaying the startup video. It stops at the first interactive menu. This
preserves a DVD's language/setup choices before its main menu without selecting a
button automatically. Native commands still execute and register state is retained.
No title names, hashes, sectors or prepared mappings influence production behavior.

Each search is limited to 99,000 native events and eight seconds, with repeated
noninteractive NAV sectors detected. Unpresented startup waits/stills are skipped.
If no interactive menu is found, the helper tries the current VM's Root Menu,
then Title Menu if Root is unavailable, followed by one bounded search. If that
also fails, it reopens the ISO and presents original startup normally. Cancellation
is checked throughout; the existing helper startup watchdog remains in force.

This behavior applies only to session opening. Once an interactive menu is shown,
button selections use the normal DVD flow. A language choice can therefore lead
to authored video before the next menu. The server does not infer button semantics
or skip user-selected content. Existing timed/dynamic menu limitations still apply.

No client contract change or rescan is required. Install the complete 0.1.24 package
while Jellyfin is stopped; it includes the updated native helper and prior fixes.

## Focused verification

`tools/Libdvdnav.BridgeCheck/check_opening_menus.py` uses the real native helper and
an isolated catalog. It asserts that no startup media is published before the menu.
All six test discs passed: Buck Rogers discs 1–3, Robots of Death, Raiders and
Pinocchio. Local runs reached menus in approximately 0.14–0.31 seconds (warm local
storage, not a performance guarantee). Robots reached its original main menu.
Pinocchio retained its language menu, and all three buttons selected the expected
native title/audio state. These fixture assertions are test data only.

Roku still needs to verify the visible transition from opening to menu. Discs that
exceed the probe budget may retain some original startup rather than opening directly.
