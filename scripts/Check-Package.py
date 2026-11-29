"""Validate release ZIPs against reviewed, platform-specific runtime inventories."""
import json
from pathlib import Path, PurePosixPath
import stat
import sys
import zipfile


def expected_files(runtime):
    if runtime not in {'win-x64', 'linux-x64'}:
        raise ValueError(f'Unsupported runtime: {runtime}')
    path = Path(__file__).parent / 'package-manifests' / f'{runtime}.json'
    return set(json.loads(path.read_text(encoding='utf-8')))


def check(path, runtime):
    required = expected_files(runtime)
    directories = {str(parent) + '/' for name in required
                   for parent in PurePosixPath(name).parents if str(parent) != '.'}
    with zipfile.ZipFile(path) as archive:
        entries = {}
        for item in archive.infolist():
            name = item.filename.replace('\\', '/')
            if name in entries:
                raise ValueError(f'Duplicate package entry: {name}')
            entries[name] = item
        files = {name for name in entries if not name.endswith('/')}
        missing = required - files
        unexpected = files - required
        unexpected.update(name for name in entries if name.endswith('/') and name not in directories)
        if missing or unexpected:
            raise ValueError(f'Package inventory mismatch; missing={sorted(missing)}; unexpected={sorted(unexpected)}')
        for name in required:
            if entries[name].file_size == 0:
                raise ValueError(f'Empty package file: {name}')
        if runtime == 'linux-x64':
            executables = {'dvdnav/Starfin.Dvd.NativeHost', 'dvdnav/dvd-process-guard',
                           'dvdnav/createdump', 'dvdnav/decoder/ffmpeg', 'dvdnav/decoder/dvd-media-bridge',
                           'dvdnav/slangfx/slangfx', 'dvdnav/slangfx/slangfx.bin',
                           'ffmpeg/ffmpeg', 'ffmpeg/ffmpeg.bin'}
            for name in executables:
                if not (entries[name].external_attr >> 16) & stat.S_IXUSR:
                    raise ValueError(f'Not executable: {name}')
    print(f'PASS {runtime} complete runtime inventory, symbols and executable permissions')


if __name__ == '__main__':
    check(*sys.argv[1:])
