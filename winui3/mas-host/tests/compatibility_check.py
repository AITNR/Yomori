"""Real AUTO-MAS plugin declaration and isolated worker contract checks.

Requires the pinned MAS dependencies and adapter sources on sys.path (MAS CI
provides them through PYTHONPATH / checked-out upstream directories). The
module itself only imports the standard library at top level so the relocated
production runtime can invoke the worker-scenario driver in isolation.
"""
from __future__ import annotations

import argparse
import asyncio
import contextlib
import copy
import importlib
import importlib.util
import json
import math
import queue
import re
import shutil
import subprocess
import sys
import tempfile
import uuid
from datetime import datetime, timedelta, timezone
from pathlib import Path

UTC4 = timezone(timedelta(hours=4))
PLUGIN_DIGEST = 'b' * 64
RUNTIME_DIGEST = 'a' * 64
CANARY = 'MAS-CANARY-SECRET-4f31'
_DIGEST = re.compile(r'[0-9a-f]{64}')
_MODULE = re.compile(r'[a-z_][a-z0-9_]{0,63}')
_PACKAGE = re.compile(r'[a-z0-9][a-z0-9-]{0,80}')
ALL_MODES = {'AutoProxy', 'ScriptConfig', 'ScriptView'}
TASK_MODES = {
    'AutoProxy': 'AUTO_PROXY',
    'ScriptConfig': 'SCRIPT_CONFIG',
    'ScriptView': 'SCRIPT_VIEW',
}
PLUGIN_CONTRACTS = {
    'bettergi_adapter': {
        'package': 'auto-mas-bettergi-adapter', 'folder': 'bettergi', 'script_type': 'BetterGI',
        'modes': ALL_MODES, 'declared': True, 'elevation': False, 'supports': True,
        'used_slots': False, 'script_root': {'group': 'Info', 'field': 'RootPath'},
        'required_user_fields': [('Data', 'LastProxyDate', 'string'), ('Data', 'ProxyTimes', 'int'),
                                 ('Data', 'LastProxyStatus', 'string')],
    },
    'maa_adapter': {
        'package': 'auto-mas-maa-adapter', 'folder': 'maa', 'script_type': 'MAA',
        'modes': ALL_MODES, 'declared': False, 'elevation': False, 'supports': False,
        'used_slots': False, 'script_root': {'group': 'info', 'field': 'path'},
        'required_user_fields': [('data', 'last_proxy_date', 'string'), ('data', 'proxy_times', 'int')],
    },
    'okww_adapter': {
        'package': 'auto-mas-okww-adapter', 'folder': 'okww', 'script_type': 'Okww',
        'modes': ALL_MODES, 'declared': True, 'elevation': False, 'supports': True,
        'used_slots': False, 'script_root': {'group': 'Info', 'field': 'RootPath'},
        'required_user_fields': [('Data', 'LastTaskName', 'string'), ('Data', 'LastTaskIndex', 'int'),
                                 ('Data', 'LastProxyDate', 'string'), ('Data', 'ProxyTimes', 'int'),
                                 ('Data', 'LastProxyStatus', 'string')],
    },
    'whimbox_adapter': {
        'package': 'auto-mas-whimbox-adapter', 'folder': 'whimbox', 'script_type': 'Whimbox',
        'modes': {'AutoProxy', 'ScriptConfig'}, 'declared': True, 'elevation': True,
        'privilege': 'inherit-admin', 'supports': True, 'used_slots': False,
        'script_root': {'group': 'Info', 'field': 'RootPath'},
        'required_user_fields': [('Data', 'LastProxyDate', 'string'), ('Data', 'ProxyTimes', 'int'),
                                 ('Data', 'LastProxyStatus', 'string')],
    },
    'zzzod_adapter': {
        'package': 'auto-mas-zzzod-adapter', 'folder': 'zzzod', 'script_type': 'ZzzOd',
        'modes': ALL_MODES, 'declared': True, 'elevation': True,
        'privilege': 'inherit-admin', 'supports': True,
        'used_slots': True, 'script_root': {'group': 'Info', 'field': 'RootPath'},
        'required_user_fields': [('Data', 'LastProxyDate', 'string'), ('Data', 'ProxyTimes', 'int'),
                                 ('Data', 'LastProxyStatus', 'string'), ('Data', 'LauncherLastGood', 'string')],
    },
    'auto_mas_oknte_adapter': {
        'package': 'auto-mas-oknte-adapter', 'folder': 'oknte', 'script_type': 'OkNte',
        'modes': ALL_MODES, 'declared': True, 'elevation': False, 'supports': True,
        'used_slots': False, 'script_root': {'group': 'Info', 'field': 'RootPath'},
        'required_user_fields': [('Data', 'LastProxyDate', 'string'), ('Data', 'ProxyTimes', 'int'),
                                 ('Data', 'LastProxyStatus', 'string'), ('Data', 'LastTaskIndex', 'int')],
    },
    'src_adapter': {
        'package': 'auto-mas-src-adapter', 'folder': 'src', 'script_type': 'SRC',
        'modes': ALL_MODES, 'declared': False, 'elevation': False, 'supports': False,
        'used_slots': False, 'script_root': {'group': 'info', 'field': 'path'},
        'required_user_fields': [('data', 'last_proxy_date', 'string'), ('data', 'proxy_times', 'int')],
    },
    'baah_adapter': {
        'package': 'auto-mas-baah-adapter', 'folder': 'baah', 'script_type': 'BAAH',
        'modes': {'AutoProxy'}, 'declared': False, 'elevation': False, 'supports': False,
        'used_slots': False, 'script_root': {'group': 'Script', 'field': 'BAAHPath'},
        'required_user_fields': [('Data', 'LastProxyDate', 'string'), ('Data', 'ProxyTimes', 'int')],
    },
}
PLUGIN_BY_SCRIPT_TYPE = {item['script_type']: item for item in PLUGIN_CONTRACTS.values()}
LEGACY_SCENARIOS = {
    'bgi_success', 'bgi_skip', 'bgi_cancel', 'bgi_exception',
    'okww_success', 'okww_skip', 'okww_cancel', 'okww_exception',
    'oknte_success', 'oknte_skip', 'oknte_cancel', 'oknte_exception',
    'maa_mismatch', 'whimbox_mismatch', 'zzzod_mismatch',
    'oknte_mismatch', 'src_mismatch', 'baah_mismatch',
}


def _uuid():
    return str(uuid.uuid4())


def _today():
    return datetime.now(UTC4).isoformat()


def _old_date():
    return '2000-01-01T00:00:00+04:00'


def _ci_candidate_paths():
    repo = Path(__file__).resolve().parents[3]
    upstream = repo / 'upstream'
    candidates = (
        upstream / 'mas',
        upstream / 'mas' / 'plugins' / 'auto_mas_core' / 'src',
        upstream / 'bettergi' / 'src',
        upstream / 'okww' / 'src',
        upstream / 'maa' / 'src',
        upstream / 'whimbox' / 'src',
        upstream / 'zzzod' / 'src',
        upstream / 'oknte' / 'src',
        upstream / 'src' / 'src',
        upstream / 'baah' / 'src',
        repo / 'winui3' / 'mas-host',
        repo / 'winui3' / 'mas-host' / 'tests',
    )
    return [str(path) for path in candidates if path.exists()]


def _prepare_main_paths():
    for path in reversed(_ci_candidate_paths()):
        if path not in sys.path:
            sys.path.insert(0, path)


def _package_root(package_name):
    spec = importlib.util.find_spec(package_name)
    if spec is None:
        raise AssertionError(f'missing package: {package_name}')
    locations = list(spec.submodule_search_locations or [])
    if not locations:
        if spec.origin is None:
            raise AssertionError(f'missing package path: {package_name}')
        return Path(spec.origin).resolve().parent
    return Path(locations[0]).resolve()


def _worker_file():
    spec = importlib.util.find_spec('yomori_worker')
    if spec is None or spec.origin is None:
        raise AssertionError('missing yomori_worker')
    return Path(spec.origin).resolve()


def _import_roots_for(module_name):
    roots = []
    worker_root = str(_worker_file().parent)
    app_root = str(_package_root('app').parent)
    core_root = str(_package_root('auto_mas_core').parent)
    plugin_root = str(_package_root(module_name).parent)
    for item in (worker_root, core_root, app_root, plugin_root):
        if item not in roots:
            roots.append(item)
    return roots


def _schema_field(schema, section, group, field):
    return schema.get('writeback', {}).get(section, {}).get(group, {}).get(field)


def _check_schema_common(schema, *, module, script_type, plugin_hash, used_slots, check_root=True):
    assert schema.get('version') == 1, schema
    assert schema.get('module') == module, schema.get('module')
    assert schema.get('script_type') == script_type, schema.get('script_type')
    assert schema.get('plugin_hash') == plugin_hash, schema.get('plugin_hash')
    assert schema.get('capabilities') == {'used_slots': used_slots}, schema.get('capabilities')
    if check_root:
        assert schema.get('script_root') and isinstance(schema['script_root'], dict), schema
    assert isinstance(schema.get('projection'), dict), schema
    assert schema['projection'].get('script') and schema['projection'].get('user'), schema
    assert isinstance(schema.get('writeback'), dict), schema


