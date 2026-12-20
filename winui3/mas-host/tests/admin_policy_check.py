import copy
import hashlib
import io
import json
import sys
import tempfile
import zipfile
from pathlib import Path


HOST_ROOT = Path(__file__).resolve().parents[1]
if str(HOST_ROOT) not in sys.path:
    sys.path.insert(0, str(HOST_ROOT))

import package_runtime as runtime


SDK = '5.10.0b2'
ADMIN_PACKAGES = {
    'whimbox': 'auto-mas-whimbox-adapter',
    'zzzod': 'auto-mas-zzzod-adapter',
}


def _manifest():
    policy = runtime.load_admin_policy()
    plugins = {}
    for index, spec in enumerate(runtime.ALL_PLUGIN_SPECS):
        is_script = spec in runtime.TRUSTED_PLUGINS
        is_admin = spec.get('execution_privilege', 'ordinary') == 'inherit-admin'
        if is_admin:
            name = ADMIN_PACKAGES[spec['folder']]
            privilege = 'inherit-admin'
        else:
            name = f'auto-mas-fixture-{index:02d}'
            privilege = 'ordinary'
        module = spec['folder']
        script_type = None
        if is_admin:
            policy_entry = policy['plugins'][name]
            module = policy_entry['module']
            script_type = policy_entry['script_type']
        elif is_script:
            script_type = f'Fixture{index:02d}'
        requires_elevation = bool(spec.get('requires_elevation', False))
        blocked = requires_elevation and privilege != 'inherit-admin'
        declared = is_script
        permissions = list(spec['permissions'])
        if blocked:
            permissions.append(runtime.ELEVATION_NOTE)
        elif not is_script:
            permissions.append(runtime.NON_SCRIPT_NOTE)
        elif not declared:
            permissions.append(runtime.MAIN_SESSION_ONLY_NOTE)
        plugins[name] = {
            'plugin_id': module,
            'display_name': spec['display_name'],
            'version': '1.0.0',
            'module': module,
            'entry': f'src/{module}/__init__.py',
            'script_type': script_type or '',
            'supported_modes': list(runtime.DEFAULT_MODES) if is_script else [],
            'declared_supports_execution': declared,
            'requires_elevation': requires_elevation,
            'execution_privilege': privilege,
            'policy_version': runtime.POLICY_VERSION,
            'supports_execution': declared and not blocked,
            'supports_main_execution': is_script and not blocked,
            'dependencies': [f'auto-mas-core=={SDK}'] if is_script else [],
            'license': 'MIT',
            'source': f"{spec['repository']}/tree/{spec['ref']}",
            'repository': spec['repository'],
            'permissions': permissions,
            'sha256': f'{index + 1:064x}',
            'bytes': 1024 + index,
            'tree_sha256': f'{index + 101:064x}',
            'editor': {
                'account_group': 'info',
                'account_name_field': 'name',
                'account_enabled_field': 'enabled',
            } if is_script else None,
        }
    return {
        'schema': 2,
        'tag': 'mas-catalog-v1',
        'sdk': SDK,
        'runtime': {
            'entry': 'python.exe',
            'sdk': SDK,
            'license': runtime.RUNTIME_LICENSE,
            'source': f'{runtime.TRUSTED_PLUGINS[0]["repository"]}/tree/{runtime.TRUSTED_PLUGINS[0]["ref"]}',
            'permissions': list(runtime.RUNTIME_PERMISSIONS),
            'sha256': 'a' * 64,
            'bytes': 2048,
            'tree_sha256': 'b' * 64,
        },
        'services': {},
        'plugins': plugins,
    }


def _expect_rejected(label, mutate):
    manifest = _manifest()
    mutate(manifest)
    try:
        runtime.verify_manifest(manifest)
    except ValueError:
        return
    raise AssertionError(f'manifest mutation accepted: {label}')


