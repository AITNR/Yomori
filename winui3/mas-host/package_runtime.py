"""Build a relocatable, isolated MAS component on the Windows Actions runner.

Trusted plugin checkouts are pinned by repository and commit. Module, entry,
version, supported task modes, execution-session capability and dependencies
are read from the real plugin declaration instead of a fixed plugin table.
"""
import argparse
import ast
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tomllib
import zipfile

ROOT = Path(__file__).resolve().parents[2]
UPSTREAM = ROOT / 'upstream'
OUT = ROOT / 'mas-assets'
MAS = UPSTREAM / 'mas'
RUNTIME = ROOT / 'mas-stage'

MODE_ATTRIBUTES = {
    'AUTO_PROXY': 'AutoProxy',
    'SCRIPT_CONFIG': 'ScriptConfig',
    'SCRIPT_VIEW': 'ScriptView',
}
DEFAULT_MODES = ['AutoProxy', 'ScriptConfig', 'ScriptView']
ALLOWED_SESSION_REASONS = {'unsupported_config'}
PLUGIN_ID = re.compile(r'^(?!\.{1,2}$)[^/\\:*?"<>|\s\x00-\x1f]{1,80}$')
PACKAGE_NAME = re.compile(r'^auto-mas-[a-z0-9][a-z0-9-]{0,70}$')
MODULE_NAME = re.compile(r'^[A-Za-z_][A-Za-z0-9_]{0,63}$')
FIELD_NAME = re.compile(r'^[A-Za-z_][A-Za-z0-9_]{0,63}$')
REPOSITORY = re.compile(r'^https://github\.com/AUTO-MAS-Project/[A-Za-z0-9._-]+$')
TAG = re.compile(r'^[0-9A-Za-z][0-9A-Za-z._+-]{0,119}$')
I18N_HEADER = re.compile(r'^\s*<!--\s*auto-mas:i18n\s+(.*?)\s*-->', re.S)

