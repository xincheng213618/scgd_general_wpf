import argparse
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from zipfile import ZipFile

import build_web_package as web_package


class WheelhouseTests(unittest.TestCase):
    def write_wheel(self, directory, name, version, *dependencies):
        wheel_name = f"{name.replace('-', '_')}-{version}"
        with ZipFile(directory / f'{wheel_name}-py3-none-any.whl', 'w') as wheel:
            metadata = ['Metadata-Version: 2.1', f'Name: {name}', f'Version: {version}']
            metadata.extend(f'Requires-Dist: {requirement}' for requirement in dependencies)
            wheel.writestr(f'{wheel_name}.dist-info/METADATA', '\n'.join(metadata) + '\n\n')

    def test_wheelhouse_requires_python_310_dependencies_without_inactive_markers(self):
        for typing_extensions in (None, '4.13.1', '4.13.2'):
            with self.subTest(typing_extensions=typing_extensions), TemporaryDirectory() as directory:
                root = Path(directory)
                wheels = root / 'wheels'
                wheels.mkdir()
                lock = root / 'requirements-package.txt'
                pins = ['cryptography==50.0.2']
                self.write_wheel(
                    wheels, 'cryptography', '50.0.2',
                    'typing-extensions>=4.13.2; python_full_version < "3.11"',
                    'new-runtime; python_version >= "3.11"',
                    'unix-only; sys_platform != "win32"',
                    'optional; extra == "ssh"',
                )
                if typing_extensions:
                    pins.append(f'typing-extensions=={typing_extensions}')
                    self.write_wheel(wheels, 'typing-extensions', typing_extensions)
                lock.write_text('\n'.join(pins), encoding='utf-8')

                if typing_extensions is None:
                    with self.assertRaisesRegex(ValueError, r'no matching package is locked'):
                        web_package.verify_wheelhouse(wheels, lock)
                elif typing_extensions == '4.13.1':
                    with self.assertRaisesRegex(ValueError, r'lock pins typing-extensions==4\.13\.1'):
                        web_package.verify_wheelhouse(wheels, lock)
                else:
                    self.assertEqual(web_package.verify_wheelhouse(wheels, lock)[0], 2)


class DirectoryPackageTests(unittest.TestCase):
    def setUp(self):
        workspace = TemporaryDirectory()
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name)
        self.options = argparse.Namespace(
            source_path=self.root, revision=None, source_commit=None, git=None,
            output_directory=self.root / 'output', python_requirements_lock=None, keep_staging=False,
        )
        for name, content in {
            'Web/Backend/app.py': 'APP = 1',
            'Web/Backend/app_setup.py': '',
            'Web/Backend/config_loader.py': 'DATA_DIR = "COLORVISION_WEB_DATA_DIR"',
            'Web/Backend/requirements.txt': 'flask',
            'Web/Backend/routes/api.py': 'ROUTE = 1',
            'Web/Backend/routes/test_api.py': 'TEST = True',
            'Web/Backend/config.json': 'local config',
            'Web/Backend/marketplace.db': 'local data',
            'Web/Frontend/package.json': '{}',
            'Web/Frontend/package-lock.json': '{}',
            'Web/Frontend/index.html': 'source template',
            'Web/Frontend/src/home.ts': 'export const home = 1',
            'Web/Frontend/src/.env': 'local env',
            'Web/Frontend/node_modules/dependency.js': 'local dependency',
            'Web/Frontend/dist/index.html': 'old build',
        }.items():
            self.write(name, content)

    def write(self, name, content):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding='utf-8')

    def build_frontend(self, _options, frontend):
        self.assertFalse((frontend / 'dist').exists())
        self.assertFalse((frontend / 'node_modules').exists())
        self.assertFalse((frontend / 'src' / '.env').exists())
        self.assertTrue((frontend / 'src' / 'home.ts').is_file())
        dist = frontend / 'dist'
        (dist / '.vite').mkdir(parents=True)
        (dist / '.vite' / 'manifest.json').write_text('{}', encoding='utf-8')
        (dist / 'index.html').write_text('new build', encoding='utf-8')
        return {}

    def test_directory_source_yields_stable_package_and_hashes_only_selected_input(self):
        with patch.object(web_package, 'run_frontend', side_effect=self.build_frontend):
            first = web_package.build(self.options)
            self.write('Web/Backend/config.json', 'changed local config')
            same_source = web_package.build(self.options)
            self.write('Web/Frontend/src/home.ts', 'export const home = 2')
            changed_source = web_package.build(self.options)

        self.assertEqual(first['sha256'], same_source['sha256'])
        self.assertNotEqual(first['sourceSha256'], changed_source['sourceSha256'])
        self.assertNotEqual(first['releaseId'], changed_source['releaseId'])
        with ZipFile(first['zipPath']) as archive:
            manifest = json.loads(archive.read('manifest.json'))
            self.assertEqual(manifest['schemaVersion'], 2)
            self.assertEqual(manifest['sourceKind'], 'directory')
            self.assertEqual(manifest['sourceSha256'], first['sourceSha256'])
            self.assertNotIn('commit', manifest)
            self.assertEqual(archive.read('Frontend/dist/index.html'), b'new build')
            self.assertIn('Backend/routes/api.py', archive.namelist())
            self.assertNotIn('Backend/routes/test_api.py', archive.namelist())
            self.assertNotIn('Backend/config.json', archive.namelist())
            self.assertNotIn('Backend/marketplace.db', archive.namelist())

    def test_directory_source_fails_for_missing_input(self):
        (self.root / 'Web/Frontend/package-lock.json').unlink()
        with self.assertRaisesRegex(ValueError, 'Missing required Web sources: Web/Frontend/package-lock.json'):
            web_package.directory_sources(self.root)

    def test_directory_source_refuses_links_in_selected_paths(self):
        try:
            (self.root / 'Web/Frontend/src/linked.ts').symlink_to(self.root / 'Web/Frontend/src/home.ts')
        except OSError as error:
            self.skipTest(f'Cannot create a symbolic link on this host: {error}')
        with self.assertRaisesRegex(ValueError, 'Selected source is a link'):
            web_package.directory_sources(self.root)


if __name__ == '__main__':
    unittest.main()