def test_fixed_admin_policy():
    policy = runtime.load_admin_policy()
    assert policy['version'] == 1
    assert set(policy['plugins']) == {
        'auto-mas-whimbox-adapter',
        'auto-mas-zzzod-adapter',
    }
    assert policy['plugins']['auto-mas-whimbox-adapter'] == {
        'module': 'whimbox_adapter',
        'script_type': 'Whimbox',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter',
        'ref': '515aecf3b5b8ecb228958769bf8af5ab399d5670',
    }
    assert policy['plugins']['auto-mas-zzzod-adapter'] == {
        'module': 'zzzod_adapter',
        'script_type': 'ZzzOd',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-ZzzOd-Adapter',
        'ref': 'b3da3ef0420c74ebb99ec82b272421670ebf86e4',
    }
    admins = [spec for spec in runtime.ALL_PLUGIN_SPECS
              if spec.get('execution_privilege', 'ordinary') == 'inherit-admin']
    assert len(admins) == 2
    assert {(spec['repository'], spec['ref']) for spec in admins} == {
        (entry['repository'], entry['ref']) for entry in policy['plugins'].values()
    }


def test_policy_rejects_untrusted_or_ambiguous_entries():
    source = json.loads(runtime.ADMIN_POLICY_PATH.read_text('utf8'))

    def rejected(label, mutate):
        value = copy.deepcopy(source)
        mutate(value)
        with tempfile.TemporaryDirectory(prefix='mas-admin-policy-') as temp:
            path = Path(temp) / 'admin_policy.json'
            path.write_text(json.dumps(value, ensure_ascii=False), encoding='utf8')
            try:
                runtime.load_admin_policy(path)
            except ValueError:
                return
            raise AssertionError(f'policy mutation accepted: {label}')

    rejected('non-official-repository', lambda value: value['plugins'][
        'auto-mas-whimbox-adapter'].update(
            repository='https://github.com/third-party/AUTO-MAS-Whimbox-Adapter'))
    rejected('repository-dot-git', lambda value: value['plugins'][
        'auto-mas-whimbox-adapter'].update(
            repository='https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter.git'))
    rejected('mutable-ref', lambda value: value['plugins'][
        'auto-mas-whimbox-adapter'].update(ref='main'))
    rejected('duplicate-identity', lambda value: value['plugins'][
        'auto-mas-zzzod-adapter'].update(
            module=value['plugins']['auto-mas-whimbox-adapter']['module']))
    rejected('extra-field', lambda value: value['plugins'][
        'auto-mas-whimbox-adapter'].update(privilege='inherit-admin'))
    rejected('third-package', lambda value: value['plugins'].update({
        'auto-mas-maa-adapter': {
            'module': 'maa_adapter',
            'script_type': 'MAA',
            'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-MAA-Adapter',
            'ref': '5ef50a4576407df22592cad7983c12b9c324d41f',
        },
    }))

    with tempfile.TemporaryDirectory(prefix='mas-admin-policy-dup-') as temp:
        path = Path(temp) / 'admin_policy.json'
        path.write_text(
            '{"version":1,"version":1,"plugins":{}}',
            encoding='utf8',
        )
        try:
            runtime.load_admin_policy(path)
        except ValueError:
            pass
        else:
            raise AssertionError('duplicate policy JSON key accepted')


