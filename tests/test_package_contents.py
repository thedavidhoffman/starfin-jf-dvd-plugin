"""Regression coverage for release ZIP completeness and exclusion rules."""
import importlib.util
from pathlib import Path
import tempfile
import unittest
import warnings
import zipfile

spec = importlib.util.spec_from_file_location('package_check', Path(__file__).resolve().parents[1] / 'scripts/Check-Package.py')
checker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(checker)


class PackageContentsTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.archive = Path(self.temp.name) / 'package.zip'

    def fixture(self, runtime, missing=(), extra=(), empty=(), nonexecutable=()):
        with zipfile.ZipFile(self.archive, 'w') as archive:
            for name in sorted(checker.expected_files(runtime) - set(missing)) + list(extra):
                item = zipfile.ZipInfo(name)
                item.create_system = 3
                item.external_attr = (0o100644 if name in nonexecutable else 0o100755) << 16
                archive.writestr(item, b'' if name in empty or name.endswith('/') else b'fixture')

    def test_current_platform_inventories_pass(self):
        for runtime in ('win-x64', 'linux-x64'):
            with self.subTest(runtime=runtime):
                self.fixture(runtime)
                checker.check(self.archive, runtime)

    def test_missing_runtime_assets_are_rejected(self):
        for runtime in ('win-x64', 'linux-x64'):
            for name in ('DiscUtils.Udf.dll', 'dvdnav/slangfx/presets/adjust/grain/grain.slang',
                         'dvdnav/slangfx/newpixie/shaders/newpixie/crtframe.png',
                         'dvdnav/Starfin.Dvd.NativeHost.pdb', 'dvdnav/slangfx/LICENSE'):
                with self.subTest(runtime=runtime, missing=name):
                    self.fixture(runtime, missing=[name])
                    with self.assertRaisesRegex(ValueError, 'missing='):
                        checker.check(self.archive, runtime)

    def test_missing_linux_private_libraries_are_rejected(self):
        for name in ('dvdnav/libhostfxr.so', 'dvdnav/slangfx/lib/libshaderc.so.1', 'ffmpeg/lib/libX11.so.6'):
            with self.subTest(missing=name):
                self.fixture('linux-x64', missing=[name])
                with self.assertRaises(ValueError):
                    checker.check(self.archive, 'linux-x64')

    def test_unexpected_files_and_empty_folders_are_rejected(self):
        for runtime in ('win-x64', 'linux-x64'):
            for name in ('dvdnav/experiment.exe', 'dvdnav/extra.dll', 'notes.txt',
                         'dvdnav/slangfx/unused.png', 'dvdnav/slangfx/cycle/', 'dvdnav/sources/test.cs'):
                with self.subTest(runtime=runtime, extra=name):
                    self.fixture(runtime, extra=[name])
                    with self.assertRaisesRegex(ValueError, 'unexpected='):
                        checker.check(self.archive, runtime)

    def test_same_preset_count_does_not_hide_a_replacement(self):
        self.fixture('win-x64', missing=['dvdnav/slangfx/presets/adjust/grain/grain.slangp'],
                     extra=['dvdnav/slangfx/unrelated.slangp'])
        with self.assertRaises(ValueError):
            checker.check(self.archive, 'win-x64')

    def test_empty_required_file_is_rejected(self):
        self.fixture('win-x64', empty=['DiscUtils.Udf.dll'])
        with self.assertRaisesRegex(ValueError, 'Empty package file'):
            checker.check(self.archive, 'win-x64')

    def test_linux_executable_permissions_are_required(self):
        self.fixture('linux-x64', nonexecutable=['dvdnav/createdump'])
        with self.assertRaisesRegex(ValueError, 'Not executable'):
            checker.check(self.archive, 'linux-x64')

    def test_duplicate_entries_are_rejected(self):
        with warnings.catch_warnings():
            warnings.simplefilter('ignore', UserWarning)
            self.fixture('win-x64', extra=['DiscUtils.Udf.dll'])
        with self.assertRaisesRegex(ValueError, 'Duplicate package entry'):
            checker.check(self.archive, 'win-x64')


if __name__ == '__main__':
    unittest.main()
