# Authored title timing fixtures

These are reduced scan-manifest structures for Doctor Who: Robot (title 4),
Logopolis (title 6), and Warriors' Gate (title 3). They retain the actual chapter,
cell, program, duration, and command data needed for eligibility checks. They contain
no media, local paths, user/session IDs, bookmarks, or server configuration.

All three have terminal `LinkTailPGC` cell commands, immediate GPRM assignments,
and a `CallSS` menu exit. HTTP session tests cover the original structures and mutations
representing invalid references, conditional commands, loops, unsupported operations,
and alternative menu-exit encodings.