# Trusted plugin sources. Only these repositories at these exact commits may
# contribute code to the embedded component manifest. Permissions describe the
# file and process scope shown before installation.
TRUSTED_PLUGINS = [
    {
        'folder': 'bettergi',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-BetterGI-Adapter',
        'ref': '53683fc707f85769c0d412fc15ab8b6b854683b3',
        'display_name': 'BetterGI 专项',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选 BetterGI 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'maa',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-MAA-Adapter',
        'ref': '5ef50a4576407df22592cad7983c12b9c324d41f',
        'display_name': 'MAA 专项',
        'permissions': [
            '读取所选 MAA 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'okww',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-Okww-Adapter',
        'ref': '735e6331b3e1db2a0c9a2aea740aaacfd11820ba',
        'display_name': 'ok-ww 专项',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选 ok-ww 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'whimbox',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter',
        'ref': '515aecf3b5b8ecb228958769bf8af5ab399d5670',
        'display_name': '奇想盒专项',
        # Backend is forced to run as administrator; Yomori workers use the ordinary user token.
        'requires_elevation': True,
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选奇想盒目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'zzzod',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-ZzzOd-Adapter',
        'ref': 'b3da3ef0420c74ebb99ec82b272421670ebf86e4',
        'display_name': '绝区零一条龙专项',
        # auto_proxy.py / gui_session.py always launch the launcher with elevated=True (UAC).
        'requires_elevation': True,
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选绝区零一条龙目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'oknte',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-OkNte-Adapter',
        'ref': '15cb5bdba34d91183e2145a08ea8fce9776a1d07',
        'display_name': 'ok-nte 专项',
        'permissions': [
            '以当前 Windows 账户的普通权限运行',
            '读写所选 ok-nte 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'src',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-SRC-Adapter',
        'ref': '3ebe763343064598c8ed11653b34f855ca7568b1',
        'display_name': 'SRC 专项',
        'permissions': [
            '读取所选 SRC 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
    {
        'folder': 'baah',
        'repository': 'https://github.com/AUTO-MAS-Project/AUTO-MAS-BAAH-Adapter',
        'ref': '2a369074f4d620e1a788673adc6f4205a700b766',
        'display_name': 'BAAH 专项',
        'permissions': [
            '读取所选 BAAH 目录及其自身配置',
            '读写本任务按 Windows 账户、通道和脚本目录隔离的数据目录',
        ],
    },
]

INSTALL_ONLY_NOTE = '插件未声明本地用户执行会话支持（需同时声明 AutoProxy 模式与有效的 execution_session_check），仅可安装检查文件，不会加入执行队列。'
ELEVATION_NOTE = '插件运行时强制要求管理员权限或触发 UAC 提权，Yomori 仅以当前账户普通权限运行插件，无法满足该权限要求，因此仅可安装检查文件，不会加入执行队列。'


def git_value(source, *args):
    try:
        result = subprocess.run(['git', '-C', str(source), *args], check=True,
                                capture_output=True, text=True, timeout=15)
        return result.stdout.strip()
    except Exception:
        return None


def git_commit(source):
    value = git_value(source, 'rev-parse', 'HEAD')
    if value and len(value) == 40 and all(ch in '0123456789abcdef' for ch in value):
        return value
    return None


def normalize_repository(value):
    text = (value or '').strip().rstrip('/')
    if text.lower().endswith('.git'):
        text = text[:-4]
    return text.lower()


def verify_trusted_checkout(source, spec):
    if not source.is_dir():
        raise ValueError(f"Missing trusted plugin checkout: {source}")
    commit = git_value(source, 'rev-parse', 'HEAD')
    if not commit or commit.lower() != spec['ref'].lower():
        raise ValueError(f"{source.name}: checkout commit does not match trusted manifest")
    origin = normalize_repository(git_value(source, 'config', '--get', 'remote.origin.url'))
    if origin != normalize_repository(spec['repository']):
        raise ValueError(f"{source.name}: checkout origin does not match trusted repository")


def source_url(repository, source):
    repository = (repository or '').strip().rstrip('/')
    if not repository:
        raise ValueError('Plugin repository URL missing')
    commit = git_commit(source)
    return f'{repository}/tree/{commit}' if commit else repository


def package(source, name):
    if not any(path.is_file() and path.name.upper().startswith('LICENSE') for path in source.iterdir()):
        raise ValueError(f'Missing license file in {source}')
    path = OUT / f'{name}.zip'
    with zipfile.ZipFile(path, 'w', zipfile.ZIP_DEFLATED, compresslevel=4) as archive:
        for file in sorted(source.rglob('*')):
            if file.is_file() and not set(file.parts).intersection({'.git', '__pycache__', '.venv'}):
                # Checkout times differ on every runner. The archive hash is also the install key.
                entry = zipfile.ZipInfo(file.relative_to(source).as_posix())
                entry.compress_type = zipfile.ZIP_DEFLATED
                entry.create_system = 0
                entry.external_attr = 0x20
                with file.open('rb') as src, archive.open(entry, 'w') as dest:
                    shutil.copyfileobj(src, dest, length=1024 * 1024)
    with path.open('rb') as stream:
        digest = hashlib.file_digest(stream, 'sha256').hexdigest()
    print(name, path.stat().st_size, digest)
    return {'sha256': digest, 'bytes': path.stat().st_size}


def _node_name(node):
    if isinstance(node, ast.Name):
        return node.id
    if isinstance(node, ast.Attribute):
        return node.attr
    return ''


def _dotted(node):
    if isinstance(node, ast.Name):
        return node.id
    if isinstance(node, ast.Attribute):
        prefix = _dotted(node.value)
        return f'{prefix}.{node.attr}' if prefix else node.attr
    return ''


def _constant_str(node):
    if isinstance(node, ast.Constant) and isinstance(node.value, str):
        return node.value
    return None


def _literal_strings(node):
    if isinstance(node, ast.Constant) and isinstance(node.value, str):
        return [node.value]
    return [value for child in ast.walk(node) for value in [_constant_str(child)] if value is not None]


def _parse_module_trees(module_root):
    trees = []
    for path in sorted(module_root.rglob('*.py')):
        if '__pycache__' in path.parts:
            continue
        trees.append((path, ast.parse(path.read_text('utf8'), filename=str(path))))
    return trees


def _top_classes(trees):
    classes = {}
    for _, tree in trees:
        for node in tree.body:
            if isinstance(node, ast.ClassDef):
                classes.setdefault(node.name, []).append(node)
    return classes


def _find_class(name, classes):
    matches = classes.get(name, [])
    if len(matches) != 1:
        raise ValueError(f'Expected one declaration class {name}, found {len(matches)}')
    return matches[0]


def _functions(trees):
    functions = {}
    for _, tree in trees:
        for node in tree.body:
            if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
                functions.setdefault(node.name, node)
    return functions


def _nested_class(cls_node, type_name):
    for item in cls_node.body:
        if isinstance(item, ast.ClassDef) and item.name == type_name:
            return item
    return None


def _direct_fields(cls_node):
    fields = {}
    for item in cls_node.body:
        if isinstance(item, ast.AnnAssign) and isinstance(item.target, ast.Name):
            fields[item.target.id] = (item.annotation, item.value)
        elif isinstance(item, ast.Assign):
            for target in item.targets:
                if isinstance(target, ast.Name):
                    fields[target.id] = (None, item.value)
    return fields


def _class_fields(cls_node, classes, seen=None):
    seen = set() if seen is None else seen
    if id(cls_node) in seen:
        return {}
    seen.add(id(cls_node))
    fields = {}
    for base in cls_node.bases:
        base_name = _node_name(base)
        if base_name in classes and len(classes[base_name]) == 1:
            fields.update(_class_fields(classes[base_name][0], classes, seen))
    fields.update(_direct_fields(cls_node))
    return fields


def _nested_groups(cls_node):
    """Map nested group classes to their outer field names on cls_node."""
    groups = []
    for item in cls_node.body:
        target = None
        annotation = None
        if isinstance(item, ast.AnnAssign) and isinstance(item.target, ast.Name):
            target, annotation = item.target.id, item.annotation
        elif isinstance(item, ast.Assign):
            annotation = item.value
            if len(item.targets) == 1 and isinstance(item.targets[0], ast.Name):
                target = item.targets[0].id
        if target is None or annotation is None:
            continue
        type_name = _node_name(annotation)
        nested = _nested_class(cls_node, type_name)
        if nested is not None:
            groups.append((target, nested))
    return groups


def _operator_modes(node, module_functions):
    if not isinstance(node, (ast.Tuple, ast.List, ast.Set)):
        raise ValueError('supported_modes must be a literal tuple/list/set')
    modes = []
    for item in node.elts:
        attr = _node_name(item) if isinstance(item, ast.Attribute) else None
        if attr not in MODE_ATTRIBUTES:
            value = _constant_str(item)
            if value not in DEFAULT_MODES:
                raise ValueError(f'Unknown supported_modes entry: {ast.dump(item)}')
            mode = value
        else:
            mode = MODE_ATTRIBUTES[attr]
        if mode not in modes:
            modes.append(mode)
    if not modes:
        raise ValueError('supported_modes must not be empty')
    return modes


def _collect_returns(node):
    returns = []

    def walk(current):
        if isinstance(current, (ast.FunctionDef, ast.AsyncFunctionDef, ast.Lambda, ast.ClassDef)):
            return
        if isinstance(current, ast.Return):
            returns.append(current.value)
        for child in ast.iter_child_nodes(current):
            walk(child)

    for statement in node.body:
        walk(statement)
    return returns


def _return_value_ok(value):
    if value is None:
        return True, True
    if isinstance(value, ast.Constant):
        if value.value is None:
            return True, True
        if isinstance(value.value, str) and value.value in ALLOWED_SESSION_REASONS:
            return False, True
        return False, False
    if isinstance(value, ast.IfExp):
        body_none, body_ok = _return_value_ok(value.body)
        else_none, else_ok = _return_value_ok(value.orelse)
        return body_none or else_none, body_ok and else_ok
    return False, False


def _approved_execution_check(node, local_functions, all_functions):
    if node is None:
        return False
    if isinstance(node, ast.Constant) and node.value is None:
        return False
    if isinstance(node, ast.Lambda):
        can_none, valid = _return_value_ok(node.body)
        return can_none and valid
    if isinstance(node, ast.Name):
        function = local_functions.get(node.id) or all_functions.get(node.id)
        if function is None:
            return False
        returns = _collect_returns(function)
        if not returns:
            return True
        can_none = False
        for value in returns:
            allows_none, valid = _return_value_ok(value)
            if not valid:
                return False
            can_none = can_none or allows_none
        return can_none
    return False


def _parse_declaration(trees):
    classes = _top_classes(trees)
    all_functions = _functions(trees)
    found = None
    for path, tree in trees:
        local_functions = {
            node.name: node for node in tree.body
            if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef))
        }
        for cls_node in [node for node in ast.walk(tree) if isinstance(node, ast.ClassDef)]:
            if not any(_node_name(base) == 'ScriptAdapterPlugin' for base in cls_node.bases):
                continue
            assignments = {}
            for item in cls_node.body:
                if isinstance(item, ast.Assign):
                    for target in item.targets:
                        if isinstance(target, ast.Name):
                            assignments[target.id] = item.value
                elif isinstance(item, ast.AnnAssign) and isinstance(item.target, ast.Name) and item.value is not None:
                    assignments[item.target.id] = item.value
            decl = assignments.get('decl')
            if not isinstance(decl, ast.Call) or _node_name(decl.func) != 'ScriptTypeDecl':
                continue
            script_key = _constant_str(assignments.get('script_type_key'))
            if not script_key:
                continue
            if found is not None:
                raise ValueError('Multiple ScriptAdapterPlugin declarations found')
            keywords = {keyword.arg: keyword.value for keyword in decl.keywords if keyword.arg}
            script_type = _node_name(keywords.get('script_type'))
            user_type = _node_name(keywords.get('user_type'))
            if not script_type or not user_type:
                raise ValueError('ScriptTypeDecl requires script_type and user_type')
            plan_node = keywords.get('plan_type')
            plan_type = None
            if plan_node is not None and not (isinstance(plan_node, ast.Constant) and plan_node.value is None):
                plan_type = _node_name(plan_node)
                if not plan_type:
                    raise ValueError('ScriptTypeDecl plan_type must be a class name or None')
            modes = _operator_modes(keywords['supported_modes'], local_functions) \
                if 'supported_modes' in keywords else list(DEFAULT_MODES)
            check_ok = _approved_execution_check(keywords.get('execution_session_check'),
                                                 local_functions, all_functions)
            found = {
                'script_type': script_key,
                'script_type_class': script_type,
                'user_type_class': user_type,
                'plan_type_class': plan_type,
                'supported_modes': modes,
                'check_declared': 'execution_session_check' in keywords and not (
                    isinstance(keywords.get('execution_session_check'), ast.Constant)
                    and keywords['execution_session_check'].value is None),
                'supports_execution': 'AutoProxy' in modes and check_ok,
                'classes': classes,
            }
    if found is None:
        raise ValueError('ScriptAdapterPlugin declaration not found')
    return found


def _find_plan_ref(annotation):
    if annotation is None:
        return None
    for node in ast.walk(annotation):
        if isinstance(node, ast.Call) and _node_name(node.func) == 'ref':
            args = node.args
            target = _constant_str(args[0]) if args else None
            if target != 'PlanConfig':
                continue
            keywords = {keyword.arg: keyword.value for keyword in node.keywords if keyword.arg}
            default = _constant_str(keywords.get('default')) if 'default' in keywords else ''
            if default is None:
                default = ''
            display = _constant_str(keywords.get('display_field')) if 'display_field' in keywords else ''
            return default.strip(), (display or '').strip()
    return None


def _base_user_plan(mas_root):
    path = Path(mas_root) / 'app/models/config/plugin_script.py'
    if not path.is_file():
        return 'plan_id', '-'
    try:
        tree = ast.parse(path.read_text('utf8'), filename=str(path))
        for node in tree.body:
            if isinstance(node, ast.ClassDef) and node.name == 'UserEntry':
                for item in node.body:
                    if isinstance(item, ast.ClassDef) and item.name == 'Info':
                        for name, (annotation, _) in _direct_fields(item).items():
                            result = _find_plan_ref(annotation)
                            if result is not None:
                                return name, result[0] or '-'
    except Exception:
        pass
    return 'plan_id', '-'


def _path_policy_kind(annotation, aliases=None, seen=None):
    if annotation is None:
        return 'dir'
    seen = set() if seen is None else seen
    if isinstance(annotation, ast.Name):
        if annotation.id in seen:
            return 'dir'
        seen.add(annotation.id)
        if aliases and annotation.id in aliases:
            return _path_policy_kind(aliases[annotation.id], aliases, seen)
    for node in ast.walk(annotation):
        if isinstance(node, ast.Call) and _node_name(node.func) == 'path_policy':
            for keyword in node.keywords:
                if keyword.arg == 'kind' and _constant_str(keyword.value) in ('dir', 'file'):
                    return _constant_str(keyword.value)
    return 'dir'


def _editor_metadata(decl, module_root, mas_root):
    trees = _parse_module_trees(module_root)
    classes = _top_classes(trees)
    aliases = {}
    for _, tree in trees:
        for node in tree.body:
            if isinstance(node, ast.Assign):
                for target in node.targets:
                    if isinstance(target, ast.Name):
                        aliases[target.id] = node.value
            elif isinstance(node, ast.AnnAssign) and isinstance(node.target, ast.Name) and node.value is not None:
                aliases[node.target.id] = node.value
    script_cls = _find_class(decl['script_type_class'], classes)
    user_cls = _find_class(decl['user_type_class'], classes)
    plan_cls = _find_class(decl['plan_type_class'], classes) if decl['plan_type_class'] else None

    editor = {
        'script_root_group': None,
        'script_root_field': None,
        'script_root_kind': None,
        'script_name_group': None,
        'script_name_field': None,
        'account_group': 'info',
        'account_name_field': 'name',
        'account_id_field': None,
        'account_password_field': None,
        'account_enabled_field': 'enabled',
        'account_plan_field': None,
        'account_plan_fixed': None,
        'plan_name_group': None,
        'plan_name_field': None,
        'account_plan_json_group': None,
        'account_plan_json_field': None,
    }

    # Script root path and name fields from the declared script config model.
    candidates = []
    script_name_candidates = []
    for group_name, nested in _nested_groups(script_cls):
        fields = _class_fields(nested, classes)
        for field_name, (annotation, _) in fields.items():
            lower = field_name.lower()
            annotation_text = ast.unparse(annotation) if annotation is not None else ''
            if ('path' in annotation_text.lower() and
                    (lower in ('rootpath', 'path') or lower.endswith('path'))):
                if lower == 'rootpath':
                    rank = 0
                elif lower == 'path' and group_name.lower() == 'info':
                    rank = 1
                elif lower.endswith('path') and group_name.lower() in ('info', 'script'):
                    rank = 2
                else:
                    rank = 3
                candidates.append((rank, group_name, field_name, annotation))
            if lower == 'name' and ('str' in annotation_text.lower()):
                script_name_candidates.append((0 if group_name.lower() == 'info' else 1,
                                               group_name, field_name))
    if candidates:
        candidates.sort(key=lambda item: item[:3])
        if len(candidates) > 1 and candidates[0][0] == candidates[1][0] and \
                candidates[0][1:3] != candidates[1][1:3]:
            raise ValueError('Ambiguous script root path declaration')
        _, group_name, field_name, annotation = candidates[0]
        if not FIELD_NAME.fullmatch(group_name) or not FIELD_NAME.fullmatch(field_name):
            raise ValueError('Invalid script root field metadata')
        editor['script_root_group'] = group_name
        editor['script_root_field'] = field_name
        editor['script_root_kind'] = _path_policy_kind(annotation, aliases)
    if script_name_candidates:
        script_name_candidates.sort()
        _, group_name, field_name = script_name_candidates[0]
        if FIELD_NAME.fullmatch(group_name) and FIELD_NAME.fullmatch(field_name):
            editor['script_name_group'] = group_name
            editor['script_name_field'] = field_name

    # Account fields from the declared user info model.
    user_info = None
    user_group_name = None
    for group_name, nested in _nested_groups(user_cls):
        fields = _class_fields(nested, classes)
        if group_name.lower() == 'info' or any(name.lower() == 'name' for name in fields):
            if user_info is None or group_name.lower() == 'info':
                user_info, user_group_name = fields, group_name
    if user_info is None:
        raise ValueError('User info fields not found')
    if not FIELD_NAME.fullmatch(user_group_name):
        raise ValueError('Invalid account group metadata')
    editor['account_group'] = user_group_name
    for key, field in (
        ('account_name_field', 'name'),
        ('account_enabled_field', 'enabled'),
        ('account_id_field', 'id'),
        ('account_password_field', 'password'),
    ):
        for name in user_info:
            if name.lower() == field:
                editor[key] = name
                break
    if editor['account_name_field'] is None or editor['account_enabled_field'] is None:
        raise ValueError('Account name/enabled declaration missing')

    if decl['plan_type_class']:
        plan_ref = None
        for name, (annotation, _) in user_info.items():
            found = _find_plan_ref(annotation)
            if found is not None:
                plan_ref = (name, found[0])
                break
        if plan_ref is None:
            plan_ref = _base_user_plan(mas_root)
        editor['account_plan_field'] = plan_ref[0]
        editor['account_plan_fixed'] = plan_ref[1] or '-'
        plan_fields = []
        for group_name, nested in _nested_groups(plan_cls):
            fields = _class_fields(nested, classes)
            for field_name, (annotation, _) in fields.items():
                if field_name.lower() == 'name':
                    plan_fields.append((group_name, field_name))
        if not plan_fields:
            raise ValueError('Plan display name declaration missing')
        group_name, field_name = plan_fields[0]
        if not FIELD_NAME.fullmatch(group_name) or not FIELD_NAME.fullmatch(field_name):
            raise ValueError('Invalid plan display metadata')
        editor['plan_name_group'] = group_name
        editor['plan_name_field'] = field_name
        if not FIELD_NAME.fullmatch(plan_ref[0]):
            raise ValueError('Invalid account plan field metadata')

    # Optional account group carrying a JSON one-dragon plan string.
    for group_name, nested in _nested_groups(user_cls):
        if group_name.lower() == 'info':
            continue
        fields = _class_fields(nested, classes)
        if 'Plan' not in fields:
            continue
        annotation, value = fields['Plan']
        annotation_text = ast.unparse(annotation) if annotation is not None else ''
        value_text = ast.unparse(value) if value is not None else ''
        if 'str' in annotation_text.lower() and ('一条龙' in value_text or '计划' in value_text):
            if FIELD_NAME.fullmatch(group_name):
                editor['account_plan_json_group'] = group_name
                editor['account_plan_json_field'] = 'Plan'
                break

    for key in ('script_root_group', 'script_root_field', 'script_root_kind',
                'script_name_group', 'script_name_field',
                'account_group', 'account_name_field', 'account_id_field', 'account_password_field',
                'account_enabled_field', 'account_plan_field',
                'plan_name_group', 'plan_name_field', 'account_plan_json_group', 'account_plan_json_field'):
        value = editor[key]
        if value is not None and not FIELD_NAME.fullmatch(value):
            raise ValueError(f'Invalid editor metadata {key}: {value!r}')
    if editor['script_root_kind'] not in (None, 'dir', 'file'):
        raise ValueError(f"Invalid editor metadata script_root_kind: {editor['script_root_kind']!r}")
    if (editor['script_root_group'] is None) != (editor['script_root_kind'] is None):
        raise ValueError('Incomplete editor metadata: script root kind')
    fixed = editor['account_plan_fixed']
    if fixed is not None and (not fixed or len(fixed) > 40 or any(ord(ch) < 32 or ch in chr(13) + chr(10) for ch in fixed)):
        raise ValueError(f'Invalid editor metadata account_plan_fixed: {fixed!r}')
    for left, right in (('script_root_group', 'script_root_field'),
                        ('script_name_group', 'script_name_field'),
                        ('account_plan_field', 'account_plan_fixed'),
                        ('plan_name_group', 'plan_name_field'),
                        ('account_plan_json_group', 'account_plan_json_field')):
        if (editor[left] is None) != (editor[right] is None):
            raise ValueError(f'Incomplete editor metadata pair: {left}/{right}')
    return editor


def _read_readme_display_name(source):
    readme = source / 'README.md'
    if not readme.is_file():
        return None
    match = I18N_HEADER.match(readme.read_text('utf8', errors='ignore'))
    if not match:
        return None
    try:
        payload = json.loads(match.group(1))
        names = payload.get('display_name_i18n') if isinstance(payload, dict) else None
    except (ValueError, TypeError):
        return None
    if not isinstance(names, dict):
        return None
    for locale in ('zh_CN', 'zh-CN', 'en', 'en_US', 'en-US'):
        value = names.get(locale)
        if isinstance(value, str):
            text = value.strip()
            if 0 < len(text) <= 80 and all(ord(ch) >= 32 and ch not in '\r\n\t' for ch in text):
                return text
    return None


def _module_export(source, module):
    module_root = source / 'src' / module
    init = module_root / '__init__.py'
    if not init.is_file():
        raise ValueError(f'{module}: __init__.py missing')
    tree = ast.parse(init.read_text('utf8'), filename=str(init))
    exported = False
    for node in ast.walk(tree):
        if isinstance(node, ast.ImportFrom):
            for alias in node.names:
                if (alias.asname or alias.name) == 'PLUGIN':
                    exported = True
        elif isinstance(node, ast.Assign):
            for target in node.targets:
                if isinstance(target, ast.Name) and target.id == 'PLUGIN':
                    exported = True
        elif isinstance(node, ast.AnnAssign) and isinstance(node.target, ast.Name) and node.target.id == 'PLUGIN':
            exported = True
    if not exported:
        raise ValueError(f'{module}: PLUGIN entry export missing')
    return module_root


def inspect_plugin(source, spec, sdk, mas_root):
    source = Path(source)
    mas_root = Path(mas_root)
    pyproject = tomllib.loads((source / 'pyproject.toml').read_text('utf8'))
    project = pyproject.get('project')
    if not isinstance(project, dict):
        raise ValueError('Plugin pyproject missing [project]')
    name = project.get('name')
    version = project.get('version')
    if not isinstance(name, str) or not PACKAGE_NAME.fullmatch(name):
        raise ValueError(f'Unverified plugin package name: {name!r}')
    if not isinstance(version, str) or not version.strip() or len(version) > 80 or '\n' in version:
        raise ValueError('Plugin version missing')
    keywords = project.get('keywords') or []
    if not isinstance(keywords, list) or 'auto-mas-plugin' not in keywords:
        raise ValueError(f'{name}: auto-mas-plugin keyword missing')
    ids = [item.removeprefix('auto-mas-id:') for item in keywords
           if isinstance(item, str) and item.startswith('auto-mas-id:')]
    if len(ids) != 1 or not PLUGIN_ID.fullmatch(ids[0]):
        raise ValueError(f'{name}: plugin identity keyword missing or invalid')
    plugin_id = ids[0]
    if not str(project.get('requires-python', '')).startswith('>=3.12'):
        raise ValueError(f'Unverified Python requirement: {project.get("requires-python")!r}')
    dependencies = project.get('dependencies') or []
    expected_dependency = f'auto-mas-core=={sdk}'
    if not isinstance(dependencies, list) or dependencies != [expected_dependency]:
        raise ValueError(f'Unverified dependency set: {dependencies!r}')
    license_name = project.get('license')
    if not isinstance(license_name, str) or not license_name.strip() or '\n' in license_name:
        raise ValueError(f'{name}: license metadata missing')
    urls = project.get('urls') or {}
    repository = urls.get('Repository') or urls.get('Homepage') or ''
    if not isinstance(repository, str) or not REPOSITORY.fullmatch(repository.strip().rstrip('/')):
        raise ValueError(f'{name}: repository is not a trusted AUTO-MAS project URL')
    repository = repository.strip().rstrip('/')

    src = source / 'src'
    modules = sorted(path.name for path in src.iterdir()
                     if path.is_dir() and (path / '__init__.py').is_file() and not path.name.startswith('.'))
    if len(modules) != 1 or not MODULE_NAME.fullmatch(modules[0]):
        raise ValueError(f'{name}: expected one importable module under src')
    module = modules[0]
    module_root = _module_export(source, module)
    entry = f'src/{module}/__init__.py'
    trees = _parse_module_trees(module_root)
    decl = _parse_declaration(trees)
    editor = _editor_metadata(decl, module_root, mas_root)

    display_name = _read_readme_display_name(source) or spec['display_name']
    requires_elevation = bool(spec.get('requires_elevation', False))
    supports_execution = decl['supports_execution'] and not requires_elevation
    permissions = list(spec['permissions'])
    if not supports_execution:
        permissions.append(ELEVATION_NOTE if requires_elevation else INSTALL_ONLY_NOTE)
    return {
        'plugin_id': plugin_id,
        'display_name': display_name,
        'version': version.strip(),
        'module': module,
        'entry': entry,
        'script_type': decl['script_type'],
        'supported_modes': decl['supported_modes'],
        'declared_supports_execution': decl['supports_execution'],
        'requires_elevation': requires_elevation,
        'supports_execution': supports_execution,
        'dependencies': list(dependencies),
        'license': license_name.strip(),
        'source': f"{spec['repository']}/tree/{spec['ref']}",
        'repository': repository,
        'permissions': permissions,
        'editor': editor,
    }


def build(tag='unpublished'):
    if sys.platform != 'win32' or sys.version_info[:2] != (3, 12):
        raise RuntimeError('Windows CPython 3.12 required')
    tag = (tag or '').strip()
    if not TAG.fullmatch(tag):
        raise ValueError(f'Invalid component tag: {tag!r}')
    OUT.mkdir()
    RUNTIME.mkdir()
    base = Path(sys.base_prefix)
    for pattern in ('python.exe', '*.dll', 'LICENSE.txt'):
        for file in base.glob(pattern):
            shutil.copy2(file, RUNTIME)
    shutil.copytree(base / 'DLLs', RUNTIME / 'DLLs')
    shutil.copytree(base / 'Lib', RUNTIME / 'Lib', ignore=shutil.ignore_patterns('site-packages', '__pycache__', 'test', 'idlelib', 'ensurepip'))
    subprocess.run(['uv', 'export', '--frozen', '--no-dev', '--no-emit-project', '-o', 'requirements-runtime.txt'], cwd=MAS, check=True)
    subprocess.run(['uv', 'pip', 'install', '--target', str(RUNTIME / 'Lib/site-packages'),
                    '--require-hashes', '-r', str(MAS / 'requirements-runtime.txt')], check=True)
    # The private interpreter never inherits system Python packages or PYTHONPATH.
    (RUNTIME / 'python312._pth').write_text('Lib\nDLLs\n.\nLib/site-packages\nsdk\nimport site\n', encoding='ascii')
    for folder in ('app', 'res'):
        shutil.copytree(MAS / folder, RUNTIME / folder)
    shutil.copytree(MAS / 'plugins/auto_mas_core/src', RUNTIME / 'sdk')
    for file in ('LICENSE', 'pyproject.toml', 'uv.lock', 'interface.json'):
        shutil.copy2(MAS / file, RUNTIME / file)
    for file in (ROOT / 'winui3/mas-host').glob('yomori_*.py'):
        shutil.copy2(file, RUNTIME / file.name)
    sdk = tomllib.loads((MAS / 'plugins/auto_mas_core/pyproject.toml').read_text('utf8'))['project']['version']
    mas_project = tomllib.loads((MAS / 'pyproject.toml').read_text('utf8'))['project']
    runtime = package(RUNTIME, 'mas-runtime')
    runtime.update(
        entry='python.exe',
        sdk=sdk,
        license='PSF-2.0 AND AGPL-3.0-or-later',
        source=source_url(mas_project.get('urls', {}).get('Repository') or 'https://github.com/AUTO-MAS-Project/AUTO-MAS', MAS),
        display_name='私有 Python 和 MAS SDK',
        permissions=[
            '仅在任务 Worker 中按需运行，不加入系统 PATH 或注册表',
            '只读加载固定运行环境与插件，运行数据写入本次任务的私有目录',
        ],
    )
    manifest = {'schema': 2, 'tag': tag, 'runtime': runtime, 'sdk': sdk, 'plugins': {}}
    for spec in TRUSTED_PLUGINS:
        source = UPSTREAM / spec['folder']
        verify_trusted_checkout(source, spec)
        info = inspect_plugin(source, spec, sdk, MAS)
        project = tomllib.loads((source / 'pyproject.toml').read_text('utf8'))['project']
        item = package(source, project['name'])
        item.update(info)
        manifest['plugins'][project['name']] = item
        print('Plugin', project['name'], 'module=' + info['module'], 'script_type=' + info['script_type'],
              'modes=' + ','.join(info['supported_modes']),
              'supports_execution=' + str(info['supports_execution']).lower())
    (OUT / 'mas-components.json').write_text(json.dumps(manifest, indent=2, ensure_ascii=False), 'utf8')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--tag', default='unpublished', help='component archive tag')
    build(parser.parse_args().tag)
