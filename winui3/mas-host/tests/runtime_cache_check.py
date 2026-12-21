import contextlib
import hashlib
import io
import json
import re
import sys
import tempfile
import zipfile
from pathlib import Path


HOST_ROOT = Path(__file__).resolve().parents[1]
if str(HOST_ROOT) not in sys.path:
    sys.path.insert(0, str(HOST_ROOT))

import package_runtime as runtime


SDK = '0.1.0'
MAS_REPOSITORY = 'https://github.com/AUTO-MAS-Project/AUTO-MAS'
MAS_COMMIT = 'a' * 40
MAS_SOURCE = f'{MAS_REPOSITORY}/tree/{MAS_COMMIT}'
PLATFORM = {'os': 'windows', 'arch': 'x64'}
PYTHON = {
    'implementation': 'cpython',
    'version': '3.12.10',
    'build': 'CPython 3.12.10 test build',
}
REQUIREMENTS_SHA = '1' * 64


@contextlib.contextmanager
def _patched(module, **values):
    previous = {name: getattr(module, name) for name in values}
    for name, value in values.items():
        setattr(module, name, value)
    try:
        yield
    finally:
        for name, value in previous.items():
            setattr(module, name, value)


def _write(path, content):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    if isinstance(content, bytes):
        path.write_bytes(content)
    else:
        path.write_text(content, encoding='utf8', newline='\n')


def _fixture(root):
    root = Path(root)
    base = root / 'base'
    mas = root / 'mas'
    host = root / 'host'
    package = root / 'package_runtime.py'
    for name, content in {
        'python.exe': b'python',
        'python312.dll': b'dll',
        'LICENSE.txt': b'base license',
        'DLLs/ssl.dll': b'ssl',
        'DLLs/__pycache__/ignored.pyc': b'cache',
        'Lib/os.py': b'os',
        'Lib/__pycache__/ignored.pyc': b'cache',
        'Lib/site-packages/ignored.py': b'ignored',
        'Lib/test/test_ignored.py': b'ignored',
        'Lib/temp.tmp': b'temp',
    }.items():
        _write(base / name, content)
    for name, content in {
        'LICENSE': b'mas license',
        'pyproject.toml': '[project]\nversion = "0.1.0"\n',
        'uv.lock': 'version = 1\n',
        'interface.json': '{}\n',
        'app/main.py': b'main',
        'app/__pycache__/ignored.pyc': b'cache',
        'app/temp.tmp': b'temp',
        'app/.git/config': b'git',
        'app/.venv/ignored.py': b'venv',
        'res/data.txt': b'data',
        'plugins/auto_mas_core/pyproject.toml': '[project]\nname = "auto-mas-core"\nversion = "0.1.0"\n',
        'plugins/auto_mas_core/src/sdk.py': b'sdk',
        'plugins/auto_mas_core/src/__pycache__/ignored.pyc': b'cache',
    }.items():
        _write(mas / name, content)
    for name, content in {
        'yomori_worker.py': b'worker',
        'yomori_provider.py': b'provider',
        'editor_fields.py': b'editor',
        'admin_policy.json': (HOST_ROOT / 'admin_policy.json').read_bytes(),
        'yomori_hidden.tmp': b'temp',
        '__pycache__/ignored.pyc': b'cache',
    }.items():
        _write(host / name, content)
    _write(package, b'original package runtime')
    return {'base': base, 'mas': mas, 'host': host, 'package': package}


def _identity(fixture, **overrides):
    options = {
        'base': fixture['base'],
        'mas_root': fixture['mas'],
        'host_dir': fixture['host'],
        'package_path': fixture['package'],
        'uv_version': 'uv 0.9.5',
        'requirements_sha256': REQUIREMENTS_SHA,
        'platform_info': PLATFORM,
        'python_info': PYTHON,
        'mas_repository': MAS_REPOSITORY,
        'mas_commit': MAS_COMMIT,
    }
    options.update(overrides)
    return runtime.runtime_cache_identity(**options)


def _zip_bytes(entries):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, 'w', zipfile.ZIP_DEFLATED) as archive:
        for name, content in sorted(entries.items()):
            info = zipfile.ZipInfo(name)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.create_system = 0
            info.external_attr = 0x20
            archive.writestr(info, content)
    return buffer.getvalue()


def _runtime_zip(entries=None):
    data = _zip_bytes(entries or {'python.exe': b'python', 'sdk/app.py': b'app'})
    return data, hashlib.sha256(data).hexdigest(), len(data)