def test_manifest_accepts_only_fixed_admin_identities():
    runtime.verify_manifest(_manifest())
    _expect_rejected('admin declared ordinary', lambda manifest: manifest['plugins'][
        'auto-mas-whimbox-adapter'].update(execution_privilege='ordinary'))
    _expect_rejected('ordinary self-declares admin', lambda manifest: manifest['plugins'][
        'auto-mas-fixture-00'].update(execution_privilege='inherit-admin'))
    _expect_rejected('admin package renamed', lambda manifest: manifest['plugins'].update({
        'auto-mas-whimbox-copy': manifest['plugins'].pop('auto-mas-whimbox-adapter'),
    }))
    _expect_rejected('admin module renamed', lambda manifest: manifest['plugins'][
        'auto-mas-whimbox-adapter'].update(
            module='whimbox_copy',
            entry='src/whimbox_copy/__init__.py'))
    _expect_rejected('admin script type renamed', lambda manifest: manifest['plugins'][
        'auto-mas-whimbox-adapter'].update(script_type='WhimboxCopy'))
    _expect_rejected('admin source moved', lambda manifest: manifest['plugins'][
        'auto-mas-whimbox-adapter'].update(
            source='https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter/tree/'
                   + 'f' * 40))
    _expect_rejected('admin repository moved', lambda manifest: manifest['plugins'][
        'auto-mas-whimbox-adapter'].update(
            repository='https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter-Fork'))
    _expect_rejected('policy version changed', lambda manifest: manifest['plugins'][
        'auto-mas-whimbox-adapter'].update(policy_version=2))
    _expect_rejected('missing tree hash', lambda manifest: manifest['plugins'][
        'auto-mas-whimbox-adapter'].pop('tree_sha256'))
    _expect_rejected('invalid tree hash', lambda manifest: manifest['plugins'][
        'auto-mas-whimbox-adapter'].update(tree_sha256='0' * 63))
    _expect_rejected('missing pinned plugin', lambda manifest: manifest['plugins'].pop(
        'auto-mas-fixture-00'))
    _expect_rejected('missing runtime tree hash', lambda manifest: manifest['runtime'].pop(
        'tree_sha256'))
    _expect_rejected('invalid runtime tree hash', lambda manifest: manifest['runtime'].update(
        tree_sha256='0' * 63))


def test_manifest_services_reject_admin_dependencies():
    manifest = _manifest()
    provider = 'auto-mas-fixture-14'
    owner = 'auto-mas-fixture-00'
    provider_hash = manifest['plugins'][provider]['sha256']
    manifest['services'] = {
        provider: {
            'plugin_package': provider,
            'plugin_hash': provider_hash,
        },
    }
    manifest['plugins'][owner]['service_plugins'] = [{
        'name': 'obs_replay',
        'module': f"{manifest['plugins'][provider]['module']}:ServicePlugin",
        'phase': 'before',
        'config': None,
        'plugin_package': provider,
        'plugin_hash': provider_hash,
    }]
    runtime.verify_manifest(manifest)

    admin_name = 'auto-mas-whimbox-adapter'
    _expect_rejected('admin root service', lambda value: value['services'].update({
        admin_name: {
            'plugin_package': admin_name,
            'plugin_hash': value['plugins'][admin_name]['sha256'],
        },
    }))
    _expect_rejected('admin service_plugins', lambda value: value['plugins'][admin_name].update({
        'service_plugins': [{
            'name': 'obs_replay',
            'module': f"{value['plugins'][provider]['module']}:ServicePlugin",
            'phase': 'before',
            'config': None,
            'plugin_package': provider,
            'plugin_hash': provider_hash,
        }],
    }))
    _expect_rejected('ordinary service dependency on admin', lambda value: value['plugins'][
        owner].update({
            'service_plugins': [{
                'name': 'admin_service',
                'module': f"{value['plugins'][admin_name]['module']}:ServicePlugin",
                'phase': 'before',
                'config': None,
                'plugin_package': admin_name,
                'plugin_hash': value['plugins'][admin_name]['sha256'],
            }],
        }))


def _service_info(name, kind, *, privilege='ordinary', requires=(), provides=None):
    return {
        'plugin_id': name,
        'module': name.replace('-', '_'),
        'script_type': 'Fixture' if kind == 'script' else '',
        'execution_privilege': privilege,
        'requires_elevation': privilege == 'inherit-admin',
        '_kind': kind,
        '_requires': list(requires),
        '_wants': [],
        '_provides_services': dict(provides or {}),
        '_service_module': f'{name.replace("-", "_")}.service',
        '_service_class': 'ServicePlugin',
    }