def _declaration_checks():
    _prepare_main_paths()
    import tomllib
    import yomori_worker as worker
    import package_runtime
    from app.models.notification.report_view import mount_task_policy

    mas_root = _package_root('auto_mas_core').parents[3]
    sdk = tomllib.loads(
        (mas_root / 'plugins' / 'auto_mas_core' / 'pyproject.toml').read_text('utf8')
    )['project']['version']
    plugin_specs = {item['folder']: item for item in package_runtime.TRUSTED_PLUGINS}
    assert set(plugin_specs) == {item['folder'] for item in PLUGIN_CONTRACTS.values()}, plugin_specs.keys()
    for contract in PLUGIN_CONTRACTS.values():
        assert Path(mas_root / 'plugins' / 'auto_mas_core' / 'pyproject.toml').is_file()
        module_name = next(name for name, item in PLUGIN_CONTRACTS.items() if item is contract)
        loaded = importlib.import_module(module_name)
        source_root = Path(loaded.__file__).resolve().parents[2]
        assert Path(loaded.__file__).resolve() == source_root / 'src' / module_name / '__init__.py', (
            module_name, loaded.__file__)
        pyproject = tomllib.loads((source_root / 'pyproject.toml').read_text('utf8'))['project']
        assert pyproject['name'] == contract['package'], (module_name, pyproject['name'])
        assert pyproject['dependencies'] == [f'auto-mas-core=={sdk}'], (
            module_name, pyproject['dependencies'], sdk)
        info = package_runtime.inspect_plugin(
            source_root, plugin_specs[contract['folder']], sdk, mas_root)
        assert info['module'] == module_name, (module_name, info['module'])
        assert info['entry'] == f'src/{module_name}/__init__.py', (module_name, info['entry'])
        assert info['script_type'] == contract['script_type'], (module_name, info['script_type'])
        assert set(info['supported_modes']) == contract['modes'], (module_name, info['supported_modes'])
        assert info['declared_supports_execution'] is contract['declared'], (module_name, info)
        assert info['requires_elevation'] is contract['elevation'], (module_name, info)
        privilege = contract.get('privilege', 'ordinary')
        blocked = contract['elevation'] and privilege != 'inherit-admin'
        assert info['execution_privilege'] == privilege, (module_name, info)
        assert info['policy_version'] == 1, (module_name, info)
        assert info['supports_execution'] is contract['supports'], (module_name, info)
        assert info['supports_main_execution'] is (not blocked), (module_name, info)
        assert info['dependencies'] == [f'auto-mas-core=={sdk}'], (module_name, info['dependencies'])
        permissions = info['permissions']
        if blocked:
            assert package_runtime.ELEVATION_NOTE in permissions, (module_name, permissions)
            assert package_runtime.INSTALL_ONLY_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.MAIN_SESSION_ONLY_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.NON_SCRIPT_NOTE not in permissions, (module_name, permissions)
        elif privilege == 'inherit-admin':
            assert package_runtime.ELEVATION_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.INSTALL_ONLY_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.MAIN_SESSION_ONLY_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.NON_SCRIPT_NOTE not in permissions, (module_name, permissions)
        elif not contract['supports']:
            assert package_runtime.MAIN_SESSION_ONLY_NOTE in permissions, (module_name, permissions)
            assert package_runtime.INSTALL_ONLY_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.ELEVATION_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.NON_SCRIPT_NOTE not in permissions, (module_name, permissions)
        else:
            assert package_runtime.INSTALL_ONLY_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.ELEVATION_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.MAIN_SESSION_ONLY_NOTE not in permissions, (module_name, permissions)
            assert package_runtime.NON_SCRIPT_NOTE not in permissions, (module_name, permissions)

    bettergi = importlib.import_module('bettergi_adapter').PLUGIN
    okww = importlib.import_module('okww_adapter').PLUGIN
    maa = importlib.import_module('maa_adapter').PLUGIN
    whimbox = importlib.import_module('whimbox_adapter').PLUGIN
    zzzod = importlib.import_module('zzzod_adapter').PLUGIN
    oknte = importlib.import_module('auto_mas_oknte_adapter').PLUGIN
    src = importlib.import_module('src_adapter').PLUGIN
    baah = importlib.import_module('baah_adapter').PLUGIN
    from app.models.task import TaskMode

    all_modes = {getattr(TaskMode, TASK_MODES[mode]) for mode in ALL_MODES}

    assert bettergi.script_type_key == 'BetterGI'
    assert bettergi.wants == ('obs.save_replay',)
    assert bettergi.decl.plan_type is None
    assert set(bettergi.decl.supported_modes) == all_modes
    assert bettergi.decl.activity_game == 'genshin'
    assert callable(bettergi.decl.execution_session_check)
    assert bettergi.decl.execution_session_check(None, None) is None

    assert okww.script_type_key == 'Okww'
    assert okww.wants == ('obs.save_replay',)
    assert okww.decl.plan_type is not None
    assert set(okww.decl.supported_modes) == all_modes
    assert okww.decl.activity_game == 'wutheringwaves'
    assert callable(okww.decl.execution_session_check)
    assert okww.decl.execution_session_check(None, None) is None
    assert callable(okww.decl.new_user_defaults)
    defaults = okww.decl.new_user_defaults()
    assert defaults['info']['mode'] == 'native' and defaults['info']['if_quick_config'] is False

    assert maa.script_type_key == 'MAA'
    assert maa.wants == ('obs.save_replay',)
    assert maa.decl.plan_type is not None
    assert set(maa.decl.supported_modes) == all_modes
    assert maa.decl.activity_game == 'arknights'
    assert maa.decl.supports_mod_avd is True
    assert maa.decl.execution_session_check is None
    assert set(maa.provides_services) == {
        'arknights.stage_info', 'arknights.stage_data', 'arknights.stage_overview',
    }, maa.provides_services
    assert callable(getattr(maa, 'config_class', None))

    # Real host schema projections for the pinned plugins.
    bgi_schema = worker._build_plugin_schema(bettergi, {}, 'bettergi_adapter', PLUGIN_DIGEST)
    _check_schema_common(
        bgi_schema, module='bettergi_adapter', script_type='BetterGI',
        plugin_hash=PLUGIN_DIGEST, used_slots=False)
    assert bgi_schema['script_root'] == {'group': 'Info', 'field': 'RootPath'}, bgi_schema['script_root']
    assert {'group': 'Run', 'field': 'UseAdmin'} in bgi_schema['elevation_fields'], bgi_schema['elevation_fields']
    assert 'identity_fields' in bgi_schema and bgi_schema['identity_fields']
    for field, wire in (('LastProxyDate', 'string'), ('ProxyTimes', 'int'), ('LastProxyStatus', 'string')):
        assert _schema_field(bgi_schema, 'user', 'Data', field) == {'wire': wire, 'nullable': False}, field
    assert _schema_field(bgi_schema, 'script', 'Run', 'UseAdmin')['wire'] == 'bool'

    okww_schema = worker._build_plugin_schema(okww, {}, 'okww_adapter', PLUGIN_DIGEST)
    _check_schema_common(
        okww_schema, module='okww_adapter', script_type='Okww',
        plugin_hash=PLUGIN_DIGEST, used_slots=False)
    assert okww_schema['script_root'] == {'group': 'Info', 'field': 'RootPath'}, okww_schema['script_root']
    for field, wire in (
        ('LastTaskName', 'string'), ('LastTaskIndex', 'int'), ('LastProxyDate', 'string'),
        ('ProxyTimes', 'int'), ('LastProxyStatus', 'string'),
    ):
        assert _schema_field(okww_schema, 'user', 'Data', field) == {'wire': wire, 'nullable': False}, field
    assert _schema_field(okww_schema, 'script', 'Game', 'Enabled')['wire'] == 'bool'

    maa_schema = worker._build_plugin_schema(maa, {}, 'maa_adapter', PLUGIN_DIGEST)
    _check_schema_common(
        maa_schema, module='maa_adapter', script_type='MAA',
        plugin_hash=PLUGIN_DIGEST, used_slots=False)
    assert maa_schema['script_root'] == {'group': 'info', 'field': 'path'}, maa_schema['script_root']
    for field, wire in (
        ('annihilation_completed_week', 'string'), ('green_ticket_store_month', 'string'),
        ('infrast_plan_index', 'int'), ('last_proxy_date', 'string'), ('proxy_times', 'int'),
    ):
        assert _schema_field(maa_schema, 'user', 'data', field)['wire'] == wire, field
    assert isinstance(maa_schema['projection'].get('plan'), dict), maa_schema['projection']

    # Real config models/normalization/defaults.
    bgi_script = bettergi.decl.script_type.model_validate({})
    assert bgi_script.Run.AccountSwitchMethod == 'MAS'
    assert bgi_script.Run.ProxyTimesLimit == 0
    assert bgi_script.Run.UseAdmin is True
    assert bgi_script.Update.TakeoverEnabled is False
    assert bgi_script.Info.RootPath is None
    bgi_user = bettergi.decl.user_type.model_validate(mount_task_policy({
        'info': {'name': '模型验证', 'remained_day': -1, 'enabled': True},
        'Data': {'LastProxyDate': _old_date(), 'ProxyTimes': 0, 'LastProxyStatus': '未知'},
        'custom_webhooks': [{'url': f'https://invalid.example/{CANARY}'}],
        'notify': {'if_send_statistic': False, 'custom_webhooks': [{'url': f'https://invalid.example/{CANARY}'}]},
    }, {'if_send_statistic': True, 'custom_webhooks': [{'url': CANARY}]}))
    assert bgi_user.info.remained_day == -1
    assert bgi_user.Data.LastProxyDate.utcoffset() == timedelta(hours=4)
    assert bgi_user.Data.ProxyTimes == 0 and bgi_user.Data.LastProxyStatus == '未知'
    assert bgi_user.notify.if_send_statistic is True
    dumped = bgi_user.model_dump_json()
    assert CANARY not in dumped, 'notification source leaked into mounted user config'

    okww_script = okww.decl.script_type.model_validate({})
    assert okww_script.Game.Enabled is False
    assert okww_script.Game.AccountSwitchMethod == 'MAS'
    assert okww_script.Run.failure_replay_enabled is False
    okww_user = okww.decl.user_type.model_validate({})
    assert okww_user.info.mode == 'shared'
    assert okww_user.info.if_quick_config is True
    assert okww_user.info.remained_day == -1
    assert okww_user.Data.LastTaskName == '' and okww_user.Data.LastTaskIndex == 0
    assert okww_user.Data.LastProxyDate.utcoffset() == timedelta(hours=4)
    okww_plan = okww.decl.plan_type.model_validate({'Info': {'Name': '计划', 'Mode': 'ALL'}})
    assert okww_plan.info.name == '计划'
    assert okww.decl.execution_session_check(okww_script, None) is None

    maa_plugin_config = maa.config_class.model_validate({})
    assert maa_plugin_config.stage_cache.content == '{}'
    assert maa_plugin_config.stage_cache.etag == ''
    assert maa_plugin_config.stage_cache.checked_at.utcoffset() == timedelta(hours=8)
    assert maa_plugin_config.stage_cache.checked_at.year == 2000
    cache_snapshot = maa_plugin_config.stage_cache.snapshot()
    assert cache_snapshot.content == '{}' and cache_snapshot.etag == ''
    maa_script = maa.decl.script_type.model_validate({})
    assert maa_script.run.task_transition_method == 'ExitEmulator'
    assert maa_script.run.proxy_times_limit == 0
    assert maa_script.updates.takeover_enabled is False
    maa_user = maa.decl.user_type.model_validate({})
    assert maa_user.data.last_proxy_date.utcoffset() == timedelta(hours=4)
    assert maa_user.data.proxy_times == 0
    assert maa_user.data.annihilation_completed_week == '2000-W01'
    assert maa_user.data.stamina_pipeline_version == 1
    normalized_user = maa.decl.user_type.normalize_payload({
        'info': {'name': '旧账号'},
        'task': {'if_activity_first': True},
        'data': {'proxy_times': 2},
    })
    assert normalized_user['data']['stamina_pipeline_version'] == 1
    assert '旧账号' in normalized_user['data']['stamina_pipeline_backup']
    assert normalized_user['task']['if_event_depot_maintain'] is True
    plans = json.loads(normalized_user['task']['event_depot_maintain_plans'])
    assert any(str(item.get('StageType')) == 'activity' for item in plans), plans
    plan_source = {
        'Info': {'Name': '旧计划', 'Mode': 'ALL'},
        'Days': {'Monday': {'Stage': '1-7', 'MedicineNumb': 2}},
        'ALL': {'Stage': 'CE-6', 'SeriesNumb': '1', 'Stage_1': 'LS-6'},
        'Day2': {'Stage': 'AP-5'},
    }
    plan_normalized = maa.decl.plan_type.normalize_payload(copy.deepcopy(plan_source))
    assert plan_normalized['Monday'] == {'Stage': '1-7', 'MedicineNumb': 2}, plan_normalized
    assert plan_normalized['all']['stage'] == 'CE-6'
    assert plan_normalized['all']['series_numb'] == '1'
    assert plan_normalized['all']['stage_1'] == 'LS-6'
    assert plan_normalized['day2']['stage'] == 'AP-5'
    assert 'Days' not in plan_normalized and 'ALL' not in plan_normalized and 'Day2' not in plan_normalized
    assert plan_source['Days']['Monday']['Stage'] == '1-7'
    script_normalized = maa.decl.script_type.normalize_payload({
        'UserData': {'order': [{'type': 'MaaPluginUserConfig', 'uid': 'u1'}]},
    })
    assert script_normalized['UserData']['order'][0]['type'] == 'MaaUserConfig'

    def check_declaration(plugin, module_name, *, wants=('obs.save_replay',), plan=False):
        contract = PLUGIN_CONTRACTS[module_name]
        assert plugin.script_type_key == contract['script_type'], (module_name, plugin.script_type_key)
        assert getattr(plugin, 'wants', ()) == wants, (module_name, getattr(plugin, 'wants', None))
        assert set(plugin.decl.supported_modes) == {
            getattr(TaskMode, TASK_MODES[mode]) for mode in contract['modes']
        }, (module_name, plugin.decl.supported_modes)
        assert (plugin.decl.plan_type is not None) is plan, (module_name, plugin.decl.plan_type)
        check = plugin.decl.execution_session_check
        if contract['declared']:
            assert callable(check), module_name
        else:
            assert check is None, module_name
        blocked = contract['elevation'] and contract.get('privilege', 'ordinary') != 'inherit-admin'
        assert contract['supports'] == (contract['declared'] and not blocked), module_name

    check_declaration(whimbox, 'whimbox_adapter')
    assert callable(whimbox.decl.execution_session_check)
    assert whimbox.decl.execution_session_check(None, None) is None
    whimbox_schema = worker._build_plugin_schema(whimbox, {}, 'whimbox_adapter', PLUGIN_DIGEST)
    _check_schema_common(
        whimbox_schema, module='whimbox_adapter', script_type='Whimbox',
        plugin_hash=PLUGIN_DIGEST, used_slots=False)
    assert whimbox_schema['script_root'] == {'group': 'Info', 'field': 'RootPath'}, whimbox_schema['script_root']
    assert {'group': 'Run', 'field': 'UseAdmin'} in whimbox_schema['elevation_fields'], whimbox_schema['elevation_fields']
    assert any(item == {'group': 'info', 'field': 'name'} for item in whimbox_schema['identity_fields'])
    for field, wire in (('LastProxyDate', 'string'), ('LastProxyStatus', 'string'), ('ProxyTimes', 'int')):
        assert _schema_field(whimbox_schema, 'user', 'Data', field) == {'wire': wire, 'nullable': False}, field
    assert _schema_field(whimbox_schema, 'script', 'Run', 'UseAdmin') == {'wire': 'bool', 'nullable': False}
    whimbox_script = whimbox.decl.script_type.model_validate({})
    assert whimbox_script.Run.UseAdmin is True
    assert whimbox_script.Run.ProxyTimesLimit == 0
    assert whimbox_script.Update.TakeoverEnabled is False
    assert whimbox_script.Info.RootPath is None
    whimbox_user = whimbox.decl.user_type.model_validate({})
    assert whimbox_user.Data.LastProxyDate.utcoffset() == timedelta(hours=4)
    assert whimbox_user.Data.ProxyTimes == 0
    assert whimbox_user.Task.Options == '{ }'
    assert whimbox_user.OneDragon.IfRunAllAccounts is False

    check_declaration(zzzod, 'zzzod_adapter')
    assert callable(zzzod.decl.execution_session_check)
    assert zzzod.decl.execution_session_check(None, None) is None
    assert callable(zzzod.decl.execution_session_used_slots)
    assert callable(zzzod.decl.new_user_defaults)
    assert zzzod.decl.new_user_defaults() == {'info': {'mode': 'native', 'if_quick_config': False}}
    zzzod_schema = worker._build_plugin_schema(zzzod, {}, 'zzzod_adapter', PLUGIN_DIGEST)
    _check_schema_common(
        zzzod_schema, module='zzzod_adapter', script_type='ZzzOd',
        plugin_hash=PLUGIN_DIGEST, used_slots=True)
    assert zzzod_schema['script_root'] == {'group': 'Info', 'field': 'RootPath'}, zzzod_schema['script_root']
    assert zzzod_schema['elevation_fields'] == [], zzzod_schema['elevation_fields']
    for field, wire in (('LastProxyDate', 'string'), ('LastProxyStatus', 'string'),
                        ('ProxyTimes', 'int'), ('LauncherLastGood', 'string')):
        assert _schema_field(zzzod_schema, 'user', 'Data', field) == {'wire': wire, 'nullable': False}, field
    assert _schema_field(zzzod_schema, 'user', 'info', 'slot_idx') == {'wire': 'int', 'nullable': False}
    assert _schema_field(zzzod_schema, 'script', 'Game', 'AccountSwitch') == {'wire': 'string', 'nullable': False}
    zzzod_script = zzzod.decl.script_type.model_validate({})
    assert zzzod_script.Game.Enabled is False
    assert zzzod_script.Game.AccountSwitch == '单实例切换'
    assert zzzod_script.Run.ProxyTimesLimit == 0
    zzzod_user = zzzod.decl.user_type.model_validate({})
    assert zzzod_user.Game.GamePath is None
    assert zzzod_user.OneDragon.AfterDone == '关闭游戏'
    assert zzzod_user.Data.LastProxyDate.utcoffset() == timedelta(hours=4)
    assert zzzod_user.Data.ProxyTimes == 0

    check_declaration(oknte, 'auto_mas_oknte_adapter', plan=True)
    assert callable(oknte.decl.execution_session_check)
    oknte_script = oknte.decl.script_type.model_validate({})
    assert oknte.decl.execution_session_check(oknte_script, None) is None
    assert oknte.decl.execution_session_check(None, None) == 'unsupported_config'
    oknte_schema = worker._build_plugin_schema(oknte, {}, 'auto_mas_oknte_adapter', PLUGIN_DIGEST)
    _check_schema_common(
        oknte_schema, module='auto_mas_oknte_adapter', script_type='OkNte',
        plugin_hash=PLUGIN_DIGEST, used_slots=False)
    assert oknte_schema['script_root'] == {'group': 'Info', 'field': 'RootPath'}, oknte_schema['script_root']
    assert oknte_schema['elevation_fields'] == [], oknte_schema['elevation_fields']
    for field, wire in (('LastProxyDate', 'string'), ('LastProxyStatus', 'string'),
                        ('ProxyTimes', 'int'), ('LastTaskIndex', 'int')):
        assert _schema_field(oknte_schema, 'user', 'Data', field) == {'wire': wire, 'nullable': False}, field
    assert _schema_field(oknte_schema, 'script', 'Game', 'LaunchMode') == {'wire': 'string', 'nullable': False}
    assert _schema_field(oknte_schema, 'script', 'Run', 'RunTimeLimit') == {'wire': 'int', 'nullable': False}
    assert _schema_field(oknte_schema, 'script', 'Script', 'ConfigPathMode') == {'wire': 'string', 'nullable': False}
    assert oknte_script.Game.LaunchMode == 'Autoplay'
    assert oknte_script.Run.RunTimeLimit == 120
    assert oknte_script.Script.ConfigPathMode == 'Folder'
    assert oknte_script.Info.RootPath is None
    oknte_user = oknte.decl.user_type.model_validate({})
    assert oknte_user.Task.TaskIndex == 2
    assert oknte_user.Data.LastTaskIndex == 0
    assert oknte_user.Data.ProxyTimes == 0
    assert oknte_user.Data.LastProxyDate.utcoffset() == timedelta(hours=4)
    oknte_plan = oknte.decl.plan_type.model_validate({})
    assert oknte_plan.Info.Name == '新 OkNte 计划表'
    assert oknte_plan.Info.Mode == 'Weekly'
    assert isinstance(oknte_plan.ALL.Key.Configs, dict) and oknte_plan.ALL.Key.Configs

    check_declaration(src, 'src_adapter')
    src_schema = worker._build_plugin_schema(src, {}, 'src_adapter', PLUGIN_DIGEST)
    _check_schema_common(
        src_schema, module='src_adapter', script_type='SRC',
        plugin_hash=PLUGIN_DIGEST, used_slots=False)
    assert src_schema['script_root'] == {'group': 'info', 'field': 'path'}, src_schema['script_root']
    assert src_schema['elevation_fields'] == [], src_schema['elevation_fields']
    for field, wire in (('last_proxy_date', 'string'), ('proxy_times', 'int')):
        assert _schema_field(src_schema, 'user', 'data', field) == {'wire': wire, 'nullable': False}, field
    assert _schema_field(src_schema, 'script', 'run', 'task_transition_method') == {'wire': 'string', 'nullable': False}
    assert _schema_field(src_schema, 'script', 'updates', 'takeover_enabled') == {'wire': 'bool', 'nullable': False}
    src_script = src.decl.script_type.model_validate({})
    assert src_script.run.task_transition_method == 'ExitGame'
    assert src_script.updates.takeover_enabled is False
    assert src_script.info.path is None
    src_user = src.decl.user_type.model_validate({})
    assert src_user.stage.channel == 'Relic'
    assert src_user.stage.fuel_reserve == 5
    assert src_user.data.proxy_times == 0
    assert src_user.data.last_proxy_date.utcoffset() == timedelta(hours=4)

    check_declaration(baah, 'baah_adapter')
    baah_schema = worker._build_plugin_schema(baah, {}, 'baah_adapter', PLUGIN_DIGEST)
    _check_schema_common(
        baah_schema, module='baah_adapter', script_type='BAAH',
        plugin_hash=PLUGIN_DIGEST, used_slots=False)
    assert baah_schema['script_root'] == {'group': 'Script', 'field': 'BAAHPath'}, baah_schema['script_root']
    assert baah_schema['elevation_fields'] == [], baah_schema['elevation_fields']
    for field, wire in (('LastProxyDate', 'string'), ('ProxyTimes', 'int')):
        assert _schema_field(baah_schema, 'user', 'Data', field) == {'wire': wire, 'nullable': False}, field
    assert _schema_field(baah_schema, 'script', 'Script', 'IfManageConfig') == {'wire': 'bool', 'nullable': False}
    assert _schema_field(baah_schema, 'script', 'Script', 'PushLogEnabled') == {'wire': 'bool', 'nullable': False}
    assert _schema_field(baah_schema, 'script', 'Run', 'RunTimesLimit') == {'wire': 'int', 'nullable': False}
    assert _schema_field(baah_schema, 'script', 'Update', 'TakeoverEnabled') == {'wire': 'bool', 'nullable': False}
    baah_script = baah.decl.script_type.model_validate({})
    assert baah_script.Script.BAAHPath is None
    assert baah_script.Script.IfManageConfig is True
    assert baah_script.Script.PushLogEnabled is True
    assert baah_script.Run.RunTimesLimit == 2
    assert baah_script.Update.TakeoverEnabled is False
    baah_user = baah.decl.user_type.model_validate({})
    assert baah_user.Data.ProxyTimes == 0
    assert baah_user.Data.LastProxyDate.utcoffset() == timedelta(hours=4)

    from app.execution_session.errors import SessionUnsupported

    async def _check_strict_main_session_boundaries():
        main_request = {
            'session_kind': 'main',
            'tree': {'info': {'execution_session': {'kind': 'main'}}},
        }
        local_request = {
            'session_kind': 'local_user',
            'tree': {'info': {'execution_session': {
                'kind': 'local_user', 'channel_id': 'one',
            }}},
        }
        for label, plugin, config in (
            ('MAA', maa, maa_script),
            ('SRC', src, src_script),
            ('BAAH', baah, baah_script),
        ):
            accepted = await worker._validate_execution_session(
                plugin.decl, config, main_request)
            assert accepted.kind == 'main' and accepted.channel_id is None, (label, accepted)
            for bad_label, request in (
                ('local_user without execution_session_check', local_request),
                ('main without explicit session_kind', {
                    'tree': {'info': {'execution_session': {'kind': 'main'}}},
                }),
                ('conflicting session_kind', {
                    'session_kind': 'main',
                    'tree': {'info': {'execution_session': {
                        'kind': 'local_user', 'channel_id': 'one',
                    }}},
                }),
            ):
                try:
                    await worker._validate_execution_session(plugin.decl, config, request)
                except SessionUnsupported:
                    pass
                else:
                    raise AssertionError((label, bad_label))

    asyncio.run(_check_strict_main_session_boundaries())

    return {
        'BetterGI': bgi_schema,
        'Okww': okww_schema,
        'MAA': maa_schema,
        'Whimbox': whimbox_schema,
        'ZzzOd': zzzod_schema,
        'OkNte': oknte_schema,
        'SRC': src_schema,
        'BAAH': baah_schema,
    }


