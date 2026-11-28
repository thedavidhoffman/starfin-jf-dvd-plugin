"""Validate every installed toolchain member against its verified ZIP; repair damage."""
import shutil
import sys
import zipfile
import zlib
from pathlib import Path


def matches(path, member):
    if not path.is_file() or path.stat().st_size != member.file_size:
        return False
    crc = 0
    with path.open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            crc = zlib.crc32(block, crc)
    return crc == member.CRC


def restore(archive, destination):
    destination = destination.resolve()
    with zipfile.ZipFile(archive) as package:
        for member in package.infolist():
            target = (destination / member.filename).resolve()
            if not target.is_relative_to(destination):
                raise ValueError('Unsafe toolchain archive path: ' + member.filename)
            if member.is_dir():
                continue
            if matches(target, member):
                continue
            target.parent.mkdir(parents=True, exist_ok=True)
            with package.open(member) as source, target.open('wb') as output:
                shutil.copyfileobj(source, output)
            if not matches(target, member):
                raise ValueError('Toolchain extraction verification failed: ' + member.filename)


if __name__ == '__main__':
    restore(Path(sys.argv[1]), Path(sys.argv[2]))
