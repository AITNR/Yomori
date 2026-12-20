"""Worker-side trust, execution-session, and shared-slot contracts."""
import sys
from pathlib import Path


def _within(path, root):
    try:
        path.relative_to(root)
        return True
    except ValueError:
        return False


def verify_loaded_plugin_class(plugin_cls, expected_module, allowed_root):
    """Verify that both the requested module and the returned class came from a trusted root."""
    root = Path(allowed_root).resolve()
    imported = sys.modules.get(expected_module)
    origin = getattr(imported, '__file__', None)
    if not isinstance(origin, str) or not _within(Path(origin).resolve(), root):
        raise ValueError('plugin module path outside trusted component')
    class_module = getattr(plugin_cls, '__module__', None)
    owner = sys.modules.get(class_module) if isinstance(class_module, str) else None
    owner_file = getattr(owner, '__file__', None)
    if not isinstance(owner_file, str) or not _within(Path(owner_file).resolve(), root):
        raise ValueError('plugin class path outside trusted component')


def validate_session_envelope(request, unsupported_cls):
    """Validate the lightweight session contract without importing an upstream plugin."""
    if not isinstance(request, dict):
        raise unsupported_cls('执行会话目标无效')
    tree = request.get('tree')
    info = tree.get('info') if isinstance(tree, dict) else None
    raw = info.get('execution_session') if isinstance(info, dict) else None
    if not isinstance(raw, dict) or not raw:
        raise unsupported_cls('执行会话目标无效')
    kind = raw.get('kind')
    if not isinstance(kind, str) or not kind:
        raise unsupported_cls('执行会话目标无效')
    channel = raw.get('channel_id')
    if kind not in ('main', 'local_user'):
        raise unsupported_cls('当前执行器不支持该执行会话')
    if kind == 'local_user':
        if not isinstance(channel, str) or not channel or ':' in channel or \
                any(character.isspace() for character in channel):
            raise unsupported_cls('执行会话目标无效')
    elif channel is not None:
        raise unsupported_cls('执行会话目标无效')
    if 'session_kind' in request:
        declared = request.get('session_kind')
        if not isinstance(declared, str) or declared not in ('main', 'local_user'):
            raise unsupported_cls('执行会话类型无效')
        if declared != kind:
            raise unsupported_cls('执行会话类型与任务配置不符')
    elif kind == 'main':
        raise unsupported_cls('主会话需由主控明确声明')
    return raw


def execution_session_spec(request, spec_cls, unsupported_cls):
    """Resolve the actual task session and reject a top-level session_kind that disagrees with it."""
    raw = validate_session_envelope(request, unsupported_cls)
    try:
        spec = spec_cls.model_validate(raw)
    except Exception as error:
        raise unsupported_cls('执行会话目标无效') from error
    if spec.kind not in ('main', 'local_user'):
        raise unsupported_cls('当前执行器不支持该执行会话')
    return spec


def normalize_slot_indexes(values, error_cls, message):
    """Validate and sort plugin slot indexes before they cross the Worker RPC boundary."""
    if not isinstance(values, (list, tuple, set, frozenset)):
        raise error_cls(message)
    result = set()
    for value in values:
        if not isinstance(value, int) or isinstance(value, bool) or value < 0 or value > 0x7FFFFFFF:
            raise error_cls(message)
        result.add(value)
    return sorted(result)
