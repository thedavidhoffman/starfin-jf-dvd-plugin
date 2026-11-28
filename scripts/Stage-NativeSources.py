"""Stage the Windows native build inputs in their original repository layout."""
import shutil
import sys
from pathlib import Path

FILES = (
    'scripts/Build-DvdCheckpoint.ps1',
    'scripts/Prepare-ProcessGuard.ps1',
    'scripts/Prepare-Zig.ps1',
    'scripts/Restore-ZigArchive.py',
    'scripts/DependencyDownloads.ps1',
    'scripts/Prepare-DvdNavigation.ps1',
    'tools/zig/windows.lock.json',
    'tools/dvdnav/checkpoint.c',
    'tools/dvdnav/native-packages.lock.json',
    'tools/dvdnav/sources.lock.json',
    'tools/dvdnav/README.md',
    'tools/process-guard/process-guard.c',
    'src/Starfin.Dvd.Plugin/LICENSE',
)


def stage(repo, destination):
    for name in FILES:
        target = destination / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(repo / name, target)
    (destination / 'README.txt').write_text(
        'Windows native sources, preserving repository-relative paths.\n'
        'Requires PowerShell, Python 3.11+, Windows tar, and internet for initial restore.\n'
        'From this directory run:\n'
        '  powershell -File scripts/Prepare-ProcessGuard.ps1\n'
        '  powershell -File scripts/Build-DvdCheckpoint.ps1\n'
        'Dependencies restore under tools/.generated; compiled outputs are under tools/process-guard/win-x64 and artifacts/build/native-checkpoint/win-x64.\n',
        encoding='utf-8')


if __name__ == '__main__':
    stage(Path(sys.argv[1]), Path(sys.argv[2]))