async def _patched_async_noop(*args, **kwargs):
    return None


@contextlib.asynccontextmanager
async def _null_async_cm(*args, **kwargs):
    yield


def _factory_script_payload(root, *, limit=0, extra_run=None):
    return {
        'Info': {'Name': '验证', 'RootPath': str(root)},
        'Run': {
            'AccountSwitchMethod': 'BGI',
            'ProxyTimesLimit': limit,
            'HardTimeLimit': 120,
            'RunTimeLimit': 10,
            'RunTimesLimit': 3,
            'UseAdmin': True,
            'failure_replay_enabled': False,
            **(extra_run or {}),
        },
        'Update': {'TakeoverEnabled': False, 'Channel': 'stable'},
    }


def _okww_script_payload(root, *, limit=0):
    return {
        'Info': {'Name': '验证', 'RootPath': str(root)},
        'Game': {
            'Enabled': False,
            'AccountSwitchMethod': 'MAS',
            'Path': None,
            'ClientPath': None,
            'IfAutoUpdate': False,
        },
        'Run': {
            'ProxyTimesLimit': limit,
            'HardTimeLimit': 120,
            'RunTimeLimit': 60,
            'RunTimesLimit': 3,
            'failure_replay_enabled': False,
        },
    }


def _bgi_user_snapshot(*, proxy_times=0, last_date=None):
    return {
        'info': {
            'name': '验证账号',
            'remained_day': -1,
            'enabled': True,
            'id': '',
            'mode': 'independent',
            'if_quick_config': True,
        },
        'Data': {
            'LastProxyDate': last_date or _old_date(),
            'ProxyTimes': proxy_times,
            'LastProxyStatus': '未知',
        },
        'OneDragon': {'BossClaimCounts': '{}'},
        'custom_webhooks': [{'url': f'https://invalid.example/{CANARY}'}],
    }


def _okww_user_snapshot(*, proxy_times=0, last_date=None):
    return {
        'info': {
            'name': '验证账号',
            'remained_day': -1,
            'enabled': True,
            'plan_mode': 'Fixed',
            'mode': 'native',
            'if_quick_config': False,
            'id': '',
            'server': '官服',
        },
        'Data': {
            'LastTaskName': '',
            'LastTaskIndex': 0,
            'LastProxyDate': last_date or _old_date(),
            'ProxyTimes': proxy_times,
            'LastProxyStatus': '未知',
        },
        'Task': {},
        'custom_webhooks': [{'url': f'https://invalid.example/{CANARY}'}],
    }


def _oknte_script_payload(root, *, limit=0):
    config_dir = root / 'configs'
    config_dir.mkdir(parents=True, exist_ok=True)
    (config_dir / 'config.json').write_text('{}', 'utf8')
    log_dir = root / 'logs'
    log_dir.mkdir(parents=True, exist_ok=True)
    (log_dir / 'ok-nte.log').write_text('', 'utf8')
    script_path = root / 'ok-nte.exe'
    script_path.write_text('', 'utf8')
    return {
        'Info': {'Name': '验证', 'RootPath': str(root)},
        'Game': {
            'Enabled': False,
            'Type': 'Client',
            'LaunchBeforeTask': False,
            'CloseOnFinish': False,
            'LaunchMode': 'Autoplay',
        },
        'Run': {
            'ProxyTimesLimit': limit,
            'HardTimeLimit': 120,
            'RunTimeLimit': 10,
            'RunTimesLimit': 1,
            'failure_replay_enabled': False,
        },
        'Script': {
            'ScriptPath': str(script_path),
            'LogPath': str(log_dir / 'ok-nte.log'),
            'ConfigPath': str(config_dir),
            'ConfigPathMode': 'Folder',
            'UpdateConfigMode': 'Never',
        },
    }


def _oknte_user_snapshot(*, proxy_times=0, last_date=None):
    return {
        'info': {
            'name': '验证账号',
            'remained_day': -1,
            'enabled': True,
            'plan_mode': 'Fixed',
            'mode': 'shared',
            'if_quick_config': True,
            'id': '',
            'server': '官服',
        },
        'Data': {
            'LastTaskIndex': 0,
            'LastProxyDate': last_date or _today(),
            'ProxyTimes': proxy_times,
            'LastProxyStatus': '未知',
        },
        'Task': {'ExitOnFinish': True, 'TaskIndex': 2},
        'notify': {'push_log_mode': '关闭', 'if_send_statistic': False},
        'custom_webhooks': [{'url': f'https://invalid.example/{CANARY}'}],
    }


def _global_setting_payload():
    return {
        'Replay': {'path': CANARY},
        'Data': {'ShareAppearanceUploads': CANARY, 'IfShowNotice': True},
        'Notify': {
            'IfSendStatistic': False,
            'IfSendSixStar': True,
            'IfPushPlyer': False,
            'SendTaskResultTime': '仅失败时',
            'ServerChanKey': CANARY,
            'KoishiToken': CANARY,
        },
        'notify': {'secret': CANARY},
        'custom_webhooks': [{'url': f'https://invalid.example/{CANARY}'}],
        'Notify_CustomWebhooks': {'webhook': CANARY},
        'Update': {
            'ProxyAddress': '127.0.0.1:7897',
            'MirrorChyanCDK': CANARY,
            'LastUpdateHistory': [{'path': CANARY}],
            'Channel': 'beta',
        },
        'Plugin': {'max_operations': 8},
        'Function': {'HistoryRetentionTime': 30},
        'Download': {'max_running': 2},
    }


def _prepare_tree(root, *, module, script_type, config, snapshot, queued, info_mode='AutoProxy',
                  plugin_package=None, session_kind='local_user', users=1,
                  user_snapshots=None):
    root.mkdir(parents=True, exist_ok=True)
    plugin_package = plugin_package or PLUGIN_CONTRACTS[module]['package']
    script_uid = _uuid()
    script_id = _uuid()
    task_user_uids = []
    account_uids = []
    tree_users = {}
    for index in range(users):
        task_user_uid = _uuid()
        account_uid = _uuid()
        task_user_uids.append(task_user_uid)
        account_uids.append(account_uid)
        tree_users[task_user_uid] = {
            'user_id': account_uid,
            'name': f'验证账号{index + 1}' if users > 1 else '验证账号',
        }
    task_uid = task_user_uids[0]
    execution_session = (
        {'kind': 'main'} if session_kind == 'main'
        else {'kind': 'local_user', 'channel_id': 'one'}
    )
    request = {
        'type': 'run',
        'module': module,
        'plugin_hash': PLUGIN_DIGEST,
        'plugin_package': plugin_package,
        'session_kind': session_kind,
        'global_statistics': False,
        'setting': _global_setting_payload(),
        'proxy': ' 127.0.0.1:7897 ',
        'service_plugins': [],
        'config': config,
        'plans': {},
        'game': None,
        'yomori_script_root': str(root),
        'tree': {
            'task': task_uid,
            'task_info': {'mode': info_mode, 'name': 'CI 验证'},
            'script': script_uid,
            'queued': queued,
            'info': {
                'script_type': script_type,
                'script_id': script_id,
                'name': 'CI 验证',
                'execution_session': execution_session,
            },
            'users': tree_users,
        },
    }
    return {
        'request': request,
        'task_uid': task_uid,
        'task_user_uids': task_user_uids,
        'script_uid': script_uid,
        'script_id': script_id,
        'task_user_uid': task_user_uids[0],
        'account_uids': account_uids,
        'user_snapshots': user_snapshots or {},
        'account_uid': account_uids[0],
        'snapshot': snapshot,
        'root': root,
    }


def _build_scenario_specs(scratch):
    scratch = Path(scratch)
    base_root = scratch / '路径 验证'
    bgi_root = base_root / 'BetterGI test'
    bgi_root.mkdir(parents=True)
    (bgi_root / 'BetterGI.exe').write_text('', 'utf8')
    bgi_root.mkdir(parents=True, exist_ok=True)
    okww_root = base_root / 'OK-WW test'
    (okww_root / 'data' / 'apps' / 'ok-ww' / 'working' / 'configs').mkdir(parents=True)
    (okww_root / 'ok-ww.exe').write_text('', 'utf8')
    (okww_root / 'data' / 'apps' / 'ok-ww' / 'app.json').write_text(
        json.dumps({'current_version': '3.6.7'}), 'utf8')
    (okww_root / 'data' / 'apps' / 'ok-ww' / 'working' / 'configs' / 'config.json').write_text('{}', 'utf8')

    specs = []
    for scenario in ('bgi_success', 'bgi_skip', 'bgi_cancel', 'bgi_exception'):
        skip = scenario == 'bgi_skip'
        tree = _prepare_tree(
            bgi_root, module='bettergi_adapter', script_type='BetterGI',
            config=_factory_script_payload(bgi_root, limit=1 if skip else 0),
            snapshot=_bgi_user_snapshot(
                proxy_times=1 if skip else 0,
                last_date=_today() if skip else None,
            ),
            queued=False,
        )
        tree['scenario'] = scenario
        tree['stop_on_log'] = scenario == 'bgi_cancel'
        tree['plugin_package'] = 'auto-mas-bettergi-adapter'
        specs.append(tree)

    multi = _prepare_tree(
        bgi_root, module='bettergi_adapter', script_type='BetterGI',
        config=_factory_script_payload(bgi_root, limit=1),
        snapshot=_bgi_user_snapshot(proxy_times=0, last_date=None),
        queued=False, users=2,
    )
    multi['user_snapshots'] = {}
    for index, uid in enumerate(multi['task_user_uids']):
        snapshot = _bgi_user_snapshot(
            proxy_times=0 if index == 0 else 1,
            last_date=None if index == 0 else _today())
        snapshot['info']['name'] = f'验证账号{index + 1}'
        multi['user_snapshots'][uid] = snapshot
    multi['scenario'] = 'bgi_multi_account'
    multi['stop_on_log'] = False
    multi['plugin_package'] = 'auto-mas-bettergi-adapter'
    specs.append(multi)

    for scenario in ('okww_success', 'okww_skip', 'okww_cancel', 'okww_exception'):
        skip = scenario == 'okww_skip'
        tree = _prepare_tree(
            okww_root, module='okww_adapter', script_type='Okww',
            config=_okww_script_payload(okww_root, limit=1 if skip else 0),
            snapshot=_okww_user_snapshot(
                proxy_times=1 if skip else 0,
                last_date=_today() if skip else None,
            ),
            queued=skip,
        )
        tree['scenario'] = scenario
        tree['stop_on_log'] = scenario == 'okww_cancel'
        tree['plugin_package'] = 'auto-mas-okww-adapter'
        specs.append(tree)

    oknte_root = base_root / 'OK-NTE test'
    for scenario in ('oknte_success', 'oknte_skip', 'oknte_cancel', 'oknte_exception'):
        skip = scenario == 'oknte_skip'
        tree = _prepare_tree(
            oknte_root, module='auto_mas_oknte_adapter', script_type='OkNte',
            config=_oknte_script_payload(oknte_root, limit=1 if skip else 0),
            snapshot=_oknte_user_snapshot(
                proxy_times=1 if skip else 0,
                last_date=_today(),
            ),
            queued=skip,
        )
        tree['scenario'] = scenario
        tree['stop_on_log'] = scenario == 'oknte_cancel'
        tree['plugin_package'] = 'auto-mas-oknte-adapter'
        specs.append(tree)

    mismatch = _prepare_tree(
        base_root / 'MAA mismatch', module='maa_adapter', script_type='BetterGI',
        config={}, snapshot={}, queued=False,
    )
    mismatch['scenario'] = 'maa_mismatch'
    mismatch['stop_on_log'] = False
    mismatch['plugin_package'] = 'auto-mas-maa-adapter'
    specs.append(mismatch)

    for scenario, module, package in (
        ('whimbox_mismatch', 'whimbox_adapter', 'auto-mas-whimbox-adapter'),
        ('zzzod_mismatch', 'zzzod_adapter', 'auto-mas-zzzod-adapter'),
        ('oknte_mismatch', 'auto_mas_oknte_adapter', 'auto-mas-oknte-adapter'),
        ('src_mismatch', 'src_adapter', 'auto-mas-src-adapter'),
        ('baah_mismatch', 'baah_adapter', 'auto-mas-baah-adapter'),
    ):
        mismatch = _prepare_tree(
            base_root / f'{package} mismatch', module=module, script_type='InvalidType',
            config={}, snapshot={}, queued=False, plugin_package=package,
        )
        mismatch['scenario'] = scenario
        mismatch['stop_on_log'] = False
        mismatch['plugin_package'] = package
        specs.append(mismatch)
    return specs


