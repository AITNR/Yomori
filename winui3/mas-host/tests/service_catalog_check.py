import sys
from pathlib import Path


HOST_ROOT = Path(__file__).resolve().parents[1]
if str(HOST_ROOT) not in sys.path:
    sys.path.insert(0, str(HOST_ROOT))

import package_runtime


def _plugin_info(plugin_id, module, kind, requires=(), wants=(), provides=None):
    return {
        'plugin_id': plugin_id,
        'display_name': plugin_id,
        'module': module,
        'entry': f'src/{module}/__init__.py',
        'script_type': '',
        'supported_modes': [],
        'declared_supports_execution': kind == 'script',
        'requires_elevation': False,
        'supports_execution': kind == 'script',
        'supports_main_execution': kind == 'script',
        'dependencies': [],
        'license': 'MIT',
        'source': '',
        'repository': '',
        'permissions': [],
        'editor': None,
        '_kind': kind,
        '_requires': list(requires),
        '_wants': list(wants),
        '_provides_services': dict(provides or {}),
        '_service_module': f'{module}.service',
        '_service_class': 'ServicePlugin',
    }


def test_optional_tools_are_not_forced_into_script_services():
    specs = package_runtime.ALL_PLUGIN_SPECS
    assert len(specs) == 16, len(specs)
    assert len({item['folder'] for item in specs}) == 16

    entries = {
        'auto-mas-script-optional': _plugin_info(
            'optional_script', 'optional_script', 'script',
            wants=('obs.save_replay',),
        ),
        'auto-mas-script-required': _plugin_info(
            'required_script', 'required_script', 'script',
            requires=('required.service',),
            wants=('obs.save_replay',),
            provides={'script.contract': 'run'},
        ),
        'auto-mas-base-provider': _plugin_info(
            'base_provider', 'base_provider', 'tool',
            provides={'base.service': 'run'},
        ),
        'auto-mas-required-provider': _plugin_info(
            'required_provider', 'required_provider', 'tool',
            requires=('base.service',),
            provides={'required.service': 'run'},
        ),
        'auto-mas-obs-replay': _plugin_info(
            'obs_replay', 'obs_replay', 'tool',
            provides={'obs.save_replay': 'save_replay'},
        ),
        'auto-mas-after-extension': _plugin_info(
            'after_extension', 'after_extension', 'extension',
            requires=('script.contract',),
            provides={'after.service': 'run'},
        ),
        'auto-mas-wants-extension': _plugin_info(
            'wants_extension', 'wants_extension', 'extension',
            wants=('script.contract',),
            provides={'wants.service': 'run'},
        ),
    }
    plugins = {
        name: {'sha256': f'{index:064x}'}
        for index, name in enumerate(entries, 1)
    }

    root_services = package_runtime._build_service_catalog(plugins, entries, 'unpublished')

    assert root_services['auto-mas-obs-replay'] == {
        'plugin_package': 'auto-mas-obs-replay',
        'plugin_hash': plugins['auto-mas-obs-replay']['sha256'],
    }
    assert plugins['auto-mas-script-optional']['service_plugins'] == []
    assert plugins['auto-mas-wants-extension']['service_plugins'] == []

    services = plugins['auto-mas-script-required']['service_plugins']
    assert [
        (item['name'], item['phase'], item['plugin_package'])
        for item in services
    ] == [
        ('base_provider', 'before', 'auto-mas-base-provider'),
        ('required_provider', 'before', 'auto-mas-required-provider'),
        ('after_extension', 'after', 'auto-mas-after-extension'),
    ]
    for item in services:
        assert set(item) == {
            'name', 'module', 'phase', 'config', 'plugin_package', 'plugin_hash',
        }
        assert item['plugin_hash'] == plugins[item['plugin_package']]['sha256']


def main():
    test_optional_tools_are_not_forced_into_script_services()
    print('service catalog checks passed')


if __name__ == '__main__':
    main()