def test_service_catalog_rejects_admin_services():
    def rejected(label, entries):
        plugins = {
            name: {'sha256': f'{index:064x}'}
            for index, name in enumerate(entries, 1)
        }
        try:
            runtime._build_service_catalog(plugins, entries, 'unpublished')
        except ValueError:
            return
        raise AssertionError(f'service catalog accepted admin privilege: {label}')

    rejected('admin provider', {
        'auto-mas-admin-provider': _service_info(
            'admin_provider', 'tool', privilege='inherit-admin',
            provides={'admin.service': 'run'},
        ),
    })
    rejected('admin consumer', {
        'auto-mas-admin-script': _service_info(
            'admin_script', 'script', privilege='inherit-admin',
            requires=('helper.service',),
        ),
        'auto-mas-helper': _service_info(
            'helper', 'tool', provides={'helper.service': 'run'},
        ),
    })


def test_tree_hash_sorting_and_root_marker_exclusion():
    entries = [
        ('zeta.txt', '1' * 64),
        ('alpha/文件.txt', '2' * 64),
        ('alpha.txt', '3' * 64),
        ('.ready', '4' * 64),
        ('.component.json', '5' * 64),
        ('nested/.ready', '6' * 64),
    ]
    expected_lines = ''.join(
        f'{digest}  {path}\n'
        for path, digest in sorted(
            [
                ('zeta.txt', '1' * 64),
                ('alpha/文件.txt', '2' * 64),
                ('alpha.txt', '3' * 64),
                ('nested/.ready', '6' * 64),
            ],
            key=lambda item: item[0].encode('utf8'),
        )
    )
    expected = hashlib.sha256(expected_lines.encode('utf8')).hexdigest()
    assert runtime._tree_sha256_entries(entries) == expected

    def make_zip(order, include_markers):
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, 'w', zipfile.ZIP_DEFLATED) as archive:
            archive.writestr(zipfile.ZipInfo('empty/'), b'')
            items = {
                'zeta.txt': b'z',
                'alpha.txt': b'a',
                'alpha/文件.txt': '文'.encode('utf8'),
                'nested/.ready': b'nested',
            }
            if include_markers:
                items['.ready'] = b'ready'
                items['.component.json'] = b'{}'
            for name in order:
                archive.writestr(name, items[name])
        return buffer.getvalue()

    order = ['zeta.txt', 'alpha/文件.txt', '.ready', 'alpha.txt',
             '.component.json', 'nested/.ready']
    zip_entries = {
        'zeta.txt': b'z',
        'alpha.txt': b'a',
        'alpha/文件.txt': '文'.encode('utf8'),
        'nested/.ready': b'nested',
    }
    zip_expected = hashlib.sha256(''.join(
        f'{hashlib.sha256(content).hexdigest()}  {path}\n'
        for path, content in sorted(
            zip_entries.items(), key=lambda item: item[0].encode('utf8'))
    ).encode('utf8')).hexdigest()
    with tempfile.TemporaryDirectory(prefix='mas-tree-hash-') as temp:
        first = Path(temp) / 'first.zip'
        second = Path(temp) / 'second.zip'
        first.write_bytes(make_zip(order, True))
        second.write_bytes(make_zip(list(reversed(order)), True))
        expected_zip_hash = runtime._tree_sha256_zip(first)
        assert expected_zip_hash == runtime._tree_sha256_zip(second)
        assert expected_zip_hash == zip_expected
        marker_only = Path(temp) / 'markers.zip'
        marker_only.write_bytes(make_zip(['.ready', '.component.json'], True))
        assert runtime._tree_sha256_zip(marker_only) == runtime._tree_sha256_entries([])


def main():
    tests = (
        test_fixed_admin_policy,
        test_policy_rejects_untrusted_or_ambiguous_entries,
        test_manifest_accepts_only_fixed_admin_identities,
        test_manifest_services_reject_admin_dependencies,
        test_tree_hash_sorting_and_root_marker_exclusion,
        test_service_catalog_rejects_admin_services,
    )
    for test in tests:
        test()
        print('PASS ' + test.__name__)
    print('admin policy checks passed')


if __name__ == '__main__':
    main()
