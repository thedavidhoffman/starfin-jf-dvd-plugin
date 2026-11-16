# Generic scanner menu-action generation — 0.1.19

Navigation is generated from parsed DVD commands after extraction, before atomic
publication. There are no embedded reviewed maps, fingerprint dispatch, or override switches.
The IFO fingerprint remains structural identity evidence only.

The static resolver handles supported unconditional links, title/chapter jumps,
highlight selection and audio actions. When it cannot identify a starting screen,
bounded register-state exploration attempts the title-menu entry. Limits remain
512 steps per path and 256 screens. Unknown registers/commands and unsupported
playback features are reported, not guessed. See [the interpreter design](buck-rogers-navigation.md).

The current navigation profile is `starfin-menu-actions/4`. Scanning older profiles
rebuilds navigation while reusing unchanged valid media. Status can be `resolved-static`,
`partial` or `unsupported`; it can never be `reviewed`. A successful scan means
processing completed, not that all DVD interactions were resolved.

Client projection blocks old reviewed mappings with `rescan-required`, empty screens,
no initial/default selection and playback disabled. Rescan to replace them.
See [actual generic coverage and migration](demo-removal.md).

See [state reduction and command improvements](generic-navigation-0.1.19.md) for current coverage. Incoming focus is preserved on edges; equivalent states merge only after successor behavior is compared.