def _copy_plugin(module_name, destination_src):
    package = _package_root(module_name)
    target = Path(destination_src) / module_name
    shutil.copytree(package, target, ignore=shutil.ignore_patterns('__pycache__', '*.pyc'))
    return target


def _runtime_layout(scratch, module_name, spec):
    root = Path(scratch)
    home = root / 'mas-runtime' / RUNTIME_DIGEST
    package_root = root / spec['plugin_package'] / PLUGIN_DIGEST
    home.mkdir(parents=True, exist_ok=True)
    (root / 'mas-runtime' / '.ready').parent.mkdir(parents=True, exist_ok=True)
    (package_root / 'src').mkdir(parents=True, exist_ok=True)
    _copy_plugin(module_name, package_root / 'src')
    (home / '.ready').write_text(RUNTIME_DIGEST, 'utf8')
    (package_root / '.ready').write_text(PLUGIN_DIGEST, 'utf8')
    return home, package_root


class HostWire:
    """Strict in-memory host side of the worker wire protocol."""

    def __init__(self, *, spec, schema_expectation):
        self.spec = spec
        self.expected = schema_expectation
        self.incoming = queue.Queue()
        self.buffer = bytearray()
        self.closed = False
        self.frames = []
        self.frame_types = []
        self.calls = []
        self.patches = []
        self.script_patches = []
        self.histories = []
        self.notices = []
        self.local_notices = []
        self.proxy_results = []
        self.host_errors = []
        self.active_locks = set()
        self.lock_events = []
        self.game_events = []
        self.used_slot_calls = []
        self.group_calls = []
        self.download_calls = []
        self.download_sessions = {}
        self.maintenance_queries = []
        self.statuses = []
        self.account_admissions = []
        self.schema = None
        self.terminal = None
        self.terminal_count = 0
        self.ready_pid = None
        self._stop_sent = False
        self._reply_ids = []
        self.already_released = set()

    @staticmethod
    def _encode(frame):
        body = json.dumps(frame, ensure_ascii=False, separators=(',', ':')).encode('utf8')
        return len(body).to_bytes(4, 'big') + body

    def feed(self, frame):
        self.incoming.put(self._encode(frame))

    def read(self, count):
        if not self.buffer:
            try:
                chunk = self.incoming.get(timeout=60)
            except queue.Empty:
                self.closed = True
                return b''
            self.buffer.extend(chunk)
        data = bytes(self.buffer[:count])
        del self.buffer[:count]
        return data

    def flush(self):
        pass

    def close(self):
        self.closed = True

    def _wire_ok(self, entry, value):
        wire = entry['wire']
        nullable = entry['nullable']
        if value is None:
            return nullable
        if wire == 'bool':
            return type(value) is bool
        if wire == 'int':
            return type(value) is int
        if wire == 'number':
            return type(value) in (int, float) and math.isfinite(value)
        if wire == 'string':
            return isinstance(value, str)
        if wire == 'array':
            return isinstance(value, list)
        if wire == 'object':
            return isinstance(value, dict)
        if wire == 'any':
            return True
        return False

    def _validate_patch(self, uid, patch, section):
        if not isinstance(patch, dict) or not patch:
            raise ValueError(f'{section} patch must be a non-empty object')
        schema = self.schema
        if schema is None:
            raise ValueError('patch before host_schema')
        allowed = schema.get('writeback', {}).get(section, {})
        for group, content in patch.items():
            if not isinstance(group, str) or group not in allowed:
                raise ValueError(f'disallowed {section} group: {group}')
            if not isinstance(content, dict) or not content:
                raise ValueError(f'disallowed {section} patch shape: {group}')
            for field, value in content.items():
                entry = allowed[group].get(field)
                if entry is None:
                    raise ValueError(f'disallowed {section} field: {group}.{field}')
                if not self._wire_ok(entry, value):
                    raise ValueError(f'wire mismatch: {group}.{field}={value!r}')

    def _rpc_value(self, method, data):
        spec = self.spec
        task_uids = spec.get('task_user_uids') or [spec['task_user_uid']]
        if method == 'try_user':
            uid = data.get('uid')
            if uid not in task_uids:
                raise ValueError(f'unexpected try_user uid: {uid}')
            if uid in self.active_locks:
                self.lock_events.append(('busy', uid))
                return 'busy'
            self.active_locks.add(uid)
            self.lock_events.append(('lease', uid))
            snapshot = (spec.get('user_snapshots') or {}).get(uid, spec['snapshot'])
            return {
                'plans': {},
                'snapshot': copy.deepcopy(snapshot),
                'report_policy': None,
                'statistics': False,
            }
        if method == 'release_user':
            uid = data.get('uid')
            if uid not in self.active_locks:
                raise ValueError(f'release without lease: {uid}')
            self.active_locks.remove(uid)
            self.lock_events.append(('release', uid))
            return None
        if method == 'acquire_user_game':
            uid = data.get('uid')
            if uid not in self.active_locks:
                raise ValueError(f'game acquire without lease: {uid}')
            self.game_events.append(('acquire', uid))
            return {'game': None}
        if method == 'release_user_game':
            uid = data.get('uid')
            if uid not in self.active_locks:
                raise ValueError(f'game release without lease: {uid}')
            self.game_events.append(('release', uid))
            return None
        if method == 'used_slots':
            if 'local_slots' not in data or 'uids' not in data:
                raise ValueError('used_slots must carry local_slots and uids')
            uids = data.get('uids')
            local_slots = data.get('local_slots')
            if (
                not isinstance(uids, list)
                or not uids
                or any(not isinstance(uid, str) or not uid for uid in uids)
                or len(set(uids)) != len(uids)
                or uids != sorted(uids)
            ):
                raise ValueError('used_slots uids invalid')
            if (
                not isinstance(local_slots, list)
                or any(type(slot) is not int or slot < 0 or slot > 0x7FFFFFFF
                       for slot in local_slots)
                or local_slots != sorted(set(local_slots))
            ):
                raise ValueError('used_slots local_slots invalid')
            if not set(uids).issubset(self.active_locks):
                raise ValueError('used_slots outside leased accounts')
            self.used_slot_calls.append({
                'uids': list(uids),
                'local_slots': list(local_slots),
            })
            shared = spec.get('shared_slots', [])
            if not isinstance(shared, list) or any(type(slot) is not int for slot in shared):
                raise ValueError('used_slots response invalid')
            return sorted(set(shared) | set(local_slots))
        if method == 'try_group':
            uids = data.get('uids')
            if (
                not isinstance(uids, list)
                or not uids
                or any(not isinstance(uid, str) or not uid for uid in uids)
                or len(set(uids)) != len(uids)
            ):
                raise ValueError('try_group uids invalid')
            self.group_calls.append(list(uids))
            acquired = []
            try:
                for uid in uids:
                    if uid in self.active_locks:
                        for previous in reversed(acquired):
                            self.active_locks.remove(previous)
                            self.lock_events.append(('release', previous))
                        self.lock_events.append(('busy', uid))
                        return 'busy'
                    self.active_locks.add(uid)
                    acquired.append(uid)
                    self.lock_events.append(('lease', uid))
                snapshots = spec.get('group_snapshots') or {}
                rows = {}
                for uid in uids:
                    snapshot = snapshots.get(
                        uid, (spec.get('user_snapshots') or {}).get(uid, spec['snapshot']))
                    rows[uid] = {
                        'plans': {},
                        'snapshot': copy.deepcopy(snapshot),
                        'report_policy': None,
                        'statistics': False,
                    }
                return rows
            except BaseException:
                for previous in reversed(acquired):
                    if previous in self.active_locks:
                        self.active_locks.remove(previous)
                        self.lock_events.append(('release', previous))
                raise
        if method == 'patch_user':
            uid = data.get('uid')
            if uid not in self.active_locks:
                raise ValueError(f'patch_user without lease: {uid}')
            patch = data.get('patch')
            self._validate_patch(uid, patch, 'user')
            self.patches.append({'uid': uid, 'patch': copy.deepcopy(patch)})
            return None
        if method == 'patch_script':
            uid = data.get('uid')
            if uid != spec['script_uid']:
                raise ValueError(f'patch_script uid mismatch: {uid}')
            patch = data.get('patch')
            self._validate_patch(uid, patch, 'script')
            self.script_patches.append({'uid': uid, 'patch': copy.deepcopy(patch)})
            return None
        if method == 'record_history':
            uid = data.get('uid')
            if uid not in self.active_locks:
                raise ValueError(f'record_history without lease: {uid}')
            record = data.get('record')
            if not isinstance(record, dict):
                raise ValueError('history record must be object')
            if 'attachments' in record:
                raise ValueError('history attachments must not cross worker boundary')
            allowed_keys = {'time', 'username', 'script_name', 'status', 'message', 'logs', 'data'}
            if set(record) - allowed_keys:
                raise ValueError(f'unexpected history keys: {set(record) - allowed_keys}')
            for required in ('time', 'username', 'script_name', 'status', 'message', 'logs'):
                if required not in record:
                    raise ValueError(f'missing history field: {required}')
            try:
                parsed_time = datetime.fromisoformat(str(record['time']).replace('Z', '+00:00'))
            except ValueError as error:
                raise ValueError('invalid history time') from error
            if parsed_time.utcoffset() is None:
                raise ValueError('history time must be timezone aware')
            if record['status'] not in {'success', 'error', 'skipped', 'cancelled'}:
                raise ValueError(f'invalid history status: {record["status"]}')
            for key in ('username', 'script_name', 'message', 'logs'):
                if not isinstance(record[key], str):
                    raise ValueError(f'history {key} must be string')
            if not isinstance(record.get('data', {}), dict):
                raise ValueError('history data must be object')
            history = copy.deepcopy(record)
            history['id'] = _uuid()
            self.histories.append(history)
            return {
                'id': history['id'],
                'time': history['time'],
                'username': history['username'],
                'script_name': history['script_name'],
                'status': history['status'],
                'message': history['message'],
                'storage_error_count': 0,
                'data': history.get('data', {}),
                'attachments': [],
                'storage_errors': [],
                'log_path': None,
                'has_log_fallback': False,
            }
        if method == 'notice':
            notice = data.get('notice')
            if not isinstance(notice, dict):
                raise ValueError('notice payload must be object')
            self.notices.append(copy.deepcopy(notice))
            return None
        if method == 'local_notice':
            notice = data.get('notice')
            if not isinstance(notice, dict):
                raise ValueError('local_notice payload must be object')
            for key in ('title', 'message', 'ticker', 'duration_seconds'):
                if key not in notice:
                    raise ValueError(f'local_notice missing {key}')
            self.local_notices.append(copy.deepcopy(notice))
            return None
        if method in ('proxy_result', 'statistics', 'notify'):
            if method == 'proxy_result':
                self.proxy_results.append({
                    'title': data.get('title'),
                    'report': copy.deepcopy(data.get('report')),
                    'images': copy.deepcopy(data.get('images')),
                    'include_system': data.get('include_system'),
                })
            return {
                'attempted': 0,
                'queued': False,
                'succeeded': [],
                'failed': [],
                'succeeded_ids': [],
                'failures': [],
            }
        if method == 'maintenance':
            game = data.get('game')
            if not isinstance(game, str) or not game:
                raise ValueError('maintenance game invalid')
            self.maintenance_queries.append(game)
            value = spec.get('maintenance')
            if value is not None:
                if (
                    not isinstance(value, list)
                    or len(value) != 2
                    or any(not isinstance(item, str) for item in value)
                ):
                    raise ValueError('maintenance window invalid')
                for item in value:
                    if datetime.fromisoformat(item).utcoffset() is None:
                        raise ValueError('maintenance window must be timezone aware')
            return copy.deepcopy(value)
        if method == 'user_history':
            uid = data.get('uid')
            if uid not in self.active_locks:
                raise ValueError(f'user_history without lease: {uid}')
            return None
        if method == 'download':
            request = data.get('request')
            start = data.get('start')
            if not isinstance(request, dict) or type(start) is not bool:
                raise ValueError('download payload invalid')
            url = request.get('url')
            if not isinstance(url, str) or not url:
                raise ValueError('download request missing url')
            for key in ('key', 'rid', 'content_hash'):
                value = request.get(key)
                if value is not None and (not isinstance(value, str) or not value):
                    raise ValueError(f'download request invalid {key}')
            if request.get('downloader') not in (None, 'builtin', 'fluxdown'):
                raise ValueError('download request invalid downloader')
            cache_key = request.get('key') or url
            session = self.download_sessions.get(cache_key)
            if session is None:
                if start is not True:
                    raise ValueError('download poll before start')
                session = {
                    'request': copy.deepcopy(request),
                    'generation': f'dl-{len(self.download_sessions) + 1}',
                    'polls': 0,
                }
                self.download_sessions[cache_key] = session
            elif session['request'] != request:
                raise ValueError('download request changed for cache key')
            self.download_calls.append({'request': copy.deepcopy(request), 'start': start})
            sequence = spec.get('download_state_sequence') or ('pending', 'running', 'succeeded')
            state = sequence[min(session['polls'], len(sequence) - 1)]
            session['polls'] += 1
            if request.get('rid') is not None:
                identity_type, identity = 'rid', request['rid']
            elif request.get('content_hash') is not None:
                identity_type, identity = 'hash', request['content_hash']
            else:
                identity_type, identity = 'null', None
            total = 1024 if state == 'succeeded' else 0
            return {
                'url': url,
                'key': request.get('key'),
                'identity_type': identity_type,
                'identity': identity,
                'generation': session['generation'],
                'state': state,
                'path': 'downloads/cache.bin' if state == 'succeeded' else None,
                'error_code': None,
                'writer_unconfirmed': bool(spec.get('download_writer_unconfirmed', False)),
                'downloaded': total,
                'total': total,
                'speed': 0,
            }
        raise ValueError(f'unknown host method: {method}')

    def write(self, data):
        raw = bytes(data)
        if len(raw) < 4:
            self.host_errors.append('short frame written')
            return len(raw)
        try:
            frame = json.loads(raw[4:])
        except Exception as error:
            self.host_errors.append(f'malformed output frame: {error}')
            return len(raw)
        if not isinstance(frame, dict) or not isinstance(frame.get('type'), str):
            self.host_errors.append(f'invalid output frame: {frame!r}')
            return len(raw)
        frame_type = frame['type']
        self.frames.append(frame)
        self.frame_types.append(frame_type)
        if not self.frames[:-1] and frame_type != 'ready':
            self.host_errors.append(f'first frame was {frame_type}, not ready')
        if frame_type == 'ready':
            if frame.get('version') != 1:
                self.host_errors.append(f'ready version mismatch: {frame}')
            if frame.get('token') != 'compat-token':
                self.host_errors.append(f'ready token mismatch: {frame}')
            if not isinstance(frame.get('pid'), int):
                self.host_errors.append(f'ready pid invalid: {frame}')
            self.ready_pid = frame.get('pid')
        elif frame_type == 'host_schema':
            if self.schema is not None:
                self.host_errors.append('duplicate host_schema frame')
            if frame.get('version') != 1:
                self.host_errors.append(f'host_schema version invalid: {frame}')
            schema = frame.get('schema')
            if not isinstance(schema, dict):
                self.host_errors.append('host_schema missing schema')
            else:
                self.schema = schema
                expect = self.expected
                try:
                    _check_schema_common(
                        schema, module=expect['module'], script_type=expect['script_type'],
                        plugin_hash=expect.get('plugin_hash', PLUGIN_DIGEST),
                        used_slots=expect['used_slots'],
                        check_root=expect.get('script_root') is not None)
                    if expect.get('script_root') is not None and \
                            schema.get('script_root') != expect['script_root']:
                        raise AssertionError(
                            f"script_root mismatch: {schema.get('script_root')!r} != {expect['script_root']!r}")
                    for field in expect.get('required_user_fields', ()):
                        group, name, wire = field
                        entry = _schema_field(schema, 'user', group, name)
                        if entry is None or entry.get('wire') != wire:
                            raise AssertionError(f'missing schema user field {group}.{name}: {entry!r}')
                except AssertionError as error:
                    self.host_errors.append(str(error))
        elif frame_type == 'call':
            if self.schema is None:
                self.host_errors.append('call before host_schema')
            method = frame.get('method')
            data = frame.get('data')
            call_id = frame.get('id')
            if not isinstance(call_id, int) or not isinstance(method, str) or not isinstance(data, dict):
                self.host_errors.append(f'invalid call frame: {frame!r}')
                return len(raw)
            self.calls.append({'id': call_id, 'method': method, 'data': copy.deepcopy(data)})
            try:
                value = self._rpc_value(method, data)
                reply = {'type': 'reply', 'id': call_id, 'value': value}
            except Exception as error:
                self.host_errors.append(f'rpc {method}: {error}')
                reply = {'type': 'reply', 'id': call_id, 'error': str(error)}
            self.feed(reply)
        elif frame_type == 'terminal':
            self.terminal_count += 1
            self.terminal = copy.deepcopy(frame)
            if self.terminal_count > 1:
                self.host_errors.append('duplicate terminal frame')
            code = frame.get('code')
            if code not in {'ok', 'cancelled', 'error', 'fluxdown_cancel_unconfirmed'}:
                self.host_errors.append(f'invalid terminal code: {code!r}')
            if not isinstance(frame.get('message'), str):
                self.host_errors.append('terminal message missing')
            self.feed({'type': 'settled', 'ok': code == 'ok'})
        elif frame_type == 'status':
            self.statuses.append({'uid': frame.get('uid'), 'status': frame.get('status')})
        elif frame_type == 'log':
            if self.spec.get('stop_on_log') and not self._stop_sent:
                self._stop_sent = True
                self.feed({'type': 'stop_requested'})
        elif frame_type in {'account_admission'}:
            self.account_admissions.append({'admitted': frame.get('admitted')})
        elif frame_type in {'details', 'analysis', 'current', 'pong'}:
            pass
        else:
            self.host_errors.append(f'unknown output frame type: {frame_type}')
        return len(raw)

    def summary(self, result):
        final_status = {}
        for item in self.statuses:
            final_status[item['uid']] = item['status']
        return {
            'result': result,
            'terminal': self.terminal,
            'terminal_count': self.terminal_count,
            'frame_types': self.frame_types,
            'schema': self.schema,
            'calls': self.calls,
            'patches': self.patches,
            'script_patches': self.script_patches,
            'histories': self.histories,
            'notices': self.notices,
            'local_notices': self.local_notices,
            'proxy_results': self.proxy_results,
            'host_errors': self.host_errors,
            'active_locks': sorted(self.active_locks),
            'lock_events': self.lock_events,
            'game_events': self.game_events,
            'used_slot_calls': self.used_slot_calls,
            'group_calls': self.group_calls,
            'download_calls': self.download_calls,
            'maintenance_queries': self.maintenance_queries,
            'statuses': self.statuses,
            'account_admissions': self.account_admissions,
            'final_status': {key: value for key, value in final_status.items() if key},
            'stop_sent': self._stop_sent,
        }


