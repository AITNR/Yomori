"""Collect editable MAS configuration fields from plugin declarations.

The collector only reads Python syntax. It does not import plugin code or
evaluate defaults, so encrypted values and other credential defaults never
enter the editor metadata attached to the component manifest.
"""

import ast
import json
from pathlib import Path
from types import SimpleNamespace


_UNRESOLVED = object()
_ENUM_BASES = {"Enum", "StrEnum", "IntEnum", "Flag", "IntFlag"}
_EXCLUDED_WRAPPERS = {
    "ConfigCollection",
    "PrivateAttr",
    "Trigger",
    "Virtual",
}
_SECRET_TYPES = {
    "EncryptedValue",
    "Secret",
    "SecretBytes",
    "SecretStr",
}
_PATH_TYPES = {
    "DirectoryPath",
    "FilePath",
    "FolderPath",
    "Path",
    "PathLike",
    "PurePath",
    "WindowsPath",
}
_CONTAINER_BASES = {
    "Collection",
    "Deque",
    "Dict",
    "FrozenSet",
    "Iterable",
    "Iterator",
    "List",
    "Mapping",
    "MutableMapping",
    "MutableSequence",
    "Sequence",
    "Set",
    "Tuple",
    "defaultdict",
    "dict",
    "frozenset",
    "list",
    "set",
    "tuple",
}
_STRING_TYPE_SUFFIXES = (
    "Enum",
    "Id",
    "Kind",
    "Mode",
    "Name",
    "Source",
    "Status",
    "String",
    "Type",
    "UUID",
    "Uuid",
)
_INTERNAL_GROUP_NAMES = {
    "accountdata",
    "accountdatafields",
    "accountrunfields",
    "accountrunstatusfields",
    "data",
    "datafields",
    "internal",
    "runstatus",
    "runstatusfields",
    "runtime",
    "runtimestate",
}
_INTERNAL_FIELD_NAMES = {
    "last_result",
    "last_status",
    "model_config",
    "model_fields_set",
    "proxy_status",
    "supported_modes",
    "tags",
}
_SENSITIVE_SUBSTRINGS = (
    "authorization",
    "cookie",
    "credential",
    "password",
    "passwd",
    "pwd",
    "secret",
    "token",
    "凭据",
    "密码",
    "密钥",
    "令牌",
)
_SENSITIVE_COMPACT = (
    "accesskey",
    "apikey",
    "cdk",
    "clientsecret",
    "privatekey",
    "serverchankey",
)
_NON_SECRET_KEY_NAMES = {
    "CacheKey",
    "HotKey",
    "Key",
    "PlanKey",
    "ShortcutKey",
    "SortKey",
    "cache_key",
    "key",
    "plan_key",
    "sort_key",
}

_I18N_FILENAMES = ("zh-CN.json", "zh_CN.json")
_I18N_MAX_BYTES = 2 * 1024 * 1024
_I18N_MAX_ENTRIES = 20000
_I18N_MAX_KEY_LENGTH = 300
_I18N_MAX_VALUE_LENGTH = 2000


class _TypeInfo:
    __slots__ = (
        "description",
        "excluded",
        "has_default",
        "is_path",
        "kind",
        "label",
        "options",
        "secret",
        "widget",
    )

    def __init__(self):
        self.kind = ""
        self.options = []
        self.secret = False
        self.excluded = False
        self.is_path = False
        self.description = ""
        self.label = ""
        self.has_default = False
        self.widget = ""


