"""Stage runtime files from explicit inputs, never an accumulated build asset tree."""
import shutil
import sys
from pathlib import Path


def copy(source, target):
    target.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(source, target)


def stage(repo, helper, target, runtime):
    windows = runtime == 'win-x64'
    names = ['Starfin.Dvd.NativeHost' + ('.exe' if windows else ''),
             'Starfin.Dvd.NativeHost.dll', 'Starfin.Dvd.NativeHost.pdb',
             'Starfin.Dvd.NativeHost.deps.json', 'Starfin.Dvd.NativeHost.runtimeconfig.json']
    for name in names:
        copy(helper / name, target / name)
    if not windows:
        # Preserve the self-contained runtime and its diagnostic support.
        for path in helper.iterdir():
            if path.is_file() and (path.suffix in {'.dll', '.so'} or path.name == 'createdump'):
                copy(path, target / path.name)
    suffix = '.exe' if windows else ''
    copy(repo / f'tools/process-guard/{runtime}/dvd-process-guard{suffix}', target / f'dvd-process-guard{suffix}')
    for name in [f'ffmpeg{suffix}', f'dvd-media-bridge{suffix}', 'LICENSE.txt']:
        copy(repo / f'tools/decoder/{runtime}' / name, target / 'decoder' / name)
    slang = repo / f'tools/slangfx/{runtime}'
    for name in (['slangfx.exe', 'shaderc_shared.dll', 'LICENSE'] if windows else ['slangfx', 'slangfx.bin', 'LICENSE']):
        copy(slang / name, target / 'slangfx' / name)
    if not windows:
        for folder in ['lib', 'licenses']:
            for path in (slang / folder).iterdir():
                if path.is_file():
                    copy(path, target / 'slangfx' / folder / path.name)
    shaders = repo / 'src/Starfin.Dvd.NativeHost/Shaders'
    for path in shaders.rglob('*'):
        if path.is_file() and (path.suffix in {'.slang', '.slangp', '.png'} or path.name in {'LICENSE', 'COPYING', 'NOTICE'}):
            copy(path, target / 'slangfx' / path.relative_to(shaders))


if __name__ == '__main__':
    stage(*(Path(x) for x in sys.argv[1:4]), sys.argv[4])
