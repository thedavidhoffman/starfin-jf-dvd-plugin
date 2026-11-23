"""Assemble private Slang dependencies; keep software Vulkan outside the package."""
import hashlib
import json
import re
import shutil
import subprocess
from pathlib import Path

source = Path('/repo/tools/slangfx/linux-x64')
target = Path('/work/repo/tools/slangfx/linux-x64')
target.mkdir(parents=True, exist_ok=True)
lock = json.loads(Path('/repo/tools/slangfx/linux.lock.json').read_text())
# Upstream build.14 declares external textures but never populates them. NewPixie's
# optional frame image is disabled (use_frame=0), yet shaderc retains its sampler.
# Remove ONLY that disabled image overlay in the disposable Linux source copy.
# This preserves the active CRT effect and the untouched Windows/original preset.
shader = Path('/work/repo/src/Starfin.Dvd.NativeHost/Shaders/newpixie/shaders/newpixie/newpixie-crt.slang')
original = shader.read_text()
assert '#pragma parameter use_frame "Use Frame Image" 0.0' in original
patched = original.replace('layout(set = 0, binding = 5) uniform sampler2D frametexture;',
                           '// Linux build.14: disabled frame-image sampler omitted (unbound upstream).')
start = patched.index('    /* Frame */')
end = patched.index('    FragColor', start)
patched = patched[:start] + '    // Optional frame image is disabled in the headless runtime.\n' + patched[end:]
shader.write_text(patched)
lock['newpixieCompatibility'] = dict(reason='Remove unbound optional frame-image sampler; use_frame remains disabled.',
    originalSha256=hashlib.sha256(original.encode()).hexdigest(), patchedSha256=hashlib.sha256(patched.encode()).hexdigest())
for name, digest in lock['files'].items():
    assert hashlib.sha256((source / name).read_bytes()).hexdigest() == digest, name
    shutil.copyfile(source / name, target / ('slangfx.bin' if name == 'slangfx' else name))
shutil.copyfile('/repo/scripts/linux/slangfx.sh', target / 'slangfx')
for name in ['slangfx', 'slangfx.bin']:
    (target / name).chmod(0o755)

def dependencies(binary, destination):
    destination.mkdir(parents=True, exist_ok=True)
    output = subprocess.check_output(['ldd', str(binary)], text=True)
    assert 'not found' not in output, output
    for name, path in re.findall(r'(\S+) => (/\S+)', output):
        if name in {'libc.so.6', 'libm.so.6', 'libpthread.so.0', 'libdl.so.2', 'librt.so.1'}:
            continue
        shutil.copyfile(path, destination / name)

dependencies(target / 'slangfx.bin', target / 'lib')
(target / 'licenses').mkdir(exist_ok=True)
for package in ['libshaderc1', 'libvulkan1', 'libstdc++6', 'libgcc-s1']:
    shutil.copyfile('/usr/share/doc/' + package + '/copyright', target / 'licenses' / (package + '.txt'))
lock['bundledFiles'] = {str(p.relative_to(target)): hashlib.sha256(p.read_bytes()).hexdigest()
                        for p in target.rglob('*') if p.is_file()}
lock['packages'] = subprocess.check_output(['dpkg-query', '-W', 'libshaderc1', 'libvulkan1'], text=True).splitlines()
(target / 'provenance.json').write_text(json.dumps(lock, indent=2) + '\n')

# This explicit CPU renderer is for CI compatibility checks, never distribution.
test = Path('/out/test-vulkan')
test.mkdir(exist_ok=True)
icd = next(Path('/usr/share/vulkan/icd.d').glob('*lvp*.json'))
data = json.loads(icd.read_text())
driver = Path(data['ICD']['library_path'])
if not driver.is_absolute():
    driver = Path('/usr/lib/x86_64-linux-gnu') / driver
shutil.copyfile(driver, test / driver.name)
dependencies(driver, test / 'lib')
data['ICD']['library_path'] = str(test / driver.name)
(test / 'lvp.json').write_text(json.dumps(data))
