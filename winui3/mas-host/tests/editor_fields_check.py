import ast
import json
import re
import sys
import tempfile
from pathlib import Path


HOST_ROOT = Path(__file__).resolve().parents[1]
if str(HOST_ROOT) not in sys.path:
    sys.path.insert(0, str(HOST_ROOT))

from editor_fields import collect_editor_fields
from package_runtime import _parse_declaration


FRAMEWORK_PLUGIN_SCRIPT = """
from enum import StrEnum
from typing import Annotated
from uuid import UUID

from pydantic import Field

from app.config import Virtual, ref, select
from app.config.task_fields import _TaskField


class UserConfigMode(StrEnum):
    SCRIPT = "shared"
    USER = "independent"
    DIRECT = "native"


class UserEntry:
    class Info:
        name: Annotated[str, _TaskField.INPUT] = Field(default="默认账号")
        enabled: Annotated[bool, _TaskField.INPUT] = Field(default=True)
        config_path: Virtual[str] = None
        mode: Annotated[UserConfigMode, select(), _TaskField.INPUT] = Field(
            default=UserConfigMode.SCRIPT
        )
        plan_id: Annotated[
            UUID | str, select(), ref("PlanConfig", default="-")
        ] = Field(default="-")
        proxy_status: Annotated[str, _TaskField.RESULT] = Field(default="")
        supported_modes: Virtual[list[str]] = None
"""


FRAMEWORK_PLAN = """
from pydantic import Field


class PlanEntry:
    class Info:
        name: str = Field(default="新计划")
"""


MODULE_CONFIG = """
from typing import Annotated, Literal

from pydantic import Field

from app.config import (
    ConfigCollection,
    ConfigGroup,
    UiVisibility,
    Virtual,
    collection,
    encrypted,
    legacy,
    path_policy,
    trigger,
    ui,
)
from app.config.task_fields import _TaskField
from app.config.types import FolderPath
from app.models.config.plan import PlanEntry
from app.models.config.plugin_script import UserConfigMode, UserEntry


JsonDictString = str


class OkwwPlanKey:
    value: str = ""


class SharedTaskFields(ConfigGroup):
    SharedFlag: bool = Field(default=True, description="共享开关")


class ScriptConfig:
    class InfoFields(ConfigGroup):
        Name: str = Field(default="新脚本", title="脚本标题", description="脚本名称")
        RootPath: Annotated[FolderPath, path_policy(kind="folder")] = Field(
            default=None, description="脚本根目录"
        )
        EntryPath: Annotated[str, path_policy(kind="file")] = Field(
            default=None, description="入口文件"
        )

    Info: InfoFields = Field(default_factory=InfoFields)

    class RunFields(ConfigGroup):
        Enabled: bool = Field(default=True, description="是否启用")
        Retries: int = Field(default=3, description="重试次数")
        Timeout: float = Field(default=1.5, description="超时秒数")
        Channel: Literal["stable", "beta"] = Field(default="stable", description="更新通道")
        Mode: Annotated[str, ui(options=["fast", "safe", "fast"])] = Field(
            default="fast", description="运行模式"
        )
        Queue: JsonDictString = Field(default="{}", description="队列 JSON 字符串")
        Extra: dict[str, str] = Field(default_factory=dict, description="附加配置")
        OptionalLimit: int | None = None
        MaybeRoot: Annotated[FolderPath | None, path_policy(kind="folder")] = None
        EnabledByCondition: Annotated[bool, ui(visibility=lambda entry: True)] = Field(
            default=True
        )
        RequiredFlag: bool
        RequiredWithField: str = Field(description="必填说明")
        DefaultedField: str = Field(default="ok")
        HiddenField: Annotated[str, ui(visibility=UiVisibility.HIDE)] = Field(
            default="hidden-default"
        )
        DisabledField: Annotated[str, ui(visibility=UiVisibility.DISABLE)] = Field(
            default="disabled-default"
        )
        ResultField: Annotated[str, _TaskField.RESULT] = Field(default="result-default")
        VirtualField: Virtual[str] = None
        TriggerField: Annotated[str, trigger(timeout=5)] = None
        ApiToken: Annotated[str, encrypted()] = Field(default="SECRET-DEFAULT-ONE")
        MarkedSecret: Annotated[str, ui(secret=True)] = Field(
            default="SECRET-DEFAULT-TWO"
        )
        ApiKey: str = Field(default="SECRET-DEFAULT-THREE")

    Run: RunFields = Field(default_factory=RunFields)
    Shared: SharedTaskFields = Field(default_factory=SharedTaskFields)
    users: ConfigCollection["AccountConfig"] = collection("AccountConfig")


class AccountConfig:
    class InfoFields(UserEntry.Info):
        name: Annotated[str, legacy(group="Info", name="Name")] = Field(
            default="新账号", description="账号名称"
        )
        notes: Annotated[str, ui(widget="textarea")] = Field(
            default="无", description="备注"
        )
        password: Annotated[str, encrypted()] = Field(
            default="SECRET-DEFAULT-FOUR", description="账号密码"
        )
        enabled: bool = Field(default=True)

    info: InfoFields = Field(default_factory=InfoFields)

    class DataFields(ConfigGroup):
        last_result: str = Field(default="")

    Data: DataFields = Field(default_factory=DataFields)

    class NotifyFields(ConfigGroup):
        server_chan_key: Annotated[str, ui(secret=True)] = Field(
            default="SECRET-DEFAULT-FIVE"
        )

    Notify: NotifyFields = Field(default_factory=NotifyFields)


class PlanConfig(PlanEntry):
    class InfoFields(ConfigGroup):
        Name: str = Field(default="新计划", description="计划名称")
        Mode: Literal["ALL", "Weekly", "Rotate"] = Field(
            default="ALL", description="计划模式"
        )
        RotateDays: Annotated[int, Field(ge=1, le=31)] = Field(
            default=7, description="轮换天数"
        )

    Info: InfoFields = Field(default_factory=InfoFields)

    class MondayFields(ConfigGroup):
        Key: OkwwPlanKey = Field(default_factory=dict, description="周一计划")

    Monday: MondayFields = Field(default_factory=MondayFields)
"""


