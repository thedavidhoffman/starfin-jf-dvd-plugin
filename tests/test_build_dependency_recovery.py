import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

ROOT = Path(__file__).resolve().parents[1]


def load(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / 'scripts' / (name + '.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class ZigRecoveryTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.archive = self.root / 'zig.zip'
        self.install = self.root / 'installed'
        self.restore = load('Restore-ZigArchive').restore
        with zipfile.ZipFile(self.archive, 'w') as package:
            package.writestr('zig/zig.exe', b'compiler')
            package.writestr('zig/lib/include/stddef.h', b'header')
            package.writestr('zig/lib/compiler_rt.zig', b'runtime')
        self.restore(self.archive, self.install)

    def test_missing_header_is_restored_with_compiler_present(self):
        header = self.install / 'zig/lib/include/stddef.h'
        header.unlink()
        self.restore(self.archive, self.install)
        self.assertEqual(header.read_bytes(), b'header')

    def test_same_size_corrupt_library_is_repaired(self):
        library = self.install / 'zig/lib/compiler_rt.zig'
        library.write_bytes(b'corrupt')
        self.restore(self.archive, self.install)
        self.assertEqual(library.read_bytes(), b'runtime')

    def test_valid_files_are_not_rewritten(self):
        compiler = self.install / 'zig/zig.exe'
        before = compiler.stat().st_mtime_ns
        self.restore(self.archive, self.install)
        self.assertEqual(compiler.stat().st_mtime_ns, before)


class FfmpegRecoveryTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.fetch = load('Fetch-DvdFfmpeg')
        self.fetch.TOOLS = self.root / 'tools'
        self.fetch.CACHE = self.root / 'downloads'
        self.fetch.CACHE.mkdir()
        archive = self.fetch.CACHE / 'ffmpeg.zip'
        with zipfile.ZipFile(archive, 'w') as package:
            package.writestr('ffmpeg/bin/ffmpeg.exe', b'verified executable')
            package.writestr('ffmpeg/LICENSE.txt', b'license')
        self.item = dict(rid='win-x64', archive=archive.name,
                         sha256=self.fetch.sha256(archive), bytes=archive.stat().st_size,
                         url='https://invalid.example/not-needed')
        self.record = self.fetch.TOOLS / 'win-x64/provenance.json'
        self.record.parent.mkdir(parents=True)

    def recover(self, contents):
        self.record.write_bytes(contents)
        with patch.object(self.fetch.urllib.request, 'urlopen', side_effect=AssertionError('Unexpected download')):
            record = self.fetch.acquire(self.item)
        self.assertEqual(record['sha256'], self.item['sha256'])
        self.assertEqual(json.loads(self.record.read_text())['rid'], 'win-x64')
        self.assertEqual((self.record.parent / 'ffmpeg.exe').read_bytes(), b'verified executable')

    def test_truncated_json_restores_from_verified_archive(self):
        self.recover(b'{"rid":')

    def test_wrong_json_shape_restores_from_verified_archive(self):
        self.recover(b'[]')

    def test_invalid_encoding_restores_from_verified_archive(self):
        self.recover(b'\xff')


class NativeSourceBundleTests(unittest.TestCase):
    def test_bundle_contains_native_build_scripts_and_transitive_inputs(self):
        with tempfile.TemporaryDirectory() as folder:
            destination = Path(folder)
            load('Stage-NativeSources').stage(ROOT, destination)
            required = [
                'scripts/Build-DvdCheckpoint.ps1', 'scripts/Prepare-ProcessGuard.ps1',
                'scripts/Prepare-Zig.ps1', 'scripts/DependencyDownloads.ps1',
                'scripts/Restore-ZigArchive.py', 'scripts/Prepare-DvdNavigation.ps1',
                'tools/zig/windows.lock.json', 'tools/dvdnav/checkpoint.c',
                'tools/dvdnav/native-packages.lock.json', 'tools/dvdnav/sources.lock.json',
                'tools/dvdnav/README.md', 'tools/process-guard/process-guard.c',
                'src/Starfin.Dvd.Plugin/LICENSE',
            ]
            for name in required:
                with self.subTest(name=name):
                    self.assertEqual((destination / name).read_bytes(), (ROOT / name).read_bytes())
            self.assertIn('scripts/Build-DvdCheckpoint.ps1', (destination / 'README.txt').read_text())


if __name__ == '__main__':
    unittest.main()