def _runtime_record(data, sha256, byte_count, **overrides):
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        entries = [
            (info.filename, hashlib.sha256(archive.read(info)).hexdigest())
            for info in archive.infolist() if not info.is_dir()
        ]
    record = {
        'entry': 'python.exe',
        'sdk': SDK,
        'license': runtime.RUNTIME_LICENSE,
        'source': MAS_SOURCE,
        'display_name': runtime.RUNTIME_DISPLAY_NAME,
        'permissions': list(runtime.RUNTIME_PERMISSIONS),
        'sha256': sha256,
        'bytes': byte_count,
        'tree_sha256': runtime._tree_sha256_entries(entries),
    }
    record.update(overrides)
    return record


def test_identity_complete_deterministic_and_excludes_cache_files():
    with tempfile.TemporaryDirectory(prefix='mas-cache-id-') as temp:
        fixture = _fixture(temp)
        first = _identity(fixture)
        second = _identity(fixture)
        assert first == second
        assert re.fullmatch(r'[0-9a-f]{64}', first['cache_key'])
        inputs = first['inputs']
        assert set(inputs) == {
            'schema', 'platform', 'python', 'base_files', 'mas',
            'host_files', 'package_runtime', 'uv',
        }
        base_paths = {item['path'] for item in inputs['base_files']}
        assert {'python.exe', 'DLLs/ssl.dll', 'Lib/os.py'} <= base_paths
        assert not any(
            part in path for path in base_paths
            for part in ('__pycache__', 'site-packages', 'test/', '.tmp')
        )
        mas_files = {item['path']: item for item in inputs['mas']['files']}
        assert mas_files['plugins/auto_mas_core/src/sdk.py']['runtime_path'] == 'sdk/sdk.py'
        assert 'app/main.py' in mas_files and 'res/data.txt' in mas_files
        assert not any(
            part in path for path in mas_files
            for part in ('__pycache__', '.git', '.venv', '.tmp')
        )
        host_names = {item['path'] for item in inputs['host_files']}
        assert host_names == {
            'admin_policy.json', 'editor_fields.py', 'yomori_provider.py', 'yomori_worker.py',
        }

        for name in (
            'app/__pycache__/new.pyc', 'app/new.tmp', 'app/.git/HEAD',
            'app/.venv/new.py', 'plugins/auto_mas_core/src/new.tmp',
        ):
            _write(fixture['mas'] / name, b'ignored')
        _write(fixture['base'] / 'Lib/__pycache__/new.pyc', b'ignored')
        _write(fixture['base'] / 'Lib/site-packages/new.py', b'ignored')
        _write(fixture['host'] / '__pycache__/new.pyc', b'ignored')
        _write(fixture['host'] / 'yomori_extra.tmp', b'ignored')
        assert _identity(fixture) == first


def test_requirements_export_relative_no_header_and_stable_identity():
    with tempfile.TemporaryDirectory(prefix='mas-cache-req-') as temp:
        root = Path(temp)
        fixture = _fixture(root / 'fixture')
        mas = fixture['mas']
        calls = []

        def fake_run(args, cwd=None):
            calls.append((list(args), Path(cwd) if cwd is not None else None))
            if args[:2] == ['uv', '--version']:
                return 'uv 0.9.5'
            assert '--no-header' in args
            output = args[args.index('--output-file') + 1]
            assert output == runtime.RUNTIME_REQUIREMENTS
            assert not Path(output).is_absolute()
            _write(Path(cwd) / output, '# generated\npkg==1.0 --hash=sha256:abc\n')
            return ''

        with _patched(runtime, MAS=mas, _run_quiet=fake_run):
            first = runtime._export_runtime_requirements()
            second = runtime._export_runtime_requirements()
            assert hashlib.sha256(first).hexdigest() == hashlib.sha256(second).hexdigest()
            assert len(calls) == 2 and all(cwd == mas for _, cwd in calls)
            one = _identity(fixture, uv_version=None, requirements_sha256=None)
            two = _identity(fixture, uv_version=None, requirements_sha256=None)
            assert one['cache_key'] == two['cache_key']