MODULE_INIT = """
from .config import AccountConfig, PlanConfig, ScriptConfig


class FakePlugin(ScriptAdapterPlugin):
    script_type_key = "fake"
    decl = ScriptTypeDecl(
        script_type=ScriptConfig,
        user_type=AccountConfig,
        plan_type=PlanConfig,
    )
"""


def _read_fields(fields):
    return {
        (field["section"], field["group"], field["field"]): field
        for field in fields
    }


def _assert_parse_fields_shape(fields):
    sections = {"script", "account", "plan"}
    kinds = {"bool", "enum", "int", "json", "number", "path", "secret", "string"}
    name_pattern = re.compile(r"^[A-Za-z_][A-Za-z0-9_]{0,63}$")
    allowed_keys = {
        "section",
        "group",
        "field",
        "kind",
        "label",
        "description",
        "label_i18n",
        "description_i18n",
        "group_label_i18n",
        "option_labels",
        "options",
        "required",
        "secret",
    }
    encoded = json.dumps(fields, ensure_ascii=False)
    assert json.loads(encoded) == fields
    seen = set()
    for field in fields:
        assert set(field) <= allowed_keys, field
        assert field["section"] in sections
        assert name_pattern.fullmatch(field["group"])
        assert name_pattern.fullmatch(field["field"])
        assert field["kind"] in kinds
        key = (field["section"], field["group"], field["field"])
        assert key not in seen
        seen.add(key)
        assert "default" not in field
        assert isinstance(field.get("required", False), bool)
        assert isinstance(field.get("secret", False), bool)
        if "label" in field:
            assert isinstance(field["label"], str)
            assert 0 < len(field["label"]) <= 80
        if "description" in field:
            assert isinstance(field["description"], str)
            assert 0 < len(field["description"]) <= 240
        for key, limit in (
            ("label_i18n", 80),
            ("description_i18n", 240),
            ("group_label_i18n", 80),
        ):
            if key in field:
                localized = field[key]
                assert isinstance(localized, dict) and set(localized) == {"zh-CN"}, field
                assert isinstance(localized["zh-CN"], str)
                assert 0 < len(localized["zh-CN"]) <= limit
        if "options" in field:
            assert isinstance(field["options"], list)
            assert 0 < len(field["options"]) <= 32
            assert len(field["options"]) == len(set(field["options"]))
            assert all(isinstance(option, str) and 0 < len(option) <= 120 for option in field["options"])
            if "option_labels" in field:
                labels = field["option_labels"]
                assert isinstance(labels, dict) and set(labels) == {"zh-CN"}, field
                localized_options = labels["zh-CN"]
                assert isinstance(localized_options, dict) and localized_options, field
                assert set(localized_options) <= set(field["options"])
                assert all(
                    isinstance(label, str) and 0 < len(label) <= 120
                    for label in localized_options.values()
                )
        else:
            assert "option_labels" not in field
        if field["kind"] == "secret":
            assert field.get("secret") is True
        if field.get("secret") is True:
            assert "options" not in field
    return encoded


