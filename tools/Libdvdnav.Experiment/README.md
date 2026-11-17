# libdvdnav experiment

Isolated Windows x64 console harness. Not referenced by the plugin or solution and
not included in its package. Uses public libdvdnav APIs for VM execution and the
existing raw-sector `NavReader` for button geometry/commands. No interpreter rules
or title-specific routing are added to the scanner.

From the repository root:

```powershell
./tools/Libdvdnav.Experiment/Prepare-Native.ps1
dotnet build tools/Libdvdnav.Experiment/Libdvdnav.Experiment.csproj -c Release --configfile tools/Libdvdnav.Experiment/NuGet.Config
./tools/Libdvdnav.Experiment/Run-Experiment.ps1 -Iso 'X:\DVD ISO\Disney\Pinocchio.iso' -Manifest '<path to scanned manifest.json>'
```

`Run-Experiment.ps1` is the Pinocchio experiment matrix (three first-screen choices,
then buttons 1 and 2). The console harness itself accepts arbitrary button paths:

```powershell
dotnet tools/Libdvdnav.Experiment/bin/Release/net10.0/Libdvdnav.Experiment.dll `
  artifacts/libdvdnav-experiment/native '<ISO>' '<manifest.json>' '<output-directory>' `
  --through-content --root-after-content 1,2
```

- Each path starts with a fresh native session, region 1, English language preferences.
- Default: stop at the first menu after completing the requested inputs, or at content.
- `--through-content`: consume content blocks without decoding until the next menu;
  subsequent button activation again stops at content. This preserves post-playback
  DVD commands while exploring. It does not stream video or measure playback startup.
- `--root-after-content`: explicitly request the DVD root menu at the first content
  reached after a menu choice. This simulates a separate user input, not automatic
  disc behavior. The request may itself start an intro title.
- Cap each run at 100,000 events / 60 seconds checked between native reads. Native
  I/O is synchronous; this is not a production process watchdog.
- Timed stills wait their declared duration within the budget. An indefinite still
  without detected buttons is an unresolved endpoint. WAIT events are acknowledged
  immediately because there are no decoder buffers.
- Reports distinguish menu, play, stop, error, and budget exhaustion. Budget exhaustion
  is an inconclusive trace, not a successful navigation result.
- Audio/subtitle values are native physical stream identifiers; the signed subtitle
  result may contain the disable flag. They are not yet plugin playback parameters.

Results live under `artifacts/libdvdnav-experiment/`: `results`, `continuations`,
`root-continuations`, and `deeper`. JSON records library version, modes, loaded native
module paths, DVD events, menu sectors, matched assets, buttons, and content locations.
Only the `physical` portion of stream-change events is recorded: the SPU `logical`
field was observed containing inconsistent values, so it is not used.

`native-packages.lock.json` pins official MSYS2 UCRT64 package URLs and SHA-256 hashes observed
on download. Hashes make reruns reproducible; package signatures were not verified.
Original package metadata, headers, and COPYING files remain in the ignored `packages`
directory. libdvdnav/libdvdread/libdvdcss declare GPL-2.0-or-later; libwinpthread declares
MIT and BSD-3-Clause-Clear. libwinpthread was prepared but not loaded in this run.
This is a local experiment, not a redistribution-ready native bundle. A release would
need corresponding source/license packaging and an audited dependency selection.

Bindings/harness follow the project's GPL-3.0 source license. No native implementation
was copied or ported into C#.

See [findings](../../.docs/libdvdnav-experiment.md).