class _FieldCollector:
    def __init__(self, decl, module_root, mas_root, api):
        self.api = api
        self.decl = decl if isinstance(decl, dict) else {}
        self.module_root = Path(module_root) if module_root else None
        self.mas_root = Path(mas_root) if mas_root else None
        self.module_id = self.module_root.name if self.module_root else ""
        self.i18n = self._load_i18n()
        self.module_classes = {}
        self.module_all_classes = {}
        self.framework_classes = {}
        self.framework_all_classes = {}
        self.framework_nested = {}
        self.framework_ids = set()
        self.aliases = {}

    def _load_i18n(self):
        """Load the optional flat Simplified Chinese catalogue shipped by a plugin.

        The file is never imported or evaluated. Invalid entries and malformed
        files are ignored so an optional translation cannot break schema
        collection for an otherwise valid plugin.
        """
        if self.module_root is None or not self.module_root.is_dir():
            return {}
        i18n_root = self.module_root / "i18n"
        if not i18n_root.is_dir():
            return {}
        for filename in _I18N_FILENAMES:
            path = i18n_root / filename
            try:
                if not path.is_file() or path.stat().st_size > _I18N_MAX_BYTES:
                    continue
                data = json.loads(path.read_text("utf-8"))
            except (OSError, UnicodeError, ValueError, RecursionError):
                continue
            if not isinstance(data, dict) or len(data) > _I18N_MAX_ENTRIES:
                continue
            entries = {}
            for key, value in data.items():
                if (
                    isinstance(key, str)
                    and isinstance(value, str)
                    and 0 < len(key) <= _I18N_MAX_KEY_LENGTH
                    and 0 < len(value) <= _I18N_MAX_VALUE_LENGTH
                ):
                    entries[key] = value
            if entries:
                return entries
        return {}

    def _i18n_prefixes(self, section, group_name, field_name=None):
        if not self.module_id:
            return []
        scopes = {
            "script": ("script",),
            "account": ("user", "account"),
            "plan": ("plan",),
        }.get(section, ())
        prefixes = []
        for scope in scopes:
            prefix = f"plugins.{self.module_id}.{scope}.config.{group_name}"
            if field_name:
                prefix += "." + field_name
            prefixes.append(prefix)
        prefix = f"plugins.{self.module_id}.config.{group_name}"
        if field_name:
            prefix += "." + field_name
        prefixes.append(prefix)
        return prefixes

    def _i18n_label(self, section, group_name, field_name, suffix):
        for prefix in self._i18n_prefixes(section, group_name, field_name):
            value = self.i18n.get(prefix + suffix)
            if isinstance(value, str):
                return value
        return ""

    def _i18n_group_label(self, section, group_name):
        for prefix in self._i18n_prefixes(section, group_name):
            value = self.i18n.get(prefix + ".label")
            if isinstance(value, str):
                return value
        return ""

    def _i18n_option_label(self, section, group_name, field_name, value):
        for prefix in self._i18n_prefixes(section, group_name, field_name):
            for suffix in (".options.", ".valueLabels."):
                label = self.i18n.get(prefix + suffix + value)
                if isinstance(label, str):
                    return label
        return ""

    def collect(self):
        if self.module_root is None or not self.module_root.is_dir():
            return []
        trees = self.api.parse_module_trees(self.module_root)
        classes = self.decl.get("classes")
        if not isinstance(classes, dict) or not classes:
            classes = self.api.top_classes(trees)
        self.module_classes = classes
        self.module_all_classes = self._all_classes(trees)
        framework_aliases = self._load_framework()
        module_aliases = self._load_aliases(trees)
        self.aliases = {}
        self.aliases.update(framework_aliases)
        self.aliases.update(module_aliases)

        result = []
        seen = set()
        sections = (
            ("script", self.decl.get("script_type_class")),
            ("account", self.decl.get("user_type_class")),
            ("plan", self.decl.get("plan_type_class")),
        )
        for section, class_name in sections:
            if not class_name:
                continue
            root_cls = self._find_single(class_name, self.module_classes)
            if root_cls is None:
                continue
            for group_name, group_cls in self._root_groups(root_cls):
                local_classes = {
                    item.name: item
                    for item in group_cls.body
                    if isinstance(item, ast.ClassDef)
                }
                for field_name, (annotation, value) in self._group_fields(group_cls).items():
                    field = self._build_field(
                        section,
                        group_name,
                        field_name,
                        annotation,
                        value,
                        local_classes,
                    )
                    if field is None:
                        continue
                    key = (section, group_name, field_name)
                    if key in seen:
                        continue
                    seen.add(key)
                    result.append(field)
        return result

    def _all_classes(self, trees):
        mapping = {}
        for _, tree in trees:
            for node in ast.walk(tree):
                if isinstance(node, ast.ClassDef):
                    mapping.setdefault(node.name, []).append(node)
        return mapping

    def _load_aliases(self, trees):
        aliases = {}
        type_alias = getattr(ast, "TypeAlias", None)
        for _, tree in trees:
            for node in tree.body:
                if isinstance(node, ast.Assign):
                    for target in node.targets:
                        if isinstance(target, ast.Name):
                            aliases[target.id] = node.value
                elif isinstance(node, ast.AnnAssign):
                    if isinstance(node.target, ast.Name) and node.value is not None:
                        aliases[node.target.id] = node.value
                elif type_alias is not None and isinstance(node, type_alias):
                    name = self.api.node_name(getattr(node, "name", None))
                    value = getattr(node, "value", None)
                    if name and value is not None:
                        aliases[name] = value
        return aliases

    def _load_framework(self):
        if self.mas_root is None:
            return {}
        config_root = self.mas_root / "app" / "models" / "config"
        if not config_root.is_dir():
            return {}
        wanted = {"plugin_script.py", "plan.py", "shared.py"}
        trees = [
            (path, tree)
            for path, tree in self.api.parse_module_trees(config_root)
            if path.name in wanted
        ]
        if not trees:
            return {}
        self.framework_classes = self.api.top_classes(trees)
        self.framework_all_classes = self._all_classes(trees)
        for matches in self.framework_all_classes.values():
            for node in matches:
                self.framework_ids.add(id(node))
        for _, tree in trees:
            for node in tree.body:
                if not isinstance(node, ast.ClassDef):
                    continue
                for inner in node.body:
                    if isinstance(inner, ast.ClassDef):
                        self.framework_nested[f"{node.name}.{inner.name}"] = inner
        return self._load_aliases(trees)

    def _find_single(self, name, classes):
        if not isinstance(name, str) or not isinstance(classes, dict):
            return None
        try:
            return self.api.find_class(name, classes)
        except ValueError:
            return None

    def _valid_name(self, value):
        return isinstance(value, str) and bool(self.api.FIELD_NAME.fullmatch(value))

    def _root_groups(self, root_cls):
        groups = {}
        root_fields = self.api.class_fields(root_cls, self.module_classes)
        nested = dict(self.api.nested_groups(root_cls))
        for group_name, (annotation, value) in root_fields.items():
            if group_name in groups:
                continue
            if not self._valid_name(group_name) or group_name.startswith("_"):
                continue
            group_cls = nested.get(group_name)
            if group_cls is None:
                group_cls = self._resolve_group_class(annotation, root_cls)
            if group_cls is None:
                continue
            if self._group_allowed(group_name, group_cls, annotation, value):
                groups[group_name] = group_cls
        for group_name, group_cls in nested.items():
            if group_name in groups:
                continue
            annotation, value = root_fields.get(group_name, (None, None))
            if self._group_allowed(group_name, group_cls, annotation, value):
                groups[group_name] = group_cls
        return list(groups.items())

    def _group_allowed(self, group_name, group_cls, annotation, value):
        if not self._valid_name(group_name) or group_name.startswith("_"):
            return False
        lower = group_name.lower()
        if lower in _INTERNAL_GROUP_NAMES or lower.endswith("datafields") or lower.endswith("statusfields"):
            return False
        if self._class_is_internal_data(group_cls) or self._class_is_enum(group_cls):
            return False
        info = self._analyze_type(annotation) if annotation is not None else _TypeInfo()
        self._apply_meta(value, info, set())
        if info.excluded:
            return False
        return bool(self._group_fields(group_cls))

    def _class_is_internal_data(self, cls_node, seen=None):
        seen = set() if seen is None else set(seen)
        if id(cls_node) in seen:
            return False
        seen.add(id(cls_node))
        name = cls_node.name.lower()
        if name in _INTERNAL_GROUP_NAMES or name.endswith("datafields") or name.endswith("statusfields"):
            return True
        for base in cls_node.bases:
            base_name = self.api.node_name(base).lower()
            if base_name in _INTERNAL_GROUP_NAMES or base_name.endswith("datafields") or base_name.endswith("statusfields"):
                return True
            base_cls = self._resolve_base_class(base)
            if base_cls is not None and self._class_is_internal_data(base_cls, seen):
                return True
        return False

    def _resolve_base_class(self, base):
        if isinstance(base, ast.Attribute):
            dotted = self.api.dotted(base)
            found = self._framework_nested_lookup(dotted)
            if found is not None:
                return found
        name = self.api.node_name(base)
        if not name:
            return None
        return (
            self._find_single(name, self.module_classes)
            or self._find_single(name, self.framework_classes)
        )

    def _framework_nested_lookup(self, dotted):
        if dotted in self.framework_nested:
            return self.framework_nested[dotted]
        for key, node in self.framework_nested.items():
            if dotted.endswith("." + key):
                return node
        return None

    def _resolve_group_class(self, annotation, root_cls):
        core = self._unwrap_group_type(annotation)
        if isinstance(core, ast.Name):
            nested = self.api.nested_class(root_cls, core.id)
            if nested is not None:
                return nested
            found = self._find_single(core.id, self.module_classes)
            if found is not None:
                return found
            return self._find_single(core.id, self.framework_classes)
        if isinstance(core, ast.Attribute):
            dotted = self.api.dotted(core)
            found = self._framework_nested_lookup(dotted)
            if found is not None:
                return found
            return self._find_single(self.api.node_name(core), self.module_classes)
        return None

    def _unwrap_group_type(self, node, seen=None):
        seen = set() if seen is None else set(seen)
        while node is not None:
            if isinstance(node, ast.Name) and node.id in self.aliases:
                if node.id in seen:
                    return None
                seen.add(node.id)
                node = self.aliases[node.id]
                continue
            if isinstance(node, ast.Constant) and isinstance(node.value, str):
                parsed = self._parse_type_text(node.value)
                if parsed is None:
                    return None
                node = parsed
                continue
            if isinstance(node, ast.Subscript):
                base = self.api.node_name(node.value)
                args = self._subscript_args(node)
                if base in {"Annotated", "Final", "Optional", "Required", "NotRequired"} and args:
                    node = args[0]
                    continue
                if base == "Union":
                    choices = [arg for arg in args if not self._is_none_node(arg)]
                    if len(choices) == 1:
                        node = choices[0]
                        continue
                return node
            if isinstance(node, ast.BinOp) and isinstance(node.op, ast.BitOr):
                choices = [
                    arg
                    for arg in (self._unwrap_group_type(node.left, seen), self._unwrap_group_type(node.right, seen))
                    if arg is not None and not self._is_none_node(arg)
                ]
                return choices[0] if len(choices) == 1 else node
            return node
        return None

    def _subscript_args(self, node):
        if isinstance(node.slice, ast.Tuple):
            return list(node.slice.elts)
        return [node.slice]

    def _is_none_node(self, node):
        if isinstance(node, ast.Constant):
            return node.value is None
        return isinstance(node, ast.Name) and node.id in {"None", "NoneType"}

    def _group_fields(self, group_cls):
        fields = {}
        fields.update(self._external_base_fields(group_cls))
        if id(group_cls) in self.framework_ids:
            fields.update(self.api.class_fields(group_cls, self.framework_classes))
        fields.update(self.api.class_fields(group_cls, self.module_classes))
        return fields

    def _external_base_fields(self, cls_node, seen=None):
        seen = set() if seen is None else set(seen)
        if id(cls_node) in seen:
            return {}
        seen.add(id(cls_node))
        fields = {}
        for base in cls_node.bases:
            if isinstance(base, ast.Attribute):
                external = self._framework_nested_lookup(self.api.dotted(base))
                if external is not None and id(external) not in seen:
                    fields.update(self._external_base_fields(external, seen))
                    fields.update(self.api.class_fields(external, self.framework_classes))
            elif isinstance(base, ast.Name):
                module_base = self._find_single(base.id, self.module_classes)
                if module_base is not None and id(module_base) not in seen:
                    fields.update(self._external_base_fields(module_base, seen))
            elif isinstance(base, ast.Subscript):
                module_base = self._find_single(self.api.node_name(base.value), self.module_classes)
                if module_base is not None and id(module_base) not in seen:
                    fields.update(self._external_base_fields(module_base, seen))
        return fields

    def _build_field(self, section, group_name, field_name, annotation, value, local_classes):
        if not self._valid_name(field_name) or field_name.startswith("_"):
            return None
        lower_name = field_name.lower()
        if lower_name in _INTERNAL_FIELD_NAMES or lower_name.startswith("model_"):
            return None
        if annotation is None:
            return None

        info = self._analyze_type(annotation, local_classes)
        self._apply_meta(value, info, set())
        if info.excluded:
            return None
        if info.is_path or self._annotation_mentions(annotation, "path_policy"):
            info.is_path = True
            self.api.path_policy_kind(annotation, self.aliases)
        if self._is_sensitive_name(field_name):
            info.secret = True

        required = self._is_required(annotation, value, info)
        kind = self._final_kind(info)
        if kind is None:
            return None
        options = self._clean_options(info.options) if kind == "enum" else []
        field = {
            "section": section,
            "group": group_name,
            "field": field_name,
            "kind": kind,
        }
        label = self._clean_text(info.label, 80)
        description = self._clean_text(info.description, 240)
        localized_label = self._clean_i18n_text(
            self._i18n_label(section, group_name, field_name, ".label"), 80
        )
        localized_description = self._clean_i18n_text(
            self._i18n_label(section, group_name, field_name, ".tip"), 240
        )
        localized_group = self._clean_i18n_text(
            self._i18n_group_label(section, group_name), 80
        )
        if label:
            field["label"] = label
        if description:
            field["description"] = description
        if localized_label:
            field["label_i18n"] = {"zh-CN": localized_label}
        if localized_description:
            field["description_i18n"] = {"zh-CN": localized_description}
        if localized_group:
            field["group_label_i18n"] = {"zh-CN": localized_group}
        if options:
            field["options"] = options
            option_labels = {}
            for option in options:
                localized_option = self._clean_i18n_text(
                    self._i18n_option_label(section, group_name, field_name, option), 120
                )
                if localized_option:
                    option_labels[option] = localized_option
            if option_labels:
                field["option_labels"] = {"zh-CN": option_labels}
        if required:
            field["required"] = True
        if kind == "secret" or info.secret:
            field["secret"] = True
        return field

    def _is_required(self, annotation, value, info):
        if info.has_default:
            return False
        if value is None:
            return True
        if isinstance(value, ast.Constant) and value.value is Ellipsis:
            return True
        if isinstance(value, ast.Call):
            name = self.api.node_name(value.func)
            if name == "Field":
                return not self._field_call_has_default(value)
            return False
        return False

    def _field_call_has_default(self, call):
        keys = {keyword.arg for keyword in call.keywords if keyword.arg}
        if "default" in keys or "default_factory" in keys:
            return True
        if call.args:
            if len(call.args) == 1:
                first = call.args[0]
                if isinstance(first, ast.Constant) and first.value is Ellipsis:
                    return False
            return True
        return False

    def _final_kind(self, info):
        if info.secret:
            return "secret"
        if info.is_path:
            return "path"
        kind = info.kind or "string"
        widget = info.widget.lower()
        if widget in {"switch", "toggle", "checkbox"}:
            kind = "bool"
        elif widget in {"number", "slider", "spinbox"}:
            kind = "int" if kind == "int" else "number"
        elif widget in {"combobox", "radio", "select"}:
            kind = "enum" if info.options else "string"
        elif widget == "password":
            return "secret"
        if info.options and kind in {"", "enum", "json", "string"}:
            kind = "enum"
        if kind == "enum" and not self._clean_options(info.options):
            kind = "string"
        if kind not in {"bool", "enum", "int", "json", "number", "path", "secret", "string"}:
            kind = "json"
        return kind

    def _analyze_type(self, node, local_classes=None, seen=None):
        info = _TypeInfo()
        if node is None:
            return info
        seen = set() if seen is None else set(seen)
        if isinstance(node, ast.Name) and node.id in self.aliases:
            marker = ("alias", node.id)
            if marker in seen:
                return info
            return self._analyze_type(
                self.aliases[node.id],
                local_classes,
                seen | {marker},
            )
        if id(node) in seen:
            return info
        seen = seen | {id(node)}

        if isinstance(node, ast.Constant):
            if isinstance(node.value, str):
                parsed = self._parse_type_text(node.value)
                if parsed is not None:
                    return self._analyze_type(parsed, local_classes, seen)
            return info

        if isinstance(node, ast.BinOp) and isinstance(node.op, ast.BitOr):
            return self._merge_infos(
                [
                    self._analyze_type(node.left, local_classes, seen),
                    self._analyze_type(node.right, local_classes, seen),
                ]
            )

        if isinstance(node, ast.Subscript):
            base = self.api.node_name(node.value)
            args = self._subscript_args(node)
            if base == "Annotated" and args:
                info = self._analyze_type(args[0], local_classes, seen)
                for metadata in args[1:]:
                    self._apply_meta(metadata, info, set())
                return info
            if base == "Optional" and args:
                return self._analyze_type(args[0], local_classes, seen)
            if base == "Union":
                return self._merge_infos(
                    [self._analyze_type(arg, local_classes, seen) for arg in args]
                )
            if base == "Literal":
                return self._literal_info(args)
            if base in _EXCLUDED_WRAPPERS or base in {"Callable", "ClassVar"}:
                info.excluded = True
                return info
            if base in {"Final", "NotRequired", "ReadOnly", "Required"} and args:
                return self._analyze_type(args[0], local_classes, seen)
            if base in _CONTAINER_BASES:
                info.kind = "json"
                return info
            if base in {"Type", "type"}:
                info.kind = "string"
                return info
            if base.endswith("String"):
                info.kind = "string"
            elif base.endswith("Path"):
                info.is_path = True
            else:
                info.kind = "json"
            return info

        if isinstance(node, ast.Attribute):
            return self._analyze_name(node.attr, local_classes, seen)
        if isinstance(node, ast.Name):
            return self._analyze_name(node.id, local_classes, seen)
        if isinstance(node, ast.Call):
            name = self.api.node_name(node.func)
            if name in _EXCLUDED_WRAPPERS or name in {"Callable", "ClassVar"}:
                info.excluded = True
            elif name in {"SecretStr", "SecretBytes"}:
                info.secret = True
            elif name in {"constr", "EmailStr", "AnyUrl", "StrictStr"}:
                info.kind = "string"
            elif name in {"conint", "StrictInt"}:
                info.kind = "int"
            elif name in {"confloat", "Decimal", "FiniteFloat", "PositiveFloat", "StrictFloat"}:
                info.kind = "number"
            elif name in {"StrictBool"}:
                info.kind = "bool"
            elif name in {"conlist", "list", "dict"}:
                info.kind = "json"
            else:
                info.kind = "json"
            return info
        return info

    def _analyze_name(self, name, local_classes, seen):
        info = _TypeInfo()
        if name in _EXCLUDED_WRAPPERS or name in {"Callable", "ClassVar"}:
            info.excluded = True
            return info
        if name in _SECRET_TYPES:
            info.secret = True
            return info
        if name in {"None", "NoneType"}:
            return info
        if name == "bool":
            info.kind = "bool"
            return info
        if name == "int":
            info.kind = "int"
            return info
        if name in {"float", "Decimal"}:
            info.kind = "number"
            return info
        if name in {"str", "bytes", "date", "datetime", "time", "timedelta", "UUID"}:
            info.kind = "string"
            return info
        if name in _PATH_TYPES or (name.endswith("Path") and name not in {"PathPolicy"}):
            info.is_path = True
            return info
        if name in {"Any", "object"} or name in _CONTAINER_BASES:
            info.kind = "json"
            return info
        cls_node = self._lookup_class(name, local_classes)
        if cls_node is not None:
            if self._class_is_enum(cls_node):
                return self._enum_info(cls_node)
            info.kind = "json"
            return info
        if name.endswith("String"):
            info.kind = "string"
        elif name.endswith(_STRING_TYPE_SUFFIXES):
            info.kind = "string"
        else:
            info.kind = "json"
        return info

    def _lookup_class(self, name, local_classes=None):
        if local_classes and name in local_classes:
            return local_classes[name]
        for classes in (self.module_all_classes, self.framework_all_classes):
            matches = classes.get(name) or []
            if len(matches) == 1:
                return matches[0]
            if len(matches) > 1:
                enum_matches = [node for node in matches if self._class_is_enum(node)]
                if len(enum_matches) == 1:
                    return enum_matches[0]
                return matches[0]
        return None

    def _class_is_enum(self, cls_node, seen=None):
        seen = set() if seen is None else set(seen)
        if id(cls_node) in seen:
            return False
        seen.add(id(cls_node))
        for base in cls_node.bases:
            if self.api.node_name(base) in _ENUM_BASES:
                return True
            base_cls = None
            if isinstance(base, ast.Attribute):
                base_cls = self._framework_nested_lookup(self.api.dotted(base))
            else:
                base_name = self.api.node_name(base)
                base_cls = self._find_single(base_name, self.module_classes) or self._find_single(
                    base_name, self.framework_classes
                )
            if base_cls is not None and self._class_is_enum(base_cls, seen):
                return True
        return False

    def _enum_info(self, cls_node):
        info = _TypeInfo()
        values = []
        for name, (_, value) in self.api.direct_fields(cls_node).items():
            if name.startswith("_") or value is None:
                continue
            resolved = self._literal_value(value)
            if resolved is not _UNRESOLVED and resolved is not None:
                values.append(resolved)
        if not values:
            return info
        if all(isinstance(value, bool) for value in values):
            info.kind = "bool"
        elif all(type(value) is int for value in values):
            info.kind = "int"
        elif all(type(value) in (int, float) for value in values):
            info.kind = "number"
        elif all(isinstance(value, str) for value in values):
            info.kind = "enum"
            info.options = [value for value in values if isinstance(value, str)]
        else:
            info.kind = "string"
        return info

    def _literal_info(self, nodes):
        info = _TypeInfo()
        values = []
        resolved_all = True
        for node in nodes:
            value = self._literal_value(node)
            if value is _UNRESOLVED:
                resolved_all = False
                continue
            if value is not None:
                values.append(value)
        if not values or not resolved_all:
            info.kind = "string"
            return info
        if all(isinstance(value, bool) for value in values):
            info.kind = "bool"
        elif all(type(value) is int for value in values):
            info.kind = "int"
        elif all(type(value) in (int, float) for value in values):
            info.kind = "number"
        elif all(isinstance(value, str) for value in values):
            info.kind = "enum"
            info.options = list(values)
        else:
            info.kind = "string"
        return info

    def _literal_value(self, node):
        if isinstance(node, ast.Constant):
            if isinstance(node.value, (bool, float, int, str)):
                return node.value
            return _UNRESOLVED
        if isinstance(node, ast.UnaryOp) and isinstance(node.op, (ast.USub, ast.UAdd)):
            operand = self._literal_value(node.operand)
            if isinstance(operand, (int, float)) and not isinstance(operand, bool):
                return -operand if isinstance(node.op, ast.USub) else operand
            return _UNRESOLVED
        return _UNRESOLVED

    def _merge_infos(self, infos):
        merged = _TypeInfo()
        kinds = []
        for info in infos:
            if info is None:
                continue
            if info.excluded:
                merged.excluded = True
            if info.secret:
                merged.secret = True
            if info.is_path:
                merged.is_path = True
            if not merged.description and info.description:
                merged.description = info.description
            if not merged.label and info.label:
                merged.label = info.label
            if not merged.widget and info.widget:
                merged.widget = info.widget
            merged.has_default = merged.has_default or info.has_default
            if info.options:
                merged.options.extend(info.options)
            if info.kind:
                kinds.append(info.kind)
        unique = set(kinds)
        if not unique:
            merged.kind = ""
        elif len(unique) == 1:
            merged.kind = kinds[0]
        elif unique <= {"int", "number"}:
            merged.kind = "number"
        elif unique <= {"enum", "path", "string"}:
            if "path" in unique:
                merged.kind = "path"
            elif merged.options or "enum" in unique:
                merged.kind = "enum"
            else:
                merged.kind = "string"
        elif unique <= {"enum", "secret", "string"}:
            merged.kind = "secret" if "secret" in unique else "string"
        else:
            merged.kind = "json"
        return merged

    def _apply_meta(self, node, info, seen):
        if node is None:
            return
        if isinstance(node, ast.Name) and node.id in self.aliases:
            if node.id in seen:
                return
            self._apply_meta(self.aliases[node.id], info, seen | {node.id})
            return
        if isinstance(node, ast.Subscript):
            name = self.api.node_name(node.value)
            if name in _EXCLUDED_WRAPPERS or name in {"Callable", "ClassVar"}:
                info.excluded = True
            elif name in _SECRET_TYPES:
                info.secret = True
            elif name in _PATH_TYPES:
                info.is_path = True
            return
        if isinstance(node, ast.Call):
            name = self.api.node_name(node.func)
            keywords = {keyword.arg: keyword.value for keyword in node.keywords if keyword.arg}
            if name in {"UiHintMarker", "ui"}:
                if "secret" in keywords and self._is_true(keywords["secret"]):
                    info.secret = True
                if "visibility" in keywords:
                    visibility = self._visibility_name(self._resolve_alias_value(keywords["visibility"]))
                    if visibility in {"DISABLE", "HIDE"}:
                        info.excluded = True
                    elif visibility == "MASKED":
                        info.secret = True
                if "options" in keywords:
                    values = self._sequence_values(keywords["options"])
                    if values is not None:
                        info.options.extend(value for value in values if isinstance(value, str))
                if "widget" in keywords:
                    widget = self.api.constant_str(keywords["widget"])
                    if widget:
                        info.widget = widget
            elif name in {"EncryptedMarker", "encrypted"}:
                info.secret = True
            elif name in {"PathPolicy", "path_policy"}:
                info.is_path = True
            elif name in {"collection", "trigger"}:
                info.excluded = True
            elif name in {"Field", "FieldInfo"}:
                self._apply_field_call(node, info)
            elif name in _EXCLUDED_WRAPPERS or name in {"Callable", "ClassVar"}:
                info.excluded = True
            elif name in _SECRET_TYPES:
                info.secret = True
            elif name in _PATH_TYPES:
                info.is_path = True
            return
        if isinstance(node, ast.Attribute):
            role = self._task_role(node)
            if role is not None and role != "INPUT":
                info.excluded = True
            visibility = self._visibility_name(node)
            if visibility in {"DISABLE", "HIDE"}:
                info.excluded = True
            elif visibility == "MASKED":
                info.secret = True
            return
        if isinstance(node, ast.Name):
            if node.id in _EXCLUDED_WRAPPERS or node.id in {"DISABLE", "HIDE"}:
                info.excluded = True
            elif node.id == "MASKED":
                info.secret = True
            elif node.id in _SECRET_TYPES:
                info.secret = True
            elif node.id in _PATH_TYPES:
                info.is_path = True

    def _apply_field_call(self, call, info):
        keywords = {keyword.arg: keyword.value for keyword in call.keywords if keyword.arg}
        if any(self._is_true(keywords[key]) for key in ("exclude", "frozen") if key in keywords):
            info.excluded = True
        if "default" in keywords or "default_factory" in keywords:
            info.has_default = True
        if "description" in keywords and not info.description:
            description = self.api.constant_str(keywords["description"])
            if description:
                info.description = description
        if "title" in keywords and not info.label:
            label = self.api.constant_str(keywords["title"])
            if label:
                info.label = label

    def _is_true(self, node):
        return isinstance(node, ast.Constant) and node.value is True

    def _visibility_name(self, node):
        if isinstance(node, ast.Attribute):
            if node.attr in {"DISABLE", "HIDE", "MASKED", "SHOW"}:
                return node.attr
        elif isinstance(node, ast.Name) and node.id in {"DISABLE", "HIDE", "MASKED", "SHOW"}:
            return node.id
        return ""

    def _task_role(self, node):
        if not isinstance(node, ast.Attribute):
            return None
        owner = self.api.node_name(node.value)
        if owner in {"TaskField", "_TaskField"} and node.attr in {
            "BINDING",
            "HOST",
            "INPUT",
            "LEGACY_RESULT",
            "PREPARED",
            "RESULT",
        }:
            return node.attr
        return None

    def _resolve_alias_value(self, node, seen=None):
        seen = set() if seen is None else set(seen)
        while isinstance(node, ast.Name) and node.id in self.aliases:
            if node.id in seen:
                return node
            seen.add(node.id)
            node = self.aliases[node.id]
        return node

    def _sequence_values(self, node, seen=None):
        node = self._resolve_alias_value(node, seen)
        if not isinstance(node, (ast.List, ast.Set, ast.Tuple)):
            return None
        values = []
        for item in node.elts:
            value = self._literal_value(item)
            if value is _UNRESOLVED:
                return None
            values.append(value)
        return values

    def _annotation_mentions(self, node, target, seen=None):
        seen = set() if seen is None else set(seen)
        if node is None:
            return False
        for child in ast.walk(node):
            if isinstance(child, ast.Call) and self.api.node_name(child.func) == target:
                return True
            if isinstance(child, (ast.Name, ast.Attribute)) and self.api.node_name(child) == target:
                return True
            if isinstance(child, ast.Name) and child.id in self.aliases and child.id not in seen:
                if self._annotation_mentions(self.aliases[child.id], target, seen | {child.id}):
                    return True
        return False

    def _parse_type_text(self, text):
        text = text.strip()
        if not text:
            return None
        try:
            return ast.parse(text, mode="eval").body
        except SyntaxError:
            return None

    def _is_sensitive_name(self, field_name):
        lower = field_name.lower()
        compact = lower.replace("_", "").replace("-", "")
        if any(token in lower for token in _SENSITIVE_SUBSTRINGS):
            return True
        if any(token in compact for token in _SENSITIVE_COMPACT):
            return True
        if lower.endswith("_key") and lower not in _NON_SECRET_KEY_NAMES:
            return True
        if (
            field_name.endswith("Key")
            and len(field_name) > 3
            and field_name not in _NON_SECRET_KEY_NAMES
        ):
            return True
        return False

    def _clean_options(self, values):
        result = []
        seen = set()
        for value in values:
            if not isinstance(value, str):
                continue
            text = value.strip()
            if not text or len(text) > 120 or text in seen:
                continue
            seen.add(text)
            result.append(text)
            if len(result) >= 32:
                break
        return result

    def _clean_text(self, value, limit):
        if not isinstance(value, str):
            return ""
        text = " ".join(value.split())
        return text[:limit]

    def _clean_i18n_text(self, value, limit):
        if not isinstance(value, str):
            return ""
        text = " ".join(value.split())
        if not text or len(text) > limit:
            return ""
        return text


def collect_editor_fields(decl, module_root, mas_root):
    """Return a JSON-safe field list consumable by ``MasEditorSchema.ParseFields``."""
    from package_runtime import (
        FIELD_NAME,
        _class_fields,
        _constant_str,
        _direct_fields,
        _dotted,
        _find_class,
        _nested_class,
        _nested_groups,
        _node_name,
        _parse_module_trees,
        _path_policy_kind,
        _top_classes,
    )

    api = SimpleNamespace(
        FIELD_NAME=FIELD_NAME,
        class_fields=_class_fields,
        constant_str=_constant_str,
        direct_fields=_direct_fields,
        dotted=_dotted,
        find_class=_find_class,
        nested_class=_nested_class,
        nested_groups=_nested_groups,
        node_name=_node_name,
        parse_module_trees=_parse_module_trees,
        path_policy_kind=_path_policy_kind,
        top_classes=_top_classes,
    )
    return _FieldCollector(decl, module_root, mas_root, api).collect()