def test_cache_invalidation_matrix():
    cases = [
        ('platform-os', lambda _f: None, {'platform_info': {'os': 'linux', 'arch': 'x64'}}),
        ('platform-arch', lambda _f: None, {'platform_info': {'os': 'windows', 'arch': 'arm64'}}),
        ('python-version', lambda _f: None, {'python_info': {**PYTHON, 'version': '3.12.11'}}),
        ('python-build', lambda _f: None, {'python_info': {**PYTHON, 'build': 'changed'}}),
        ('base-content', lambda f: _write(f['base'] / 'python.exe', b'changed'), {}),
        ('base-path', lambda f: _write(f['base'] / 'extra.dll', b'extra'), {}),
        ('base-tree', lambda f: _write(f['base'] / 'Lib/os.py', b'changed'), {}),
        ('mas-repository', lambda _f: None, {
            'mas_repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-Other'}),
        ('mas-commit', lambda _f: None, {'mas_commit': 'b' * 40}),
        ('mas-app', lambda f: _write(f['mas'] / 'app/main.py', b'changed'), {}),
        ('mas-res', lambda f: _write(f['mas'] / 'res/data.txt', b'changed'), {}),
        ('mas-sdk', lambda f: _write(f['mas'] / 'plugins/auto_mas_core/src/new.py', b'new'), {}),
        ('mas-fixed', lambda f: _write(f['mas'] / 'LICENSE', b'changed'), {}),
        ('host-file', lambda f: _write(f['host'] / 'yomori_worker.py', b'changed'), {}),
        ('host-add', lambda f: _write(f['host'] / 'yomori_extra.py', b'new'), {}),
        ('host-editor', lambda f: _write(f['host'] / 'editor_fields.py', b'changed'), {}),
        ('host-admin-policy', lambda f: _write(f['host'] / 'admin_policy.json', b'changed'), {}),
        ('package-runtime', lambda f: _write(f['package'], b'changed'), {}),
        ('uv-version', lambda _f: None, {'uv_version': 'uv 0.9.6'}),
        ('requirements-hash', lambda _f: None, {'requirements_sha256': '2' * 64}),
    ]
    for label, mutate, overrides in cases:
        with tempfile.TemporaryDirectory(prefix='mas-cache-case-') as temp:
            fixture = _fixture(temp)
            original = _identity(fixture)['cache_key']
            mutate(fixture)
            assert _identity(fixture, **overrides)['cache_key'] != original, label

    with tempfile.TemporaryDirectory(prefix='mas-cache-schema-') as temp:
        fixture = _fixture(temp)
        original = _identity(fixture)['cache_key']
        schema = runtime.RUNTIME_CACHE_SCHEMA
        try:
            runtime.RUNTIME_CACHE_SCHEMA = schema + 1
            assert _identity(fixture)['cache_key'] != original, 'schema'
        finally:
            runtime.RUNTIME_CACHE_SCHEMA = schema


def _seed_cache(cache_dir, assets_dir, identity, full_runtime, archive_bytes):
    assets_dir.mkdir(parents=True, exist_ok=True)
    (assets_dir / runtime.RUNTIME_CACHE_ARCHIVE).write_bytes(archive_bytes)
    with _patched(runtime, OUT=assets_dir):
        runtime._write_runtime_cache(cache_dir, identity, full_runtime)


def test_cache_roundtrip_metadata_and_hit_copy():
    with tempfile.TemporaryDirectory(prefix='mas-cache-hit-') as temp:
        root = Path(temp)
        fixture = _fixture(root / 'fixture')
        identity = _identity(fixture)
        archive_bytes, sha256, byte_count = _runtime_zip()
        full_runtime = _runtime_record(archive_bytes, sha256, byte_count)
        assets = root / 'assets'
        cache = root / 'cache'
        _seed_cache(cache, assets, identity, full_runtime, archive_bytes)

        metadata = json.loads((cache / runtime.RUNTIME_CACHE_METADATA).read_text('utf8'))
        assert set(metadata) == {'schema', 'cache_key', 'inputs', 'runtime'}
        assert metadata['schema'] == runtime.RUNTIME_CACHE_SCHEMA
        assert metadata['cache_key'] == identity['cache_key']
        assert metadata['inputs'] == identity['inputs']
        assert set(metadata['runtime']) == runtime.RUNTIME_CACHE_RUNTIME_FIELDS
        assert metadata['runtime']['sha256'] == sha256
        assert 'display_name' not in metadata['runtime']
        assert 'tag' not in metadata and 'plugins' not in metadata

        hit_assets = root / 'hit-assets'
        hit_assets.mkdir()
        with _patched(runtime, OUT=hit_assets):
            loaded = runtime._cached_runtime(cache, identity, SDK, MAS_SOURCE)
        assert loaded is not None
        assert loaded['sha256'] == sha256 and loaded['bytes'] == byte_count
        assert loaded['display_name'] == runtime.RUNTIME_DISPLAY_NAME
        assert loaded['permissions'] == runtime.RUNTIME_PERMISSIONS
        assert (hit_assets / runtime.RUNTIME_CACHE_ARCHIVE).read_bytes() == archive_bytes
        assert cache.is_dir()


