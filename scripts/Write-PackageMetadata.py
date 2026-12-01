"""Write the same Jellyfin plugin metadata for each release platform."""
import argparse
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stage', type=Path)
    parser.add_argument('--assembly-version')
    args = parser.parse_args()

    root = Path(__file__).resolve().parent.parent
    project = root / 'src/Starfin.Dvd.Plugin/Starfin.Dvd.Plugin.csproj'
    version = ET.parse(project).findtext('.//Version')
    if not version or len(version.split('.')) != 3 or not all(p.isdecimal() for p in version.split('.')):
        raise ValueError('Expected a three-part plugin version in the project file')
    version += '.0'
    if args.assembly_version is not None and args.assembly_version != version:
        raise ValueError(f'Assembly version {args.assembly_version} differs from project version {version}')

    assemblies = sorted(p.name for p in args.stage.glob('*.dll'))
    if 'Starfin.Dvd.Plugin.dll' not in assemblies:
        raise ValueError('Missing plugin assembly in the staging directory')
    manifest = {
        'category': 'General',
        'changelog': 'Includes interactive DVD menus, resume, selectable video filters, and playback diagnostics.',
        'description': 'Play DVD ISO images through the Starfin Roku client for Jellyfin, with interactive original DVD menus, chapter navigation, audio selection, and access to bonus features.',
        'guid': 'ac620b96-557e-44ee-874f-59d66172a67b',
        'name': 'Starfin DVD',
        'overview': 'DVD ISO support for compatible Starfin clients',
        'owner': 'Starfin',
        'targetAbi': '12.0.0.0',
        'version': version,
        'imagePath': 'plugin-image.png',
        # Keep isolated helper and native libraries out of Jellyfin's loader.
        'assemblies': assemblies,
    }
    (args.stage / 'meta.json').write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf-8', newline='\n')


if __name__ == '__main__':
    main()
