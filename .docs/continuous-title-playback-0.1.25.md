# Continuous title playback — 0.1.25

Pinocchio's Fast Play screen contains timed button data within title video.
The helper previously ended a playback unit at every button-bearing NAV packet,
although it only presents interactive menus in DVD menu domains. That created
successive tiny HLS units. Starfin displayed its previous language-menu image
while buffering each new unit, making playback appear to jump between screens.

Button data now triggers a menu presentation boundary only in a menu domain.
Inside a title, repeated button-bearing packets continue through the same encoder
and playback ID. Existing title/PGC/domain/audio changes, hops, waits and stills
remain boundaries. Native DVD commands and client-completion gating are unchanged.
This is generic behavior with no title-specific production rules.

Buttons over title video remain unsupported. Fast Play follows its authored
sequence without those controls; this update does not automatically skip trailers
or select Fast Play options. Encoding quality and the session API are unchanged.

The native-host regression check follows English selection through title 11,
Fast Play (title 12) and its following title. It checks continuous Fast Play media,
finite HLS completion, the client-completion barrier and subsequent menu requests.
The menu checks cover all six existing test discs.

Local results: Fast Play produced one 18.018-second unit and continued to title 38
only after client completion. Its video and audio decoded successfully. The native
host check also passed pause/resume and the subsequent Root Menu request. Opening
menu checks passed on all six discs, including all three Pinocchio language choices.

Install the full package while Jellyfin is stopped, including the updated
`dvdnav/` helper. No rescan or frontend API changes are required. Roku verification
must confirm continuous Fast Play presentation and absence of repeated stale-menu
flashes. Any remaining buffering fallback issue is separate client work.