def _mutate_bad_cache(kind, metadata, metadata_path, archive_path):
    def write_metadata():
        metadata_path.write_text(
            json.dumps(metadata, indent=2, ensure_ascii=False), encoding='utf8', newline='\n')

    def replace_archive(entries):
        data = _zip_bytes(entries)
        archive_path.write_bytes(data)
        metadata['runtime']['sha256'] = hashlib.sha256(data).hexdigest()
        metadata['runtime']['bytes'] = len(data)
        write_metadata()

    if kind == 'schema':
        metadata['schema'] = 99
        write_metadata()
    elif kind == 'key':
        metadata['cache_key'] = '0' * 64
        write_metadata()
    elif kind == 'inputs':
        metadata['inputs']['uv']['version'] = 'changed'
        write_metadata()
    elif kind == 'old-manifest':
        metadata['tag'] = 'old'
        metadata['plugins'] = {}
        write_metadata()
    elif kind in ('source-unpinned', 'source-other'):
        metadata['runtime']['source'] = (
            MAS_REPOSITORY if kind == 'source-unpinned'
            else f'{MAS_REPOSITORY}/tree/{"b" * 40}'
        )
        write_metadata()
    elif kind in ('entry', 'sdk', 'license', 'permissions', 'sha', 'bytes', 'tree'):
        replacements = {
            'entry': 'other.exe',
            'sdk': '9.9.9',
            'license': 'MIT',
            'permissions': ['changed'],
            'sha': '0' * 64,
            'bytes': metadata['runtime']['bytes'] + 1,
            'tree': '0' * 64,
        }
        metadata['runtime'][kind] = replacements[kind]
        write_metadata()
    elif kind == 'missing-python':
        replace_archive({'app.py': b'app'})
    elif kind == 'unsafe-entry':
        replace_archive({'python.exe': b'python', '../escape.txt': b'escape'})
    elif kind == 'bad-zip':
        data = b'not a zip archive'
        archive_path.write_bytes(data)
        metadata['runtime']['sha256'] = hashlib.sha256(data).hexdigest()
        metadata['runtime']['bytes'] = len(data)
        write_metadata()
    elif kind == 'missing-metadata':
        metadata_path.unlink()
    elif kind == 'missing-archive':
        archive_path.unlink()
    elif kind == 'bad-json':
        metadata_path.write_text('{bad json', encoding='utf8')
    else:
        raise AssertionError(kind)


def test_bad_cache_matrix_falls_back_without_touching_output():
    kinds = (
        'schema', 'key', 'inputs', 'old-manifest', 'source-unpinned', 'source-other',
        'entry', 'sdk', 'license', 'permissions', 'sha', 'bytes',
        'tree',
        'missing-python', 'unsafe-entry', 'bad-zip', 'missing-metadata',
        'missing-archive', 'bad-json',
    )
    with tempfile.TemporaryDirectory(prefix='mas-cache-bad-') as temp:
        root = Path(temp)
        fixture = _fixture(root / 'fixture')
        identity = _identity(fixture)
        archive_bytes, sha256, byte_count = _runtime_zip()
        full_runtime = _runtime_record(archive_bytes, sha256, byte_count)
        for kind in kinds:
            case_root = root / kind
            assets = case_root / 'assets'
            cache = case_root / 'cache'
            hit_assets = case_root / 'hit-assets'
            _seed_cache(cache, assets, identity, full_runtime, archive_bytes)
            metadata_path = cache / runtime.RUNTIME_CACHE_METADATA
            metadata = json.loads(metadata_path.read_text('utf8'))
            _mutate_bad_cache(
                kind, metadata, metadata_path, cache / runtime.RUNTIME_CACHE_ARCHIVE)
            hit_assets.mkdir()
            stderr = io.StringIO()
            with _patched(runtime, OUT=hit_assets), contextlib.redirect_stderr(stderr):
                loaded = runtime._cached_runtime(cache, identity, SDK, MAS_SOURCE)
            assert loaded is None, kind
            assert not (hit_assets / runtime.RUNTIME_CACHE_ARCHIVE).exists(), kind
            assert not cache.exists(), kind
            assert 'Runtime cache miss' in stderr.getvalue(), kind