def run_checks():
    with tempfile.TemporaryDirectory(prefix="mas-editor-fields-") as temp:
        root = Path(temp)
        module_root = root / "plugin" / "src" / "fake_adapter"
        module_root.mkdir(parents=True)
        (module_root / "__init__.py").write_text(MODULE_INIT, "utf8")
        (module_root / "config.py").write_text(MODULE_CONFIG, "utf8")
        i18n_root = module_root / "i18n"
        i18n_root.mkdir()
        (i18n_root / "zh-CN.json").write_text(
            json.dumps(
                {
                    "plugins.fake_adapter.script.config.Run.label": "运行分组",
                    "plugins.fake_adapter.script.config.Run.Channel.label": "更新通道（中文）",
                    "plugins.fake_adapter.script.config.Run.Channel.tip": "选择更新通道。",
                    "plugins.fake_adapter.script.config.Run.Channel.options.stable": "稳定版",
                    "plugins.fake_adapter.script.config.Run.Channel.valueLabels.beta": "测试版",
                    "plugins.fake_adapter.user.config.info.notes.label": "本地化备注",
                    "plugins.fake_adapter.user.config.info.notes.tip": "账号备注说明。",
                    "plugins.fake_adapter.plan.config.Info.Mode.label": "计划模式（中文）",
                    "plugins.fake_adapter.script.config.Run.Enabled.label": 42,
                    "plugins.fake_adapter.script.config.Run.Retries.label": "长" * 81,
                    "plugins.fake_adapter.script.config.Run.Timeout.label": "   ",
                },
                ensure_ascii=False,
            ),
            "utf8",
        )

        mas_root = root / "mas"
        config_root = mas_root / "app" / "models" / "config"
        config_root.mkdir(parents=True)
        (config_root / "plugin_script.py").write_text(FRAMEWORK_PLUGIN_SCRIPT, "utf8")
        (config_root / "plan.py").write_text(FRAMEWORK_PLAN, "utf8")

        trees = [
            (path, ast.parse(path.read_text("utf8"), filename=str(path)))
            for path in sorted(module_root.rglob("*.py"))
        ]
        decl = _parse_declaration(trees)
        first = collect_editor_fields(decl, module_root, mas_root)
        second = collect_editor_fields(decl, module_root, mas_root)
        assert first == second

        fields = _read_fields(first)
        assert all(field["section"] in {"script", "account", "plan"} for field in first)
        assert ("script", "Info", "Name") in fields
        assert ("script", "Shared", "SharedFlag") in fields
        assert ("account", "info", "notes") in fields
        assert ("plan", "Info", "Mode") in fields
        assert not any(field["group"] == "users" for field in first)

        assert fields[("script", "Info", "Name")]["label"] == "脚本标题"
        assert fields[("script", "Info", "Name")]["description"] == "脚本名称"
        assert fields[("script", "Info", "RootPath")]["kind"] == "path"
        assert fields[("script", "Info", "EntryPath")]["kind"] == "path"
        assert fields[("script", "Run", "Enabled")]["kind"] == "bool"
        assert fields[("script", "Run", "Retries")]["kind"] == "int"
        assert fields[("script", "Run", "Timeout")]["kind"] == "number"
        assert fields[("script", "Run", "Channel")]["kind"] == "enum"
        assert fields[("script", "Run", "Channel")]["options"] == ["stable", "beta"]
        channel = fields[("script", "Run", "Channel")]
        assert channel["label_i18n"] == {"zh-CN": "更新通道（中文）"}
        assert channel["description_i18n"] == {"zh-CN": "选择更新通道。"}
        assert channel["group_label_i18n"] == {"zh-CN": "运行分组"}
        assert channel["option_labels"] == {"zh-CN": {"stable": "稳定版", "beta": "测试版"}}
        assert fields[("account", "info", "notes")]["label_i18n"] == {"zh-CN": "本地化备注"}
        assert fields[("account", "info", "notes")]["description_i18n"] == {"zh-CN": "账号备注说明。"}
        assert fields[("plan", "Info", "Mode")]["label_i18n"] == {"zh-CN": "计划模式（中文）"}
        assert "label_i18n" not in fields[("script", "Run", "Enabled")]
        assert "label_i18n" not in fields[("script", "Run", "Retries")]
        assert "label_i18n" not in fields[("script", "Run", "Timeout")]
        assert fields[("script", "Run", "Mode")]["kind"] == "enum"
        assert fields[("script", "Run", "Mode")]["options"] == ["fast", "safe"]
        assert fields[("script", "Run", "Queue")]["kind"] == "string"
        assert fields[("script", "Run", "Extra")]["kind"] == "json"
        assert fields[("script", "Run", "OptionalLimit")]["kind"] == "int"
        assert fields[("script", "Run", "MaybeRoot")]["kind"] == "path"
        assert fields[("script", "Run", "EnabledByCondition")]["kind"] == "bool"

        assert fields[("script", "Run", "RequiredFlag")].get("required") is True
        assert fields[("script", "Run", "RequiredWithField")].get("required") is True
        assert fields[("script", "Run", "DefaultedField")].get("required", False) is False
        assert fields[("script", "Run", "RequiredWithField")]["description"] == "必填说明"

        for absent in (
            ("script", "Run", "HiddenField"),
            ("script", "Run", "DisabledField"),
            ("script", "Run", "ResultField"),
            ("script", "Run", "VirtualField"),
            ("script", "Run", "TriggerField"),
            ("account", "Data", "last_result"),
        ):
            assert absent not in fields, absent

        for secret_key in (
            ("script", "Run", "ApiToken"),
            ("script", "Run", "MarkedSecret"),
            ("script", "Run", "ApiKey"),
            ("account", "info", "password"),
            ("account", "Notify", "server_chan_key"),
        ):
            assert fields[secret_key]["kind"] == "secret", secret_key
            assert fields[secret_key].get("secret") is True

        account_mode = fields[("account", "info", "mode")]
        assert account_mode["kind"] == "enum"
        assert account_mode["options"] == ["shared", "independent", "native"]
        assert ("account", "info", "config_path") not in fields
        assert ("account", "info", "proxy_status") not in fields
        assert ("account", "info", "supported_modes") not in fields
        assert fields[("account", "info", "plan_id")]["kind"] == "string"

        plan_mode = fields[("plan", "Info", "Mode")]
        assert plan_mode["kind"] == "enum"
        assert plan_mode["options"] == ["ALL", "Weekly", "Rotate"]
        plan_key = fields[("plan", "Monday", "Key")]
        assert plan_key["kind"] == "json"
        assert plan_key.get("secret", False) is False

        encoded = _assert_parse_fields_shape(first)
        for default_value in (
            "hidden-default",
            "disabled-default",
            "result-default",
            "SECRET-DEFAULT-ONE",
            "SECRET-DEFAULT-TWO",
            "SECRET-DEFAULT-THREE",
            "SECRET-DEFAULT-FOUR",
            "SECRET-DEFAULT-FIVE",
        ):
            assert default_value not in encoded, default_value

        no_framework = collect_editor_fields(decl, module_root, root / "missing-mas")
        assert any(item["section"] == "plan" for item in no_framework)
        assert any(item["section"] == "script" for item in no_framework)
        assert not any(
            item["field"] == "mode" for item in no_framework if item["section"] == "account"
        )

        (i18n_root / "zh-CN.json").write_text("[" * 1200 + "]" * 1200, "utf8")
        recursive_fields = _read_fields(collect_editor_fields(decl, module_root, mas_root))
        assert "label_i18n" not in recursive_fields[("script", "Run", "Channel")]


def main():
    run_checks()
    print("editor fields checks passed")


if __name__ == "__main__":
    main()