def _scenario_patches(scenario):
    if scenario.endswith('_mismatch'):
        return
    if scenario.startswith('bgi_'):
        behavior = {
            'bgi_success': 'success',
            'bgi_skip': 'unexpected',
            'bgi_cancel': 'cancel',
            'bgi_exception': 'exception',
            'bgi_multi_account': 'success',
        }[scenario]
        manager = importlib.import_module('bettergi_adapter.manager')
        manager.script_install.installation_access = lambda root: contextlib.nullcontext()
        manager.program_update.recover_update_notice = lambda root: None
        manager.program_update.confirm_current_install = _patched_async_noop
        manager.archive_native_backup = lambda *args, **kwargs: None
        manager.prepare_program_update = _patched_async_noop
        auto = importlib.import_module('bettergi_adapter.AutoProxy')
        task_cls = auto.AutoProxyTask
        from app.models.task import LogRecord

        async def kill_managed_process(self):
            return True

        async def fake_run_account(self):
            if behavior == 'unexpected':
                raise AssertionError('skip 场景不应执行 run_account')
            self._ready = True
            self.run_complete = False
            self.log_monitor = None
            self.wait_event = asyncio.Event()
            self.push_log_mode = '关闭'
            self.push_log = []
            self.drop_statistics_enabled = False
            self.partial_failed_steps = 0
            self.warning_steps = 0
            self.execution_failure_summary = ''
            self._user_scripts_started = False
            self.user_start_time = datetime.now()
            self.log_start_time = datetime.now().astimezone()
            root = Path(self.script_config.Info.RootPath)
            self.script_root_path = root
            self.script_exe_path = root / 'BetterGI.exe'
            if behavior == 'success':
                self.cur_user_log = await self.cur_user_item.add_log_record(
                    datetime.now().astimezone(),
                    LogRecord(status='Success!', content=['BetterGI 自动代理完成\n']),
                )
                self.run_complete = True
                return
            if behavior == 'cancel':
                self.cur_user_log = await self.cur_user_item.add_log_record(
                    datetime.now().astimezone(), LogRecord())
                await asyncio.Event().wait()
                return
            self.cur_user_log = await self.cur_user_item.add_log_record(
                datetime.now().astimezone(),
                LogRecord(status='BetterGI 正常运行中', content=['运行中\n']),
            )
            raise RuntimeError('受控异常')

        task_cls.kill_managed_process = kill_managed_process
        task_cls._close_game = _patched_async_noop
        task_cls._native_one_dragon_task_names = lambda self: []
        task_cls._restore_one_dragon_config = lambda self: None
        task_cls.run_user_scripts_before = _patched_async_noop
        task_cls.run_user_scripts_after = _patched_async_noop
        task_cls.wait_game_exit_before_next_user = _patched_async_noop
        task_cls._replay_before_stop = lambda self, **kwargs: _null_async_cm()
        task_cls.run_account = fake_run_account
        return

    if scenario.startswith('okww_'):
        behavior = {
            'okww_success': 'success',
            'okww_skip': 'unexpected',
            'okww_cancel': 'cancel',
            'okww_exception': 'exception',
        }[scenario]
        expander = importlib.import_module('okww_adapter.expander')
        expander.installation_access = lambda root: contextlib.nullcontext()
        expander.archive_native_backup = lambda *args, **kwargs: None

        class _FakeSnapshot:
            def __init__(self, root):
                self.root = Path(root)
                self.live = self.root / 'data' / 'apps' / 'ok-ww' / 'working' / 'configs'

            def begin(self, root):
                return None

            def restore(self):
                return None

            def finish(self, *args, **kwargs):
                return None

        expander.NativeSnapshot = _FakeSnapshot
        auto = importlib.import_module('okww_adapter.AutoProxy')
        task_cls = auto.AutoProxyTask
        from app.models.task import LogRecord

        async def fake_run_account(self):
            if behavior == 'unexpected':
                raise AssertionError('skip 场景不应执行 run_account')
            self.run_complete = False
            self.log_monitor = None
            if behavior == 'success':
                self.cur_user_log = await self.cur_user_item.add_log_record(
                    datetime.now().astimezone(),
                    LogRecord(status='Success!', content=['OK-WW 自动代理完成\n']),
                )
                self.run_complete = True
                return
            if behavior == 'cancel':
                self.cur_user_log = await self.cur_user_item.add_log_record(
                    datetime.now().astimezone(), LogRecord())
                await asyncio.Event().wait()
                return
            self.cur_user_log = await self.cur_user_item.add_log_record(
                datetime.now().astimezone(),
                LogRecord(status='OK-WW 正常运行中', content=['运行中\n']),
            )
            raise RuntimeError('受控异常')

        task_cls._confirm_stopped = _patched_async_noop
        task_cls._wait_game_exit_before_next_user = _patched_async_noop
        task_cls._close_log_details = _patched_async_noop
        task_cls._prepare_log_details = lambda self, *args, **kwargs: None
        task_cls.run_user_scripts_before = _patched_async_noop
        task_cls.run_user_scripts_after = _patched_async_noop
        task_cls._replay_before_stop = lambda self, **kwargs: _null_async_cm()
        task_cls.run_account = fake_run_account
        return

    if scenario.startswith('oknte_'):
        behavior = {
            'oknte_success': 'success',
            'oknte_skip': 'unexpected',
            'oknte_cancel': 'cancel',
            'oknte_exception': 'exception',
        }[scenario]
        expander = importlib.import_module('auto_mas_oknte_adapter.expander')
        expander.archive_native_backup = lambda *args, **kwargs: None
        runtime = importlib.import_module('auto_mas_oknte_adapter.tools.runtime')

        async def confirm_stopped(self, *, all_sessions=False):
            return True

        async def open_oknte(self, *args, **kwargs):
            return None

        async def kill(self):
            return None

        async def is_running(self):
            return False

        runtime.OkNteProcessManager.confirm_stopped = confirm_stopped
        runtime.OkNteProcessManager.open_oknte = open_oknte
        runtime.OkNteProcessManager.kill = kill
        runtime.OkNteProcessManager.is_running = is_running

        auto = importlib.import_module('auto_mas_oknte_adapter.auto_proxy')
        task_cls = auto.AutoProxyTask

        async def noop(self, *args, **kwargs):
            return None

        async def ok_true(self, *args, **kwargs):
            return True

        async def unexpected_launch(self, *args, **kwargs):
            raise AssertionError('OkNte 场景不应由 MAS 拉起游戏')

        async def skip_maintenance(self, *args, **kwargs):
            return False

        def noop_prepare_details(self, *args, **kwargs):
            return None

        class _FakeLogMonitor:
            def __init__(self, time_range, time_format, callback):
                self.time_range = time_range
                self.time_format = time_format
                self.callback = callback
                self.stopped = False

            async def start_monitor_file(self, resolve_path, start_time):
                if behavior == 'success':
                    await self.callback(
                        [
                            'DailyRoutineTask:开始执行日常任务\n',
                            "DailyRoutineTask:info_set success ['日常领取']\n",
                            'DailyRoutineTask:info_set failed []\n',
                            'DailyRoutineTask:info_set skipped []\n',
                            'DailyRoutineTask:结束执行日常任务\n',
                            'Successfully Executed Task, Exiting Game and App!\n',
                        ],
                        datetime.now(),
                    )
                    return
                if behavior == 'exception':
                    raise RuntimeError('受控异常')
                await self.callback(['OK-NTE 正常运行中\n'], datetime.now())
                await asyncio.Event().wait()

            async def stop(self):
                self.stopped = True

        task_cls._mas_launch_game_before_task = unexpected_launch
        task_cls.set_oknte = noop
        task_cls.update_config = noop
        task_cls.run_user_scripts_before = noop
        task_cls.run_user_scripts_after = noop
        task_cls._wait_game_exit_before_next_user = noop
        task_cls._close_log_details = noop
        task_cls._prepare_log_details = noop_prepare_details
        task_cls.clear_maintenance_hit = noop
        task_cls.watch_game_maintenance = noop
        task_cls.skip_on_game_maintenance = skip_maintenance
        task_cls._kill_oknte_process = ok_true
        task_cls.kill_managed_process = ok_true
        task_cls._kill_launcher_process = noop
        task_cls._kill_game_process = noop
        auto.LogMonitor = _FakeLogMonitor
        return

    raise AssertionError(f'unknown scenario: {scenario}')


def _worker_scenario(spec_path, result_path):
    spec = json.loads(Path(spec_path).read_text('utf8'))
    for root in reversed(spec['import_roots']):
        if root not in sys.path:
            sys.path.insert(0, root)
    import yomori_worker as worker

    worker.HOME = Path(spec['home'])
    from app.execution_session import worker_entry

    real_import = worker_entry._import_plugin_class
    patched = {'done': False}

    def import_with_runtime_patches(spec_string):
        plugin_cls = real_import(spec_string)
        if not patched['done'] and spec_string == spec['module']:
            patched['done'] = True
            _scenario_patches(spec['scenario'])
        return plugin_cls

    worker_entry._import_plugin_class = import_with_runtime_patches
    schema_expect = spec['schema_expectation']
    wire = HostWire(spec=spec, schema_expectation=schema_expect)
    wire.feed({'type': 'hello', 'version': 1, 'token': 'compat-token'})
    wire.feed(spec['request'])
    work = Path(spec['work'])
    work.mkdir(parents=True, exist_ok=True)
    result = asyncio.run(worker.run(wire, work))
    summary = wire.summary(result)
    runtime_config = {}
    try:
        from app.core import Config

        setting = getattr(Config, 'setting', None)
        runtime_config = {
            'proxy': getattr(Config, 'proxy', None),
            'setting': (
                setting.model_dump(mode='json')
                if hasattr(setting, 'model_dump')
                else None
            ),
        }
    except Exception as error:
        runtime_config = {'error': f'{type(error).__name__}: {error}'}
    summary['runtime_config'] = runtime_config
    Path(result_path).write_text(json.dumps(summary, ensure_ascii=False, indent=1), 'utf8')


def _run_scenarios(specs, declaration_schemas):
    with tempfile.TemporaryDirectory(prefix='MAS 兼容性 验证 ') as scratch:
        scratch_path = Path(scratch)
        prepared = []
        for item in specs:
            scenario = item['scenario']
            module = item['request']['module']
            package = item['plugin_package']
            case_root = scratch_path / scenario
            case_root.mkdir(parents=True, exist_ok=True)
            home, package_root = _runtime_layout(case_root, module, item)
            import_roots = [str(package_root / 'src')] + _import_roots_for(module)
            contract = PLUGIN_CONTRACTS[module]
            expected_script_type = contract['script_type']
            mismatch = scenario.endswith('_mismatch')
            if mismatch:
                assert item['request']['tree']['info']['script_type'] != expected_script_type, scenario
            schema_expectation = {
                'module': module,
                'script_type': expected_script_type,
                'script_root': declaration_schemas[expected_script_type]['script_root'],
                'used_slots': contract['used_slots'],
                'required_user_fields': list(contract['required_user_fields']),
            }
            spec = {
                'scenario': scenario,
                'module': module,
                'plugin_package': package,
                'home': str(home),
                'import_roots': import_roots,
                'work': str(scratch_path / 'work'),
                'request': item['request'],
                'task_user_uid': item['task_user_uid'],
                'task_user_uids': item.get('task_user_uids') or [item['task_user_uid']],
                'user_snapshots': item.get('user_snapshots') or {},
                'script_uid': item['script_uid'],
                'snapshot': item['snapshot'],
                'stop_on_log': item['stop_on_log'],
                'schema_expectation': schema_expectation,
            }
            spec_path = scratch_path / f'{scenario}.spec.json'
            result_path = scratch_path / f'{scenario}.result.json'
            spec_path.write_text(json.dumps(spec, ensure_ascii=False), 'utf8')
            env = dict(**__import__('os').environ)
            env['PYTHONUTF8'] = '1'
            env['PYTHONIOENCODING'] = 'utf-8'
            process = subprocess.run(
                [sys.executable, str(Path(__file__).resolve()), '--worker-scenario',
                 scenario, '--spec', str(spec_path), '--result', str(result_path)],
                cwd=scratch_path, env=env, capture_output=True, text=True,
                encoding='utf8', errors='replace', timeout=120,
            )
            if process.returncode != 0 or not result_path.is_file():
                raise AssertionError(
                    f'{scenario} child failed: rc={process.returncode}\n'
                    f'STDOUT:\n{process.stdout[-4000:]}\nSTDERR:\n{process.stderr[-4000:]}')
            summary = json.loads(result_path.read_text('utf8'))
            prepared.append((item, summary))
        for item, summary in prepared:
            _assert_scenario(item, summary, declaration_schemas)
        return prepared


def _calls_of(summary, method):
    return [item for item in summary['calls'] if item['method'] == method]