def test_build_runtime_uses_relative_requirements_in_mas_cwd():
    with tempfile.TemporaryDirectory(prefix='mas-cache-build-') as temp:
        root = Path(temp)
        stage = root / 'stage'
        mas = root / 'mas'
        host = root / 'host'
        assets = root / 'assets'
        assets.mkdir()
        base_python = root / 'python.exe'
        _write(base_python, b'python')
        _write(mas / 'LICENSE', b'license')
        _write(mas / 'app/foo.py', b'foo')
        _write(host / 'editor_fields.py', b'editor')
        _write(host / 'admin_policy.json', (HOST_ROOT / 'admin_policy.json').read_bytes())
        _write(mas / runtime.RUNTIME_REQUIREMENTS, b'old\n')
        calls = []

        def fake_run(args, **kwargs):
            calls.append((list(args), kwargs))

        with _patched(
            runtime,
            OUT=assets,
            RUNTIME=stage,
            MAS=mas,
            HOST_DIR=host,
            _base_runtime_files=lambda _base: [(base_python, 'python.exe')],
            _mas_runtime_files=lambda _mas: [
                (mas / 'LICENSE', 'LICENSE', 'LICENSE'),
                (mas / 'app/foo.py', 'app/foo.py', 'app/foo.py'),
            ],
            _host_runtime_files=lambda _host: [
                ('admin_policy.json', host / 'admin_policy.json'),
                ('editor_fields.py', host / 'editor_fields.py'),
            ],
        ), _patched(runtime.subprocess, run=fake_run):
            with contextlib.redirect_stdout(io.StringIO()):
                result = runtime._build_runtime(
                    SDK, MAS_SOURCE, requirements=b'# generated\npkg==1\n')
        assert result['sha256'] == runtime._sha256_file(assets / runtime.RUNTIME_CACHE_ARCHIVE)
        assert (mas / runtime.RUNTIME_REQUIREMENTS).read_bytes() == b'# generated\npkg==1\n'
        assert len(calls) == 1
        args, kwargs = calls[0]
        assert args == [
            'uv', 'pip', 'install', '--target', str(stage / 'Lib/site-packages'),
            '--require-hashes', '-r', runtime.RUNTIME_REQUIREMENTS,
        ]
        assert kwargs.get('cwd') == mas and kwargs.get('check') is True
        with zipfile.ZipFile(assets / runtime.RUNTIME_CACHE_ARCHIVE) as archive:
            names = set(archive.namelist())
            assert {'python.exe', 'LICENSE', 'app/foo.py', 'admin_policy.json', 'editor_fields.py',
                    'python312._pth'} <= names
            assert runtime.RUNTIME_REQUIREMENTS not in names
            pth = archive.read('python312._pth').decode('ascii').replace('\r\n', '\n')
            assert pth == runtime.RUNTIME_PTH


def test_runtime_for_build_hit_and_write_failure():
    archive_bytes, sha256, byte_count = _runtime_zip()
    full_runtime = _runtime_record(archive_bytes, sha256, byte_count)
    identity = {'cache_key': 'c' * 64, 'inputs': {'sample': True}}
    with tempfile.TemporaryDirectory(prefix='mas-cache-failure-') as temp:
        root = Path(temp)
        assets = root / 'assets'
        assets.mkdir()
        cache = root / 'cache'
        with _patched(
            runtime,
            OUT=assets,
            _export_runtime_requirements=lambda: b'req',
            runtime_cache_identity=lambda **_kwargs: identity,
            _cached_runtime=lambda *_args: None,
            _build_runtime=lambda _sdk, _source, _requirements: (
                _write(assets / runtime.RUNTIME_CACHE_ARCHIVE, archive_bytes) or full_runtime),
            _write_runtime_cache=lambda *_args: (_ for _ in ()).throw(OSError('disk full')),
        ):
            stderr = io.StringIO()
            with contextlib.redirect_stderr(stderr):
                result = runtime._runtime_for_build(
                    SDK, MAS_SOURCE, runtime_cache_dir=cache)
        assert result == full_runtime
        assert (assets / runtime.RUNTIME_CACHE_ARCHIVE).read_bytes() == archive_bytes
        assert 'Runtime cache write failed' in stderr.getvalue()

        hits = []
        with _patched(
            runtime,
            _export_runtime_requirements=lambda: b'req',
            runtime_cache_identity=lambda **_kwargs: identity,
            _cached_runtime=lambda *_args: hits.append(True) or full_runtime,
            _build_runtime=lambda *_args: (_ for _ in ()).throw(AssertionError('cold build')),
            _write_runtime_cache=lambda *_args: (_ for _ in ()).throw(AssertionError('write')),
        ):
            assert runtime._runtime_for_build(SDK, MAS_SOURCE, runtime_cache_dir=cache) == full_runtime
        assert hits == [True]


