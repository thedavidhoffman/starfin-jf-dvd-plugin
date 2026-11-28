"""Acquire the pinned DVD-FFmpeg candidates; does not build, package or execute them."""
import argparse
import concurrent.futures
import hashlib
import json
from pathlib import Path, PurePosixPath
import shutil
import tarfile
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parent.parent
TOOLS = ROOT / 'tools/ffmpeg'
CACHE = ROOT / 'tools/.generated/downloads/ffmpeg'

def sha256(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()

def acquire(item):
    destination = TOOLS / item['rid']
    record_path = destination / 'provenance.json'
    try:
        record = json.loads(record_path.read_text(encoding='utf-8'))
    except (OSError, ValueError):
        record = None
    if isinstance(record, dict):
        binary = destination / ('ffmpeg.exe' if item['rid'].startswith('win-') else 'ffmpeg')
        if (all(record.get(key) == value for key, value in item.items())
                and binary.exists() and sha256(binary) == record.get('executableSha256')
                and (destination / 'archive-inventory.json').exists()
                and any((destination / 'upstream').rglob('LICENSE.txt'))):
            print(f"Verified existing FFmpeg: {item['rid']}", flush=True)
            return record
    archive = CACHE / item['archive']
    if not archive.exists() or sha256(archive) != item['sha256']:
        partial = archive.with_suffix(archive.suffix + '.part')
        print(f"Downloading {item['rid']} ({item['bytes'] / 1000000:.1f} MB)...", flush=True)
        request = urllib.request.Request(item['url'], headers={'User-Agent': 'Starfin-DVD-POC'})
        with urllib.request.urlopen(request, timeout=120) as response, partial.open('wb') as output:
            shutil.copyfileobj(response, output, 1024 * 1024)
        if partial.stat().st_size != item['bytes'] or sha256(partial) != item['sha256']:
            raise ValueError(f"Archive integrity mismatch: {item['rid']}")
        partial.replace(archive)
    destination = TOOLS / item['rid']
    destination.mkdir(parents=True, exist_ok=True)
    executable = 'ffmpeg.exe' if item['rid'].startswith('win-') else 'ffmpeg'
    inventory = []
    found = False

    def copy_member(name, size, open_stream):
        nonlocal found
        relative = PurePosixPath(name)
        if relative.is_absolute() or '..' in relative.parts or any(':' in part for part in relative.parts):
            raise ValueError('Unsafe archive member: ' + name)
        inventory.append(dict(path=name, bytes=size))
        is_executable = relative.name == executable
        is_metadata = size <= 8 * 1024 * 1024 and (
            relative.suffix.lower() in {'.txt', '.md', '.info', '.json', '.html'}
            or relative.name.upper().startswith(('LICENSE', 'COPYING', 'README', 'BUILDINFO', 'NOTICE')))
        if not is_executable and not is_metadata:
            return
        if is_executable and found:
            raise ValueError('More than one FFmpeg executable in archive')
        target = destination / executable if is_executable else destination / 'upstream' / Path(*relative.parts)
        if not target.resolve().is_relative_to(destination.resolve()):
            raise ValueError('Archive destination escapes runtime directory')
        target.parent.mkdir(parents=True, exist_ok=True)
        with open_stream() as source, target.open('wb') as output:
            shutil.copyfileobj(source, output, 1024 * 1024)
        if is_executable:
            found = True
            target.chmod(0o755)

    if zipfile.is_zipfile(archive):
        with zipfile.ZipFile(archive) as package:
            for member in package.infolist():
                if not member.is_dir():
                    copy_member(member.filename, member.file_size, lambda m=member: package.open(m))
    else:
        with tarfile.open(archive, 'r:xz') as package:
            for member in package:
                if member.isfile():
                    copy_member(member.name, member.size, lambda m=member: package.extractfile(m))
    if not found:
        raise ValueError(f'No {executable} in {archive.name}')
    binary = destination / executable
    provenance = dict(item, executable=executable, executableBytes=binary.stat().st_size,
                      executableSha256=sha256(binary), validation='Archive SHA-256 verified; executable not run.',
                      redistributionStatus='Candidate only; corresponding-source and dependency-license bundle not yet completed.')
    (destination / 'provenance.json').write_text(json.dumps(provenance, indent=2) + '\n', encoding='utf-8')
    (destination / 'archive-inventory.json').write_text(json.dumps(inventory, indent=2) + '\n', encoding='utf-8')
    print(f"Acquired {item['rid']}: FFmpeg {binary.stat().st_size / 1000000:.1f} MB; checksum verified.", flush=True)
    return provenance

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--runtime', choices=['win-x64', 'linux-x64', 'linux-arm64', 'osx-arm64'])
    args = parser.parse_args()
    CACHE.mkdir(parents=True, exist_ok=True)
    entries = json.loads((TOOLS / 'downloads.lock.json').read_text(encoding='utf-8'))
    if args.runtime:
        entries = [item for item in entries if item['rid'] == args.runtime]
        if not entries:
            raise ValueError('Runtime missing from FFmpeg lock')
    results = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        futures = [pool.submit(acquire, item) for item in entries]
        for future in concurrent.futures.as_completed(futures):
            results.append(future.result())
    print(f"Acquired {len(results)} platform candidates. No binaries executed; no plugin package changed.")