def _assert_base(item, summary, schema_expectation):
    assert summary['host_errors'] == [], (item['scenario'], summary['host_errors'])
    assert summary['active_locks'] == [], (item['scenario'], summary['active_locks'])
    assert summary['frame_types'], item['scenario']
    assert summary['frame_types'][0] == 'ready', (item['scenario'], summary['frame_types'])
    assert summary['frame_types'][1] == 'host_schema', (item['scenario'], summary['frame_types'])
    assert summary['schema'] is not None, item['scenario']
    assert summary['terminal_count'] == 1, (item['scenario'], summary['terminal_count'])
    assert summary['frame_types'][-1] == 'terminal', (item['scenario'], summary['frame_types'])
    schema = summary['schema']
    assert schema['module'] == schema_expectation['module']
    assert schema['script_type'] == schema_expectation['script_type']
    assert schema['plugin_hash'] == PLUGIN_DIGEST
    leaked = json.dumps({
        'histories': summary['histories'],
        'notices': summary['notices'],
        'local_notices': summary['local_notices'],
        'proxy_results': summary['proxy_results'],
        'patches': summary['patches'],
        'script_patches': summary['script_patches'],
        'statuses': summary['statuses'],
        'runtime_config': summary.get('runtime_config'),
    }, ensure_ascii=False)
    assert CANARY not in leaked, item['scenario']
    assert not summary['script_patches'], (item['scenario'], summary['script_patches'])
    runtime = summary.get('runtime_config') or {}
    assert 'error' not in runtime, (item['scenario'], runtime)
    assert runtime.get('proxy') == 'http://127.0.0.1:7897', (item['scenario'], runtime)
    setting = runtime.get('setting')
    assert isinstance(setting, dict), (item['scenario'], setting)
    assert setting.get('Update', {}).get('ProxyAddress') == 'http://127.0.0.1:7897', (
        item['scenario'], setting.get('Update'))
    notify = setting.get('Notify')
    assert isinstance(notify, dict), (item['scenario'], notify)
    assert notify.get('IfSendStatistic') is False, (item['scenario'], notify)
    assert notify.get('IfSendSixStar') is True, (item['scenario'], notify)
    assert notify.get('IfPushPlyer') is False, (item['scenario'], notify)
    assert notify.get('SendTaskResultTime') == '仅失败时', (item['scenario'], notify)
    assert notify.get('ServerChanKey') in ('', None), (item['scenario'], notify)
    assert notify.get('KoishiToken') in ('', None), (item['scenario'], notify)
    assert 'Replay' not in setting, (item['scenario'], setting)
    assert 'notify' not in setting and 'custom_webhooks' not in setting, (
        item['scenario'], set(setting))
    custom_webhooks = setting.get('Notify_CustomWebhooks') or {}
    assert custom_webhooks.get('data') == {} and custom_webhooks.get('order') == [], (
        item['scenario'], custom_webhooks)


def _patch_values(summary, group, field):
    values = []
    for item in summary['patches']:
        content = item['patch'].get(group, {})
        if field in content:
            values.append(content[field])
    return values


def _patched_fields(summary):
    fields = set()
    for item in summary['patches']:
        for group, content in item['patch'].items():
            for field in content:
                fields.add((group, field))
    return fields


def _assert_scenario(item, summary, declaration_schemas):
    scenario = item['scenario']
    module_name = item['request']['module']
    contract = PLUGIN_CONTRACTS[module_name]
    declaration = declaration_schemas[contract['script_type']]
    schema_expectation = {
        'module': module_name,
        'script_type': contract['script_type'],
        'script_root': declaration['script_root'],
        'used_slots': contract['used_slots'],
    }
    _assert_base(item, summary, schema_expectation)
    assert summary['schema'].get('script_root') == declaration['script_root'], (
        scenario, summary['schema'].get('script_root'))
    assert summary['schema'].get('capabilities') == {'used_slots': contract['used_slots']}, (
        scenario, summary['schema'].get('capabilities'))
    task_uid = item['task_user_uid']
    script_uid = item['script_uid']
    final_status = summary['final_status']
    terminal = summary['terminal']
    try_user = _calls_of(summary, 'try_user')
    release_user = _calls_of(summary, 'release_user')
    lock_events = [tuple(event) for event in summary['lock_events'] if event[0] != 'busy']
    game_events = [tuple(event) for event in summary['game_events']]
    history = summary['histories']
    proxy_results = summary['proxy_results']
    local_notices = summary['local_notices']
    notices = summary['notices']

    if scenario.endswith('_mismatch'):
        assert summary['result'] != 0, scenario
        assert terminal['code'] == 'error', terminal
        assert '插件类型与托管不符' in terminal['message'], terminal
        assert not try_user and not release_user and not summary['calls'], summary['calls']
        assert not summary['patches'] and not history and not proxy_results, summary
        assert not summary['statuses'], summary['statuses']
        assert not local_notices and not notices, summary
        return

    if scenario == 'bgi_multi_account':
        assert module_name == 'bettergi_adapter'
        assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
        task_uids = item['task_user_uids']
        assert len(task_uids) == 2 and len(set(task_uids)) == 2, task_uids
        assert {call['data']['uid'] for call in try_user} == set(task_uids), try_user
        assert {call['data']['uid'] for call in release_user} == set(task_uids), release_user
        assert len(try_user) == 2 and len(release_user) == 2, summary['calls']
        assert {uid for name, uid in lock_events if name == 'lease'} == set(task_uids), lock_events
        assert {uid for name, uid in lock_events if name == 'release'} == set(task_uids), lock_events
        assert game_events == [
            ('acquire', task_uids[0]), ('release', task_uids[0]),
            ('acquire', task_uids[1]), ('release', task_uids[1]),
        ], game_events
        assert final_status.get(task_uid) == '完成', final_status
        assert final_status.get(task_uids[1]) == '跳过', final_status
        assert final_status.get(script_uid) == '完成', final_status
        assert len(history) == 1, history
        assert history[0]['username'] == '验证账号1' and history[0]['status'] == 'success', history
        patches_by_uid = {}
        for entry in summary['patches']:
            merged = patches_by_uid.setdefault(entry['uid'], {})
            for group, content in entry['patch'].items():
                merged.setdefault(group, {}).update(content)
        assert set(patches_by_uid) == {task_uids[0]}, patches_by_uid
        assert patches_by_uid[task_uids[0]]['Data']['ProxyTimes'] == 1, patches_by_uid
        assert patches_by_uid[task_uids[0]]['Data']['LastProxyStatus'] == '成功', patches_by_uid
        assert len(proxy_results) == 1, proxy_results
        assert len(notices) == 1 and notices[0]['level'] == 'error', notices
        assert '今日代理次数已达上限' in notices[0]['message'], notices
        assert not local_notices, local_notices
        return

    assert len(try_user) == 1 and len(release_user) == 1, (scenario, summary['calls'])
    assert lock_events == [('lease', task_uid), ('release', task_uid)], lock_events
    if module_name == 'bettergi_adapter':
        assert game_events == [('acquire', task_uid), ('release', task_uid)], game_events
    else:
        assert game_events == [], game_events
    assert any(item['admitted'] is True for item in summary['account_admissions']), summary['account_admissions']

    if scenario in ('bgi_success', 'bgi_cancel', 'bgi_exception', 'bgi_skip'):
        assert module_name == 'bettergi_adapter'
        if scenario == 'bgi_success':
            assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
            assert final_status.get(task_uid) == '完成', final_status
            assert final_status.get(script_uid) == '完成', final_status
            assert len(history) == 1, history
            record = history[0]
            assert record['status'] == 'success', record
            assert record['username'] == '验证账号' and record['script_name'] == 'CI 验证'
            assert record['logs'] == 'BetterGI 自动代理完成\n', record
            assert _patched_fields(summary) == {('Data', 'LastProxyDate'), ('Data', 'ProxyTimes'), ('Data', 'LastProxyStatus')}, summary['patches']
            assert _patch_values(summary, 'Data', 'ProxyTimes')[-1] == 1, summary['patches']
            assert _patch_values(summary, 'Data', 'LastProxyStatus')[-1] == '成功', summary['patches']
            assert len(proxy_results) == 1, proxy_results
            assert '自动代理任务报告' in proxy_results[0]['title'], proxy_results[0]
            assert proxy_results[0]['report']['title'] == '自动代理任务报告', proxy_results[0]
            assert not local_notices and not notices, (local_notices, notices)
            assert summary['frame_types'].count('account_admission') >= 1
        elif scenario == 'bgi_skip':
            assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
            assert final_status.get(task_uid) == '跳过', final_status
            assert final_status.get(script_uid) == '完成', final_status
            assert not history, history
            assert not summary['patches'], summary['patches']
            assert len(proxy_results) == 1, proxy_results
            assert len(notices) == 1 and notices[0].get('level') == 'error', notices
            assert '今日代理次数已达上限' in str(notices[0].get('message', '')), notices
            assert not local_notices, local_notices
        elif scenario == 'bgi_cancel':
            assert summary['result'] != 0, summary['result']
            assert terminal['code'] == 'cancelled', terminal
            assert summary['stop_sent'] is True, summary
            assert final_status.get(task_uid) == '已取消', final_status
            assert final_status.get(script_uid) == '已取消', final_status
            assert len(history) == 1, history
            assert history[0]['status'] == 'cancelled', history[0]
            assert history[0]['message'] == '任务被用户手动中止', history[0]
            assert history[0]['logs'] == '未捕获到任何日志内容', history[0]
            assert _patched_fields(summary) == {('Data', 'LastProxyDate'), ('Data', 'LastProxyStatus')}, summary['patches']
            assert _patch_values(summary, 'Data', 'LastProxyStatus')[-1] == '失败', summary['patches']
            assert len(proxy_results) == 1, proxy_results
            assert not local_notices, local_notices
        elif scenario == 'bgi_exception':
            assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
            assert final_status.get(task_uid) == '异常', final_status
            assert final_status.get(script_uid) == '异常', final_status
            assert len(history) == 1 and history[0]['status'] == 'error', history
            assert history[0]['message'] == 'BetterGI 运行异常: 受控异常', history
            assert history[0]['logs'] == '运行中\n', history
            assert _patched_fields(summary) == {('Data', 'LastProxyDate'), ('Data', 'LastProxyStatus')}, summary['patches']
            assert _patch_values(summary, 'Data', 'LastProxyStatus')[-1] == '失败', summary['patches']
            assert len(notices) == 1 and notices[0].get('level') == 'error', notices
            assert notices[0].get('message') == 'BetterGI 自动代理任务出现异常: 受控异常', notices
            assert len(local_notices) == 1 and local_notices[0]['title'] == 'BetterGI 运行异常', local_notices
            assert '验证账号' in local_notices[0]['message'], local_notices
            assert local_notices[0]['ticker'] == '异常' and local_notices[0]['duration_seconds'] == 3, local_notices
            assert len(proxy_results) == 1, proxy_results
    elif scenario in ('okww_success', 'okww_cancel', 'okww_exception', 'okww_skip'):
        assert module_name == 'okww_adapter'
        if scenario == 'okww_success':
            assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
            assert final_status.get(task_uid) == '完成', final_status
            assert final_status.get(script_uid) == '完成', final_status
            assert len(history) == 1 and history[0]['status'] == 'success', history
            assert history[0]['username'] == '验证账号' and history[0]['script_name'] == 'CI 验证', history
            assert history[0]['logs'] == 'OK-WW 自动代理完成\n', history
            assert _patched_fields(summary) == {
                ('Data', 'LastTaskName'), ('Data', 'LastTaskIndex'),
                ('Data', 'ProxyTimes'), ('Data', 'LastProxyStatus'),
            }, summary['patches']
            assert _patch_values(summary, 'Data', 'LastTaskName')[-1] == 'DailyTask', summary['patches']
            assert _patch_values(summary, 'Data', 'LastTaskIndex')[-1] == 1, summary['patches']
            assert _patch_values(summary, 'Data', 'ProxyTimes')[-1] == 1, summary['patches']
            assert _patch_values(summary, 'Data', 'LastProxyStatus')[-1] == '成功', summary['patches']
            assert len(proxy_results) == 1, proxy_results
            assert '自动代理任务报告' in proxy_results[0]['title'], proxy_results[0]
            assert not local_notices and not notices, (local_notices, notices)
        elif scenario == 'okww_skip':
            assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
            assert final_status.get(task_uid) == '跳过', final_status
            assert final_status.get(script_uid) == '完成', final_status
            assert not history, history
            assert not summary['patches'], summary['patches']
            assert len(proxy_results) == 1, proxy_results
            assert len(notices) == 1 and notices[0].get('level') == 'warning', notices
            assert '今日代理次数已达上限' in str(notices[0].get('message', '')), notices
            assert not local_notices, local_notices
        elif scenario == 'okww_cancel':
            assert summary['result'] != 0, summary['result']
            assert terminal['code'] == 'cancelled', terminal
            assert summary['stop_sent'] is True, summary
            assert final_status.get(task_uid) == '异常', final_status
            assert final_status.get(script_uid) == '已取消', final_status
            assert len(history) == 1 and history[0]['status'] == 'cancelled', history
            assert history[0]['message'] == '任务被用户手动中止', history[0]
            assert history[0]['logs'] == '任务被用户手动中止', history[0]
            assert _patched_fields(summary) == {
                ('Data', 'LastTaskName'), ('Data', 'LastTaskIndex'), ('Data', 'LastProxyStatus'),
            }, summary['patches']
            assert _patch_values(summary, 'Data', 'LastTaskName')[-1] == 'DailyTask', summary['patches']
            assert _patch_values(summary, 'Data', 'LastTaskIndex')[-1] == 1, summary['patches']
            assert _patch_values(summary, 'Data', 'LastProxyStatus')[-1] == '失败', summary['patches']
            assert len(proxy_results) == 1, proxy_results
            assert not local_notices, local_notices
        elif scenario == 'okww_exception':
            assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
            assert final_status.get(task_uid) == '异常', final_status
            assert final_status.get(script_uid) == '异常', final_status
            assert len(history) == 1 and history[0]['status'] == 'error', history
            assert history[0]['message'] == 'OK-WW 运行异常: 受控异常', history
            assert history[0]['logs'] == '运行中\n', history
            assert _patched_fields(summary) == {
                ('Data', 'LastTaskName'), ('Data', 'LastTaskIndex'), ('Data', 'LastProxyStatus'),
            }, summary['patches']
            assert _patch_values(summary, 'Data', 'LastProxyStatus')[-1] == '失败', summary['patches']
            assert len(notices) == 1 and notices[0].get('level') == 'error', notices
            assert notices[0].get('message') == 'OK-WW 自动代理任务出现异常: 受控异常', notices
            assert len(local_notices) == 1 and local_notices[0]['title'] == 'OK-WW 运行异常', local_notices
            assert '验证账号' in local_notices[0]['message'], local_notices
            assert local_notices[0]['ticker'] == '异常' and local_notices[0]['duration_seconds'] == 3, local_notices
            assert len(proxy_results) == 1, proxy_results
    elif scenario in ('oknte_success', 'oknte_skip', 'oknte_cancel', 'oknte_exception'):
        assert module_name == 'auto_mas_oknte_adapter'
        if scenario == 'oknte_success':
            assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
            assert final_status.get(task_uid) == '完成', final_status
            assert final_status.get(script_uid) == '完成', final_status
            assert len(history) == 1 and history[0]['status'] == 'success', history
            assert history[0]['username'] == '验证账号' and history[0]['script_name'] == 'CI 验证', history
            assert history[0]['message'] == 'Success!', history
            assert history[0]['logs'] == (
                'DailyRoutineTask:开始执行日常任务\n'
                "DailyRoutineTask:info_set success ['日常领取']\n"
                'DailyRoutineTask:info_set failed []\n'
                'DailyRoutineTask:info_set skipped []\n'
                'DailyRoutineTask:结束执行日常任务\n'
                'Successfully Executed Task, Exiting Game and App!\n'
            ), history
            assert _patched_fields(summary) == {
                ('Data', 'LastTaskIndex'), ('Data', 'ProxyTimes'), ('Data', 'LastProxyStatus'),
            }, summary['patches']
            assert _patch_values(summary, 'Data', 'LastTaskIndex')[-1] == 2, summary['patches']
            assert _patch_values(summary, 'Data', 'ProxyTimes')[-1] == 1, summary['patches']
            assert _patch_values(summary, 'Data', 'LastProxyStatus')[-1] == '成功', summary['patches']
            assert len(proxy_results) == 1, proxy_results
            assert '自动代理任务报告' in proxy_results[0]['title'], proxy_results[0]
            assert proxy_results[0]['report']['title'] == '自动代理任务报告', proxy_results[0]
            assert '验证账号' in proxy_results[0]['report']['result'], proxy_results[0]
            assert 'Success!' in proxy_results[0]['report']['result'], proxy_results[0]
            assert not local_notices and not notices, (local_notices, notices)
        elif scenario == 'oknte_skip':
            assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
            assert final_status.get(task_uid) == '跳过', final_status
            assert final_status.get(script_uid) == '完成', final_status
            assert not history, history
            assert not summary['patches'], summary['patches']
            assert len(proxy_results) == 1, proxy_results
            assert '今日代理次数已达上限, 跳过该账号' in proxy_results[0]['report']['result'], proxy_results[0]
            assert not local_notices and not notices, (local_notices, notices)
        elif scenario == 'oknte_cancel':
            assert summary['result'] != 0, summary['result']
            assert terminal['code'] == 'cancelled', terminal
            assert summary['stop_sent'] is True, summary
            assert final_status.get(task_uid) == '已取消', final_status
            assert final_status.get(script_uid) == '已取消', final_status
            assert len(history) == 1 and history[0]['status'] == 'cancelled', history
            assert history[0]['message'] == '任务被用户手动中止', history
            assert history[0]['logs'] == '任务被用户手动中止', history
            assert _patched_fields(summary) == {
                ('Data', 'LastTaskIndex'), ('Data', 'LastProxyStatus'),
            }, summary['patches']
            assert _patch_values(summary, 'Data', 'LastTaskIndex')[-1] == 2, summary['patches']
            assert _patch_values(summary, 'Data', 'LastProxyStatus')[-1] == '失败', summary['patches']
            assert len(proxy_results) == 1, proxy_results
            assert not local_notices and not notices, (local_notices, notices)
        elif scenario == 'oknte_exception':
            assert summary['result'] == 0 and terminal['code'] == 'ok', terminal
            assert final_status.get(task_uid) == '异常', final_status
            assert final_status.get(script_uid) == '异常', final_status
            assert len(history) == 1 and history[0]['status'] == 'error', history
            assert history[0]['message'] == 'OK-NTE 运行异常: 受控异常', history
            assert history[0]['logs'] == 'OK-NTE 运行异常: 受控异常', history
            assert _patched_fields(summary) == {
                ('Data', 'LastTaskIndex'), ('Data', 'LastProxyStatus'),
            }, summary['patches']
            assert _patch_values(summary, 'Data', 'LastTaskIndex')[-1] == 2, summary['patches']
            assert _patch_values(summary, 'Data', 'LastProxyStatus')[-1] == '失败', summary['patches']
            assert len(notices) == 1 and notices[0].get('level') == 'error', notices
            assert notices[0].get('message') == 'OK-NTE 自动代理任务出现异常: 受控异常', notices
            assert len(local_notices) == 1 and local_notices[0]['title'] == 'OK-NTE 运行异常', local_notices
            assert '验证账号' in local_notices[0]['message'], local_notices
            assert local_notices[0]['ticker'] == '异常' and local_notices[0]['duration_seconds'] == 3, local_notices
            assert len(proxy_results) == 1, proxy_results
    else:
        raise AssertionError(f'unknown scenario: {scenario}')


