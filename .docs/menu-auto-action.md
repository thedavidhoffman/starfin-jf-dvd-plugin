# menu-auto-action ? development record

Public documentation: [current contract](../docs/menu-auto-action.md).

The Aristocats contains small automatic-action navigation buttons, including a
21-by-21 rectangle at (680, 440). This explains why treating every button as an
ordinary focus target can strand navigation until the user presses OK. Starfin
must consume the new flag to complete the fix; exposing it alone cannot change
an older client's focus behavior.

Verification: source/diff review and plugin/helper builds passed with zero
warnings/errors. The Windows 0.1.38 ZIP was checked for version, required bundled
dependencies and matching built binaries. No device check performed.