def test_reused_runtime_interface_is_preserved():
    with tempfile.TemporaryDirectory(prefix='mas-cache-reuse-') as temp:
        root = Path(temp)
        archive_bytes, sha256, byte_count = _runtime_zip()
        archive_path = root / 'source-runtime.zip'
        archive_path.write_bytes(archive_bytes)
        full_runtime = _runtime_record(archive_bytes, sha256, byte_count)
        manifest_path = root / 'source-manifest.json'
        manifest_path.write_text(json.dumps({
            'schema': 2,
            'tag': 'old',
            'runtime': full_runtime,
        }), 'utf8')
        assets = root / 'assets'
        assets.mkdir()
        with _patched(runtime, OUT=assets):
            result = runtime._reused_runtime(archive_path, manifest_path, SDK, MAS_SOURCE)
        assert result['sha256'] == sha256
        assert result['tree_sha256'] == full_runtime['tree_sha256']
        assert result['display_name'] == runtime.RUNTIME_DISPLAY_NAME
        assert (assets / runtime.RUNTIME_CACHE_ARCHIVE).read_bytes() == archive_bytes

        legacy_manifest = root / 'legacy-manifest.json'
        legacy_runtime = dict(full_runtime)
        legacy_runtime.pop('tree_sha256')
        legacy_manifest.write_text(json.dumps({
            'schema': 2,
            'tag': 'old',
            'runtime': legacy_runtime,
        }), 'utf8')
        with _patched(runtime, OUT=assets):
            reused = runtime._reused_runtime(archive_path, legacy_manifest, SDK, MAS_SOURCE)
        assert reused['sha256'] == sha256 and reused['tree_sha256'] == full_runtime['tree_sha256']

        bad_tree_manifest = root / 'bad-tree-manifest.json'
        bad_tree_manifest.write_text(json.dumps({
            'schema': 2,
            'runtime': _runtime_record(archive_bytes, sha256, byte_count, tree_sha256='0' * 64),
        }), 'utf8')
        with _patched(runtime, OUT=assets):
            try:
                runtime._reused_runtime(archive_path, bad_tree_manifest, SDK, MAS_SOURCE)
            except ValueError:
                pass
            else:
                raise AssertionError('reused runtime tree hash mismatch accepted')

        bad_manifest = root / 'bad-manifest.json'
        bad_manifest.write_text(json.dumps({
            'schema': 2,
            'runtime': _runtime_record(
                archive_bytes, '0' * 64, byte_count),
        }), 'utf8')
        with _patched(runtime, OUT=assets):
            try:
                runtime._reused_runtime(archive_path, bad_manifest, SDK, MAS_SOURCE)
            except ValueError:
                pass
            else:
                raise AssertionError('reused runtime hash mismatch accepted')


def test_cli_key_prints_single_line_and_cache_dir_is_wired():
    key = 'd' * 64
    with _patched(
        runtime,
        runtime_cache_identity=lambda: {'cache_key': key, 'inputs': {}},
    ):
        stdout = io.StringIO()
        stderr = io.StringIO()
        with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            assert runtime.main(['--runtime-cache-key']) == 0
        assert stdout.getvalue() == key + '\n'
        assert stderr.getvalue() == ''

    calls = []
    with _patched(runtime, build=lambda *args: calls.append(args)):
        assert runtime.main([
            '--tag', 'build-1', '--runtime-cache-dir', 'cache-dir',
        ]) == 0
    assert calls == [('build-1', None, None, 'cache-dir')]


def main():
    tests = (
        test_identity_complete_deterministic_and_excludes_cache_files,
        test_requirements_export_relative_no_header_and_stable_identity,
        test_cache_invalidation_matrix,
        test_cache_roundtrip_metadata_and_hit_copy,
        test_bad_cache_matrix_falls_back_without_touching_output,
        test_build_runtime_uses_relative_requirements_in_mas_cwd,
        test_runtime_for_build_hit_and_write_failure,
        test_reused_runtime_interface_is_preserved,
        test_cli_key_prints_single_line_and_cache_dir_is_wired,
    )
    for test in tests:
        test()
        print('PASS ' + test.__name__)
    print('runtime cache checks passed')


if __name__ == '__main__':
    main()