def _worker_scenario_cli(argv):
    parser = argparse.ArgumentParser()
    parser.add_argument('--worker-scenario', required=True)
    parser.add_argument('--spec', required=True)
    parser.add_argument('--result', required=True)
    args = parser.parse_args(argv)
    _worker_scenario(args.spec, args.result)


_PROBE_SERVICE_SOURCE = r'''
from pydantic import Field
from auto_mas_core import ConfigGroup, ExtensionPlugin, PluginConfig

TRACE_PATH = __TRACE_PATH__


def _record(line):
    with open(TRACE_PATH, 'a', encoding='utf8') as stream:
        stream.write(line + '\n')


class ProbeServiceConfig(PluginConfig):
    class InfoFields(ConfigGroup):
        marker: str = Field(default='default')

    info: InfoFields = Field(default_factory=InfoFields)


class ProbeService(ExtensionPlugin):
    config_class = ProbeServiceConfig
    provides_services = {__SERVICE_NAME__: 'value'}

    def value(self):
        return self.config.info.marker

    async def on_enable(self):
        _record(__ENABLE_PREFIX__ + ':' + self.config.info.marker)

    async def on_teardown(self):
        _record(__TEARDOWN_LINE__)
'''


_PROBE_MAIN_SOURCE = r'''
from auto_mas_core import (
    ConfigCollection,
    Plugin,
    ScriptAdapterPlugin,
    ScriptEntry,
    ScriptTypeDecl,
    TaskMode,
    UserEntry,
    UserExpander,
    collection,
)

TRACE_PATH = __TRACE_PATH__


def _record(line):
    with open(TRACE_PATH, 'a', encoding='utf8') as stream:
        stream.write(line + '\n')


class ProbeUser(UserEntry):
    pass


class ProbeScript(ScriptEntry):
    users: ConfigCollection[ProbeUser] = collection(ProbeUser)


class ProbeExpander(UserExpander):
    async def main_task(self):
        _record('expander.enter')
        before = Plugin.services.require('probe.before.v1.value')
        after = Plugin.services.require('probe.after.v1.value')
        _record('expander.before=' + before())
        _record('expander.after=' + after())
        _record('expander.script=' + Plugin.services.require('probe.script.v1.ready')())
        users = tuple(self.script_info.users.values())
        assert len(users) == 1, users
        async with self.account_scope(users[0]) as mounted:
            assert mounted is not None
            _record('expander.user=' + mounted.info.name)

    def build_worker(self, user, config, *, device):
        raise NotImplementedError


class ProbeScriptPlugin(ScriptAdapterPlugin):
    script_type_key = 'ProbeRuntime'
    requires = ('probe.before.v1.value',)
    wants = ('probe.after.v1.value',)
    provides_services = {'probe.script.v1.ready': 'ready'}
    decl = ScriptTypeDecl(
        script_type=ProbeScript,
        user_type=ProbeUser,
        expander_class=ProbeExpander,
        supported_modes=(TaskMode.AUTO_PROXY,),
        execution_session_check=None,
    )

    def ready(self):
        return 'ready'

    async def on_enable(self):
        before = self.services.get('probe.before.v1.value')
        after = self.services.get('probe.after.v1.value')
        _record(
            'main.enable:before=' + str(before is not None).lower()
            + ',after=' + str(after is not None).lower()
        )
        assert callable(before) and after is None, (before, after)

    async def on_teardown(self):
        _record('main.teardown')


PLUGIN = ProbeScriptPlugin
'''


def _runtime_proof(spec_path, result_path):
    spec = json.loads(Path(spec_path).read_text('utf8'))
    for root in reversed(spec['import_roots']):
        if root not in sys.path:
            sys.path.insert(0, root)
    import yomori_worker as worker

    worker.HOME = Path(spec['home'])
    wire = HostWire(spec=spec, schema_expectation=spec['schema_expectation'])
    wire.feed({'type': 'hello', 'version': 1, 'token': 'compat-token'})
    wire.feed(spec['request'])
    work = Path(spec['work'])
    work.mkdir(parents=True, exist_ok=True)
    result = asyncio.run(worker.run(wire, work))
    summary = wire.summary(result)
    trace_path = Path(spec['trace'])
    summary['trace'] = (
        trace_path.read_text('utf8').splitlines()
        if trace_path.is_file() else []
    )
    Path(result_path).write_text(
        json.dumps(summary, ensure_ascii=False, indent=1), 'utf8')


def _runtime_contract_checks():
    _prepare_main_paths()

    def service_source(trace_path, service_name, enable_prefix, teardown_line):
        source = _PROBE_SERVICE_SOURCE
        return (
            source
            .replace('__TRACE_PATH__', repr(str(trace_path)))
            .replace('__SERVICE_NAME__', repr(service_name))
            .replace('__ENABLE_PREFIX__', repr(enable_prefix))
            .replace('__TEARDOWN_LINE__', repr(teardown_line))
        )

    def run_case(scratch, case_name, session_kind):
        case_root = Path(scratch) / case_name
        case_root.mkdir(parents=True, exist_ok=True)
        trace_path = case_root / 'trace.txt'
        main_hash = '1' * 64
        before_hash = '2' * 64
        after_hash = '3' * 64
        home = case_root / 'mas-runtime' / RUNTIME_DIGEST
        home.mkdir(parents=True, exist_ok=True)
        (home / '.ready').write_text(RUNTIME_DIGEST, 'utf8')

        before_root = case_root / 'auto-mas-probe-before' / before_hash
        (before_root / 'src' / 'probe_before_svc').mkdir(parents=True)
        (before_root / 'src' / 'probe_before_svc' / '__init__.py').write_text(
            service_source(
                trace_path, 'probe.before.v1.value',
                'before.enable', 'before.teardown'),
            'utf8',
        )
        (before_root / '.ready').write_text(before_hash, 'utf8')

        after_root = case_root / 'auto-mas-probe-after' / after_hash
        (after_root / 'src' / 'probe_after_svc').mkdir(parents=True)
        (after_root / 'src' / 'probe_after_svc' / '__init__.py').write_text(
            service_source(
                trace_path, 'probe.after.v1.value',
                'after.enable', 'after.teardown'),
            'utf8',
        )
        (after_root / '.ready').write_text(after_hash, 'utf8')

        main_root = case_root / 'auto-mas-probe-runtime' / main_hash
        (main_root / 'src' / 'probe_runtime').mkdir(parents=True)
        (main_root / 'src' / 'probe_runtime' / '__init__.py').write_text(
            _PROBE_MAIN_SOURCE.replace('__TRACE_PATH__', repr(str(trace_path))),
            'utf8',
        )
        (main_root / '.ready').write_text(main_hash, 'utf8')

        task_uid = _uuid()
        script_uid = _uuid()
        script_id = _uuid()
        account_uid = _uuid()
        execution_session = (
            {'kind': 'main'} if session_kind == 'main'
            else {'kind': 'local_user', 'channel_id': 'one'}
        )
        request = {
            'type': 'run',
            'module': 'probe_runtime',
            'plugin_hash': main_hash,
            'plugin_package': 'auto-mas-probe-runtime',
            'plugin_name': 'probe_runtime',
            'session_kind': session_kind,
            'global_statistics': False,
            'setting': _global_setting_payload(),
            'proxy': '127.0.0.1:7897',
            'service_plugins': [
                {
                    'name': 'probe.before',
                    'module': 'probe_before_svc:ProbeService',
                    'phase': 'before',
                    'config': {'info': {'marker': 'before-config'}},
                    'plugin_package': 'auto-mas-probe-before',
                    'plugin_hash': before_hash,
                },
                {
                    'name': 'probe.after',
                    'module': 'probe_after_svc:ProbeService',
                    'phase': 'after',
                    'config': {'info': {'marker': 'after-config'}},
                    'plugin_package': 'auto-mas-probe-after',
                    'plugin_hash': after_hash,
                },
            ],
            'config': {},
            'plans': {},
            'game': None,
            'yomori_script_root': str(case_root),
            'tree': {
                'task': task_uid,
                'task_info': {'mode': 'AutoProxy', 'name': 'Probe'},
                'script': script_uid,
                'queued': False,
                'info': {
                    'script_type': 'ProbeRuntime',
                    'script_id': script_id,
                    'name': 'Probe',
                    'execution_session': execution_session,
                },
                'users': {
                    task_uid: {'user_id': account_uid, 'name': 'ProbeAccount'},
                },
            },
        }
        import_roots = []
        for root in (
            str(home),
            str(main_root / 'src'),
            str(before_root / 'src'),
            str(after_root / 'src'),
            str(_worker_file().parent),
            str(_package_root('auto_mas_core').parent),
            str(_package_root('app').parent),
        ):
            if root not in import_roots:
                import_roots.append(root)
        spec = {
            'task_user_uid': task_uid,
            'task_user_uids': [task_uid],
            'user_snapshots': {},
            'script_uid': script_uid,
            'snapshot': {'info': {'name': 'ProbeAccount'}},
            'stop_on_log': False,
            'home': str(home),
            'trace': str(trace_path),
            'work': str(case_root / 'work'),
            'import_roots': import_roots,
            'request': request,
            'schema_expectation': {
                'module': 'probe_runtime',
                'script_type': 'ProbeRuntime',
                'plugin_hash': main_hash,
                'used_slots': False,
                'script_root': None,
                'required_user_fields': [],
            },
        }
        spec_path = case_root / 'spec.json'
        result_path = case_root / 'result.json'
        spec_path.write_text(json.dumps(spec, ensure_ascii=False), 'utf8')
        env = dict(**__import__('os').environ)
        env['PYTHONUTF8'] = '1'
        env['PYTHONIOENCODING'] = 'utf-8'
        process = subprocess.run(
            [sys.executable, str(Path(__file__).resolve()), '--runtime-proof',
             '--spec', str(spec_path), '--result', str(result_path)],
            cwd=case_root, env=env, capture_output=True, text=True,
            encoding='utf8', errors='replace', timeout=120,
        )
        if process.returncode != 0 or not result_path.is_file():
            raise AssertionError(
                f'runtime proof {case_name} failed: rc={process.returncode}\n'
                f'STDOUT:\n{process.stdout[-4000:]}\nSTDERR:\n{process.stderr[-4000:]}')
        return json.loads(result_path.read_text('utf8'))

    with tempfile.TemporaryDirectory(prefix='MAS 运行时契约 ') as scratch:
        main = run_case(scratch, 'main', 'main')
        assert main['host_errors'] == [], main['host_errors']
        assert main['result'] == 0 and main['terminal']['code'] == 'ok', main['terminal']
        assert main['frame_types'][:2] == ['ready', 'host_schema'], main['frame_types']
        assert main['frame_types'][-1] == 'terminal', main['frame_types']
        assert main['schema']['module'] == 'probe_runtime', main['schema']
        assert main['schema']['script_type'] == 'ProbeRuntime', main['schema']
        assert main['schema']['capabilities'] == {'used_slots': False}, main['schema']
        assert len(_calls_of(main, 'try_user')) == 1, main['calls']
        assert len(_calls_of(main, 'release_user')) == 1, main['calls']
        assert main['active_locks'] == [], main['active_locks']
        assert main['trace'] == [
            'before.enable:before-config',
            'main.enable:before=true,after=false',
            'after.enable:after-config',
            'expander.enter',
            'expander.before=before-config',
            'expander.after=after-config',
            'expander.script=ready',
            'expander.user=ProbeAccount',
            'after.teardown',
            'main.teardown',
            'before.teardown',
        ], main['trace']

        rejected = run_case(scratch, 'local_user_rejected', 'local_user')
        assert rejected['host_errors'] == [], rejected['host_errors']
        assert rejected['result'] != 0 and rejected['terminal']['code'] == 'error', rejected['terminal']
        assert '当前配置不支持目标执行会话' in rejected['terminal']['message'], rejected['terminal']
        assert not _calls_of(rejected, 'try_user') and not _calls_of(rejected, 'release_user'), rejected['calls']
        assert rejected['active_locks'] == [], rejected['active_locks']
        assert rejected['trace'] == [
            'before.enable:before-config',
            'main.enable:before=true,after=false',
            'after.enable:after-config',
            'after.teardown',
            'main.teardown',
            'before.teardown',
        ], rejected['trace']


