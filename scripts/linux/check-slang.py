"""Load every shipped preset with the packaged executable, on explicit test Vulkan."""
import re
import subprocess
from pathlib import Path

runtime = Path('/out/package/dvdnav/slangfx')
source = Path('/repo/src/Starfin.Dvd.Core/Encoding/DvdFilterCatalog.cs').read_text()
presets = re.findall(r'new\("([^"]+)", "([^"]+\.slangp)"', source)
assert len(presets) == 14
for name, relative in presets:
    result = subprocess.run([str(runtime / 'slangfx'), '--preset', str(runtime / relative),
                             '--width', '320', '--height', '240'],
                            input=bytes([128, 128, 128, 255]) * (320 * 240),
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=90)
    Path('/out/' + name + '-slang-check.log').write_bytes(result.stderr)
    assert result.returncode == 0 and len(result.stdout) == 320 * 240 * 4, (name, result.returncode, len(result.stdout), result.stderr.decode(errors='replace'))
    print('PASS packaged Linux Slang preset', name, flush=True)