def _rpc_contract_checks():
    _prepare_main_paths()
    from types import SimpleNamespace

    from app.execution_session.rpc_bridge import Accounts, Maintenance, WorkerDownloads
    from app.models.game_maintenance import MaintenanceWindow
    from app.models.schema import DownloadRequest, DownloadSnapshot

    class FakeBridge:
        def __init__(self, responder):
            self.responder = responder
            self.calls = []

        async def call(self, method, **data):
            self.calls.append((method, copy.deepcopy(data)))
            value = self.responder(method, data)
            if isinstance(value, Exception):
                raise value
            return value

    class FakeTaskUser:
        def __init__(self, uid):
            self.uid = uid
            self.info = SimpleNamespace(user_id=uid, name=uid)
            self.states = []
            self.logs = []

        async def set_state(self, status):
            self.states.append(status)

        async def add_log_record(self, time, record):
            self.logs.append(record)

    async def run():
        spec = {
            'task_user_uid': 'u1',
            'script_uid': 's1',
            'snapshot': {'Data': {'ProxyTimes': 0}},
            'group_snapshots': {'u2': {'Data': {'ProxyTimes': 2}}},
            'shared_slots': [3, 1],
            'maintenance': [
                '2026-12-20T00:00:00+00:00',
                '2026-12-20T02:00:00+00:00',
            ],
        }
        wire = HostWire(spec=spec, schema_expectation={})
        for label, data in (
            ('legacy users only', {'users': ['u1']}),
            ('missing uids', {'local_slots': []}),
            ('missing local_slots', {'uids': ['u1']}),
            ('empty uids', {'local_slots': [], 'uids': []}),
            ('unsorted uids', {'local_slots': [], 'uids': ['u2', 'u1']}),
            ('duplicate uids', {'local_slots': [], 'uids': ['u1', 'u1']}),
            ('negative local slot', {'local_slots': [-1], 'uids': ['u1']}),
            ('duplicate local slot', {'local_slots': [1, 1], 'uids': ['u1']}),
            ('unsorted local slot', {'local_slots': [2, 1], 'uids': ['u1']}),
            ('bool local slot', {'local_slots': [True], 'uids': ['u1']}),
        ):
            try:
                wire._rpc_value('used_slots', data)
            except ValueError:
                pass
            else:
                raise AssertionError(('used_slots accepted invalid request', label))
        try:
            wire._rpc_value('used_slots', {'local_slots': [1], 'uids': ['u1']})
        except ValueError:
            pass
        else:
            raise AssertionError('used_slots must reject unleased accounts')
        wire.active_locks.add('u2')
        assert wire._rpc_value('try_group', {'uids': ['u1', 'u2']}) == 'busy'
        assert wire.active_locks == {'u2'}, wire.active_locks
        assert wire.lock_events == [
            ('lease', 'u1'), ('release', 'u1'), ('busy', 'u2'),
        ], wire.lock_events
        wire.active_locks.remove('u2')
        rows = wire._rpc_value('try_group', {'uids': ['u1', 'u2']})
        assert set(rows) == {'u1', 'u2'}, rows
        assert rows['u1']['snapshot']['Data']['ProxyTimes'] == 0, rows
        assert rows['u2']['snapshot']['Data']['ProxyTimes'] == 2, rows
        assert wire._rpc_value('used_slots', {
            'local_slots': [2], 'uids': ['u1', 'u2'],
        }) == [1, 2, 3]
        assert wire.used_slot_calls == [
            {'uids': ['u1', 'u2'], 'local_slots': [2]},
        ], wire.used_slot_calls
        for uid in ('u1', 'u2'):
            wire._rpc_value('release_user', {'uid': uid})
        assert wire.active_locks == set(), wire.active_locks

        request = {
            'url': 'https://example.invalid/asset.zip',
            'key': 'asset-a',
            'downloader': 'builtin',
        }
        first = wire._rpc_value('download', {'request': request, 'start': True})
        assert first['state'] == 'pending' and first['writer_unconfirmed'] is False, first
        second = wire._rpc_value('download', {'request': request, 'start': False})
        assert second['state'] == 'running', second
        third = wire._rpc_value('download', {'request': request, 'start': False})
        assert third['state'] == 'succeeded' and third['downloaded'] == third['total'] > 0, third
        assert [call['start'] for call in wire.download_calls] == [True, False, False]
        assert wire._rpc_value('maintenance', {'game': 'zenless'}) == spec['maintenance']
        assert wire.maintenance_queries == ['zenless']

        used_calls = []

        def used_responder(method, data):
            used_calls.append((method, copy.deepcopy(data)))
            if method == 'used_slots':
                return sorted({4, 2, *data['local_slots']})
            raise AssertionError(method)

        used_bridge = FakeBridge(used_responder)
        import dataclasses
        import yomori_worker as shared_worker

        @dataclasses.dataclass
        class HookDecl:
            expander_class: object
            execution_session_used_slots: object = None
            supported_modes: tuple = ()

        class HookPlugin:
            pass

        original_used_slots = Accounts.used_slots
        shared_worker._install_host_hooks(
            HookPlugin,
            HookDecl(lambda *args, **kwargs: None, lambda *_: [2, 2]),
            {},
        )
        try:
            accounts = Accounts(used_bridge, object, script_entry=object())
            accounts._mounted_users = {
                't1': SimpleNamespace(uid='u1'),
                't2': SimpleNamespace(uid='u2'),
            }
            assert await accounts.used_slots(['u2', 'u1']) == {2, 4}
            assert used_calls == [
                ('used_slots', {'local_slots': [2], 'uids': ['u1', 'u2']}),
            ], used_calls
        finally:
            Accounts.used_slots = original_used_slots

        group_calls = []
        group_responses = ['busy', {'u1': {'plans': {}}, 'u2': None}]
        released = []

        def group_responder(method, data):
            group_calls.append((method, copy.deepcopy(data)))
            if method == 'try_group':
                return group_responses.pop(0)
            if method == 'release_user':
                released.append(data['uid'])
                return None
            raise AssertionError(method)

        group_bridge = FakeBridge(group_responder)
        group_accounts = Accounts(group_bridge, object)
        mounted = []

        @contextlib.asynccontextmanager
        async def fake_mount(user, row):
            mounted.append(('enter', str(user.uid)))
            try:
                yield {'uid': str(user.uid)} if row is not None else None
            finally:
                mounted.append(('exit', str(user.uid)))
                await group_bridge.call('release_user', uid=str(user.uid))

        group_accounts._mount = fake_mount
        users = (FakeTaskUser('u1'), FakeTaskUser('u2'))
        original_sleep = asyncio.sleep

        async def no_sleep(_seconds):
            return None

        asyncio.sleep = no_sleep
        try:
            async with group_accounts.group(users) as entries:
                assert set(entries) == {'u1'}, entries
                assert mounted == [('enter', 'u1')], mounted
        finally:
            asyncio.sleep = original_sleep
        assert users[1].states == ['异常'], users[1].states
        assert mounted == [('enter', 'u1'), ('exit', 'u1')], mounted
        assert released == ['u1'], released
        assert group_calls[:2] == [
            ('try_group', {'uids': ['u1', 'u2']}),
            ('try_group', {'uids': ['u1', 'u2']}),
        ], group_calls
        assert group_calls[2] == ('release_user', {'uid': 'u1'}), group_calls

        download_responses = []

        def download_responder(method, data):
            assert method == 'download', method
            state = download_responses.pop(0)
            return {
                'url': data['request']['url'],
                'key': data['request'].get('key'),
                'identity_type': 'null',
                'identity': None,
                'generation': 'gen-1',
                'state': state[0],
                'downloaded': 0,
                'total': 0,
                'speed': 0,
                'writer_unconfirmed': state[1],
            }

        download_bridge = FakeBridge(lambda method, data: download_responder(method, data))
        download_responses[:] = [('pending', False), ('running', False), ('succeeded', False)]
        download_request = DownloadRequest(
            url='https://example.invalid/asset.zip', key='asset-a'
        )
        asyncio.sleep = no_sleep
        try:
            snapshot = await WorkerDownloads(download_bridge).wait(download_request)
        finally:
            asyncio.sleep = original_sleep
        assert isinstance(snapshot, DownloadSnapshot), snapshot
        assert snapshot.state == 'succeeded' and snapshot.writer_unconfirmed is False, snapshot
        assert [data['start'] for method, data in download_bridge.calls] == [True, False, False]
        assert download_bridge.calls[0][1]['request'] == download_request.model_dump(mode='json')

        unconfirmed_bridge = FakeBridge(lambda method, data: {
            'url': data['request']['url'],
            'key': data['request'].get('key'),
            'identity_type': 'null',
            'identity': None,
            'generation': 'gen-2',
            'state': 'cancelled',
            'downloaded': 0,
            'total': 0,
            'speed': 0,
            'writer_unconfirmed': True,
        })
        unconfirmed = await WorkerDownloads(unconfirmed_bridge).wait(download_request)
        assert unconfirmed.state == 'cancelled' and unconfirmed.writer_unconfirmed is True

        maintenance_calls = []
        empty_bridge = FakeBridge(lambda method, data: maintenance_calls.append(
            (method, copy.deepcopy(data))
        ) or None)
        assert await Maintenance(empty_bridge).get_active('zenless') is None
        assert maintenance_calls == [('maintenance', {'game': 'zenless'})], maintenance_calls

        window_bridge = FakeBridge(lambda method, data: [
            '2026-12-20T00:00:00+00:00', '2026-12-20T02:00:00+00:00',
        ])
        window = await Maintenance(window_bridge).get_active('zenless')
        assert isinstance(window, MaintenanceWindow), window
        assert window.start == datetime.fromisoformat('2026-12-20T00:00:00+00:00')
        assert window.end == datetime.fromisoformat('2026-12-20T02:00:00+00:00')
        assert window_bridge.calls == [('maintenance', {'game': 'zenless'})]

        import dataclasses
        import yomori_worker as worker
        from app.config.core.collection import CollectionOrderItem
        from app.config.core.node import NodeState
        from app.core import Config
        from app.execution_session import rpc_bridge
        from app.execution_session.errors import SessionUnavailable
        from zzzod_adapter import PLUGIN as zzzod_plugin

        with tempfile.TemporaryDirectory(prefix='MAS 共享槽 验证 ') as root:
            if Config.ScriptConfig.activation_state == NodeState.INACTIVE:
                await Config.ScriptConfig.activate()
            script = zzzod_plugin.decl.script_type.build(
                uid=_uuid(), payload={'Info': {'RootPath': root}},
                parent=Config.ScriptConfig,
            )
            await script.activate()
            account_uids = []
            for slot in (3, 5, 7):
                user = zzzod_plugin.decl.user_type.build(
                    uid=_uuid(),
                    payload={
                        'info': {'name': '共享槽账号', 'slot_idx': slot, 'enabled': True},
                        'Data': {
                            'LastProxyDate': _old_date(), 'ProxyTimes': 0,
                            'LastProxyStatus': '未知', 'LauncherLastGood': '',
                        },
                    },
                    parent=script.users,
                )
                await user.activate()
                script.users.data[user.uid] = user
                script.users.order.append(
                    CollectionOrderItem(uid=user.uid, type=type(user).__name__)
                )
                account_uids.append(str(user.uid))
            Config.ScriptConfig.data[script.uid] = script
            Config.ScriptConfig.order.append(
                CollectionOrderItem(uid=script.uid, type=type(script).__name__)
            )

            callback_calls = []
            real_callback = zzzod_plugin.decl.execution_session_used_slots

            def recording_callback(entry, selected):
                callback_calls.append(frozenset(selected))
                return real_callback(entry, selected)

            decl = dataclasses.replace(
                zzzod_plugin.decl, execution_session_used_slots=recording_callback
            )

            class DummyPlugin:
                pass

            worker._install_host_hooks(DummyPlugin, decl, {})
            original_used_slots = rpc_bridge.Accounts.used_slots
            try:
                remote_slots = {1}

                def slot_responder(method, data):
                    if method != 'used_slots':
                        raise AssertionError(method)
                    return sorted(remote_slots | set(data['local_slots']))

                slots_bridge = FakeBridge(slot_responder)
                slots_accounts = rpc_bridge.Accounts(
                    slots_bridge, zzzod_plugin.decl.user_type, None,
                    script_entry=script,
                )
                slots_accounts._mounted_users = {
                    'task-u1': script.users[account_uids[0]],
                    'task-u2': script.users[account_uids[1]],
                    'task-u3': script.users[account_uids[2]],
                }
                assert await slots_accounts.used_slots([account_uids[0]]) == {1, 5, 7}
                assert callback_calls == [frozenset({account_uids[0]})], callback_calls
                assert slots_bridge.calls[0] == (
                    'used_slots',
                    {
                        'local_slots': [5, 7],
                        'uids': sorted([account_uids[0]]),
                    },
                ), slots_bridge.calls

                assert await slots_accounts.used_slots(
                    [account_uids[2], account_uids[1]]) == {1, 3}
                assert slots_bridge.calls[1] == (
                    'used_slots',
                    {
                        'local_slots': [3],
                        'uids': sorted([account_uids[1], account_uids[2]]),
                    },
                ), slots_bridge.calls
                assert len(callback_calls) == 2, callback_calls

                assert await slots_accounts.used_slots(account_uids) == {1}
                assert slots_bridge.calls[2] == (
                    'used_slots',
                    {
                        'local_slots': [],
                        'uids': sorted(account_uids),
                    },
                ), slots_bridge.calls
                assert len(callback_calls) == 3, callback_calls
                try:
                    await slots_accounts.used_slots([])
                except SessionUnavailable:
                    pass
                else:
                    raise AssertionError('used_slots must reject empty accounts')
                try:
                    await slots_accounts.used_slots(['99999999-9999-9999-9999-999999999999'])
                except SessionUnavailable:
                    pass
                else:
                    raise AssertionError('used_slots must reject unleased accounts')
                assert len(slots_bridge.calls) == 3, slots_bridge.calls
            finally:
                rpc_bridge.Accounts.used_slots = original_used_slots

    asyncio.run(run())


def main(argv=None):
    argv = list(sys.argv[1:] if argv is None else argv)
    if '--worker-scenario' in argv:
        _worker_scenario_cli(argv)
        return
    if '--runtime-proof' in argv:
        parser = argparse.ArgumentParser()
        parser.add_argument('--runtime-proof', action='store_true')
        parser.add_argument('--spec', required=True)
        parser.add_argument('--result', required=True)
        args = parser.parse_args(argv)
        _runtime_proof(args.spec, args.result)
        return
    declarations = _declaration_checks()
    _runtime_contract_checks()
    _rpc_contract_checks()
    specs = _build_scenario_specs(tempfile.mkdtemp(prefix='MAS 兼容性 规划 '))
    scenario_names = [item['scenario'] for item in specs]
    assert len(scenario_names) == len(set(scenario_names)), scenario_names
    assert LEGACY_SCENARIOS <= set(scenario_names), LEGACY_SCENARIOS - set(scenario_names)
    prepared = _run_scenarios(specs, declarations)
    print('plugin declaration checks: BetterGI, Okww, MAA, Whimbox, ZzzOd, OkNte, SRC, BAAH')
    print('legacy worker scenarios retained:', len(LEGACY_SCENARIOS))
    print('execution-session main/local_user and service plugin phase checks passed')
    print('execution-session RPC contract checks passed')
    print(f'worker scenarios passed: {", ".join(item["scenario"] for item, _ in prepared)}')
    print(f'validation-canary absent from {len(prepared)} scenario outputs')


if __name__ == '__main__':
    main()
