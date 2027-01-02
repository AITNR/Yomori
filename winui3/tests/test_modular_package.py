# -*- coding: utf-8 -*-
"""P4.1 打包依赖门控的 Python 3.11 离线回归。"""

from __future__ import annotations

import contextlib
import io
import json
import sys
import tempfile
import types
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
TOOLS = ROOT / "winui3" / "tools"
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))

import package_release  # noqa: E402


TARGET_WIN_X64 = ".NETCoreApp,Version=v8.0/win-x64"
TARGET_FRAMEWORK = ".NETCoreApp,Version=v8.0"
TARGET_ARM64 = ".NETCoreApp,Version=v8.0/win-arm64"


def _deps(*, target: str, target_entries: dict | None = None) -> dict:
    return {
        "runtimeTarget": {"name": target, "signature": "offline"},
        "targets": target_entries or {
            target: {
                "Yomori/1.0.0": {
                    "dependencies": {"Yomori.Core": "1.0.0"},
                    "runtime": {"Yomori.dll": {}},
                },
                "Yomori.Core/1.0.0": {"runtime": {"Yomori.Core.dll": {}}},
                **{f"{Path(name).stem}/1.0.0": {"runtime": {name: {}}}
                   for name in package_release._WORKSPACE_LIBRARIES},
            }
        },
        "libraries": {},
    }


def _write_deps(app: Path, value: object) -> None:
    (app / "Yomori.deps.json").write_text(
        json.dumps(value, ensure_ascii=False), encoding="utf-8"
    )


def _touch(app: Path, relative: str, content: bytes = b"fixture") -> None:
    path = app / relative
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(content)


def _make_verify_app(root: Path, deps: object) -> Path:
    app = root / "app"
    app.mkdir(parents=True)
    required = (
        "Yomori.exe", "Yomori.TaskLogWorker.exe", "Yomori.dll", "Yomori.Core.dll",
        "Yomori.pri", "Yomori.runtimeconfig.json", "ycn_rdp.dll", "freerdp3.dll",
        "freerdp-client3.dll", "winpr3.dll", "z.dll", "cjson.dll", "libssl-3-x64.dll",
        "libcrypto-3-x64.dll", "legacy.dll", "avcodec-1.dll", "avutil-1.dll",
        "swscale-1.dll", "swresample-1.dll", "ycn_rdp.capabilities.json",
        "THIRD-PARTY-NOTICES.txt", "LICENSE.txt",
        *package_release._WORKSPACE_LIBRARIES, *package_release._WORKSPACE_IMAGES,
    )
    for name in required:
        _touch(app, name)
    _touch(app, "assets/icon.ico")
    _touch(app, "Views/MainPage.xbf")
    for name in package_release.GUI_REPLAY_FILES:
        _touch(app, f"gui/{name}")
    _write_deps(app, deps)
    return app


def _verify_without_wrapper(app: Path) -> None:
    original = sys.modules.get("package_rdp_wrapper")
    sys.modules["package_rdp_wrapper"] = types.SimpleNamespace(
        verify_package=lambda _directory: None
    )
    try:
        package_release._verify(app, require_dotnet_runtime=False, rust_agent_included=False)
    finally:
        if original is None:
            sys.modules.pop("package_rdp_wrapper", None)
        else:
            sys.modules["package_rdp_wrapper"] = original


def _verify_fails(app: Path) -> str:
    stderr = io.StringIO()
    try:
        with contextlib.redirect_stderr(stderr):
            _verify_without_wrapper(app)
    except SystemExit as exc:
        assert exc.code == 1, f"unexpected exit code: {exc.code!r}"
    else:
        raise AssertionError("expected package verification to fail")
    return stderr.getvalue()


def test_accepts_framework_and_win_x64_targets() -> None:
    assert package_release._deps_active_target(_deps(target=TARGET_WIN_X64))
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        for target in (TARGET_FRAMEWORK, TARGET_WIN_X64):
            app = _make_verify_app(root / target.replace("/", "-"), _deps(target=target))
            _verify_without_wrapper(app)


def test_rejects_missing_core_file_and_missing_core_runtime_record() -> None:
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        app = _make_verify_app(root / "missing-file", _deps(target=TARGET_WIN_X64))
        (app / "Yomori.Core.dll").unlink()
        assert "Yomori.Core.dll" in _verify_fails(app)

        app = _make_verify_app(
            root / "missing-record",
            _deps(
                target=TARGET_WIN_X64,
                target_entries={
                    TARGET_WIN_X64: {
                        "Yomori/1.0.0": {
                            "dependencies": {"Yomori.Core": "1.0.0"},
                            "runtime": {"Yomori.dll": {}},
                        },
                    }
                },
            ),
        )
        assert "Yomori.deps.json" in _verify_fails(app)


def test_rejects_empty_core_dll() -> None:
    with tempfile.TemporaryDirectory() as directory:
        app = _make_verify_app(Path(directory), _deps(target=TARGET_WIN_X64))
        (app / "Yomori.Core.dll").write_bytes(b"")
        assert "文件为空" in _verify_fails(app)


def test_rejects_core_without_main_project_dependency() -> None:
    with tempfile.TemporaryDirectory() as directory:
        app = _make_verify_app(
            Path(directory),
            _deps(
                target=TARGET_WIN_X64,
                target_entries={
                    TARGET_WIN_X64: {
                        "Yomori/1.0.0": {"runtime": {"Yomori.dll": {}}},
                        "Yomori.Core/1.0.0": {"runtime": {"Yomori.Core.dll": {}}},
                    }
                },
            ),
        )
        assert "主项目未依赖 Yomori.Core" in _verify_fails(app)


def test_rejects_arm64_target_and_resource_or_native_impostors() -> None:
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        app = _make_verify_app(
            root / "wrong-target",
            _deps(
                target=TARGET_WIN_X64,
                target_entries={
                    TARGET_WIN_X64: {
                        "Yomori/1.0.0": {
                            "dependencies": {"Yomori.Core": "1.0.0"},
                            "runtime": {"Yomori.dll": {}},
                        },
                    },
                    TARGET_ARM64: {
                        "Yomori.Core/1.0.0": {"runtime": {"Yomori.Core.dll": {}}},
                    },
                },
            ),
        )
        assert "Yomori.deps.json" in _verify_fails(app)

        app = _make_verify_app(
            root / "resource-impostor",
            _deps(
                target=TARGET_WIN_X64,
                target_entries={
                    TARGET_WIN_X64: {
                        "Yomori/1.0.0": {
                            "dependencies": {"Yomori.Core": "1.0.0"},
                            "runtime": {"Yomori.dll": {}},
                        },
                        "Yomori.Core/1.0.0": {
                            "resources": {"resources/en/Yomori.Core.dll": {}},
                            "native": {"runtimes/win-x64/native/Yomori.Core.dll": {}},
                        },
                    }
                },
            ),
        )
        assert "Yomori.deps.json" in _verify_fails(app)


def test_pruning_keeps_original_broad_guard_and_uses_current_target_for_core() -> None:
    with tempfile.TemporaryDirectory() as directory:
        app = Path(directory) / "app"
        app.mkdir()
        _write_deps(
            app,
            _deps(
                target=TARGET_WIN_X64,
                target_entries={
                    TARGET_WIN_X64: {
                        "Yomori.Core/1.0.0": {"runtime": {"Yomori.Core.dll": {}}},
                        "kept/1.0.0": {
                            "runtime": {"Microsoft.Windows.AI.kept.dll": {}},
                            "resources": {
                                "resources/fr/Microsoft.Windows.AI.resource.dll": {}
                            },
                        },
                    },
                    TARGET_ARM64: {
                        "arm/1.0.0": {"runtime": {"Microsoft.Windows.AI.arm.dll": {}}},
                    },
                },
            ),
        )
        _touch(app, "Yomori.Core.dll")
        _touch(app, "Microsoft.Windows.AI.kept.dll")
        _touch(app, "Microsoft.Windows.AI.resource.dll")
        _touch(app, "Microsoft.Windows.AI.arm.dll")

        files, directories = package_release._prune_unused(app)

        assert files == 0, (files, directories)
        assert directories == 0
        assert (app / "Microsoft.Windows.AI.kept.dll").exists()
        assert (app / "Microsoft.Windows.AI.resource.dll").exists()
        assert (app / "Microsoft.Windows.AI.arm.dll").exists()
        assert "microsoft.windows.ai.resource.dll" in package_release._deps_listed_names(app)
        assert package_release._deps_project_runtime_names(app, "Yomori.Core") == {
            "yomori.core.dll"
        }


def test_rejects_damaged_deps_manifest() -> None:
    with tempfile.TemporaryDirectory() as directory:
        app = _make_verify_app(Path(directory), _deps(target=TARGET_WIN_X64))
        (app / "Yomori.deps.json").write_text("{ damaged", encoding="utf-8")
        try:
            _verify_without_wrapper(app)
        except json.JSONDecodeError:
            pass
        else:
            raise AssertionError("damaged deps manifest was accepted")


def test_workspace_requires_backend_dir() -> None:
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        for mode in ([], ["--publish-dir", directory], ["--no-zip"]):
            stderr = io.StringIO()
            try:
                with contextlib.redirect_stderr(stderr):
                    package_release.main(["--build-dir", directory, "--assets", directory,
                                          "--agent-rust-dir", directory, "--out", str(root / "dist"),
                                          "--name", "fixture", *mode])
            except SystemExit as exc:
                assert exc.code == 2 and "--backend-dir" in stderr.getvalue().splitlines()[-1]
                assert not (root / "dist").exists()
            else:
                raise AssertionError("packaging accepted a missing backend directory argument")


def test_workspace_rejects_missing_and_empty_components() -> None:
    with tempfile.TemporaryDirectory() as directory:
        app = _make_verify_app(Path(directory), _deps(target=TARGET_WIN_X64))
        for name in (*package_release._WORKSPACE_LIBRARIES, *package_release._WORKSPACE_IMAGES):
            path = app / name
            path.unlink()
            assert name in _verify_fails(app)
            path.write_bytes(b"")
            assert name in _verify_fails(app)
            _touch(app, name)
        _verify_without_wrapper(app)


def test_workspace_requires_active_runtime_records() -> None:
    with tempfile.TemporaryDirectory() as directory:
        deps = _deps(target=TARGET_WIN_X64)
        app = _make_verify_app(Path(directory), deps)
        active = deps["targets"][TARGET_WIN_X64]
        for name in package_release._WORKSPACE_LIBRARIES:
            key = f"{Path(name).stem}/1.0.0"
            deps["targets"][TARGET_ARM64] = {key: active.pop(key)}
            _write_deps(app, deps)
            error = _verify_fails(app)
            assert "Yomori.deps.json" in error and name in error
            active.update(deps["targets"].pop(TARGET_ARM64))


def test_workspace_help_describes_default_launch() -> None:
    with tempfile.TemporaryDirectory() as directory:
        app = Path(directory)
        package_release._write_help(app, "2.0.0", "测试包", "2027-01-01")
        help_text = (app / "使用说明.txt").read_text(encoding="utf-8-sig")
        for phrase in ("双击 Yomori.exe 进入独立工作区", "离线时点击「启动独立后端」", "Yomori.exe --legacy-ui",
                       "原有计划可能自动运行", "不会自动启动后端或执行任务"):
            assert phrase in help_text
        for old in ("config.json", "会话通道", "通道管理", "Open-Workspace.cmd"):
            assert old not in help_text


def test_workspace_rejects_mixed_product_versions() -> None:
    current = "2.0.0-dev.local+aaaa"
    versions = dict.fromkeys(("Yomori.exe", "Yomori.dll", "Yomori.Core.dll", *package_release._WORKSPACE_LIBRARIES,
                              *package_release._WORKSPACE_IMAGES), current)
    assert {"server/Yomori.Host.exe", "client/Yomori.Control.exe", "Yomori.Client.dll", "Yomori.Contracts.dll",
            "Yomori.Transport.dll", "Yomori.Shared.Windows.dll"} <= versions.keys()
    package_release._check_workspace_versions(versions)
    for name in versions:
        for wrong in ("", "1.0.0", "2.0.0-dev.local+bbbb"):
            try:
                package_release._check_workspace_versions({**versions, name: wrong})
            except SystemExit:
                continue
            raise AssertionError(f"mixed version accepted for {name}")


def main() -> int:
    tests = (
        test_accepts_framework_and_win_x64_targets,
        test_rejects_missing_core_file_and_missing_core_runtime_record,
        test_rejects_empty_core_dll,
        test_rejects_core_without_main_project_dependency,
        test_rejects_arm64_target_and_resource_or_native_impostors,
        test_pruning_keeps_original_broad_guard_and_uses_current_target_for_core,
        test_rejects_damaged_deps_manifest,
        test_workspace_requires_backend_dir,
        test_workspace_rejects_missing_and_empty_components,
        test_workspace_requires_active_runtime_records,
        test_workspace_help_describes_default_launch,
        test_workspace_rejects_mixed_product_versions,
    )
    for test in tests:
        test()
        print(f"PASS {test.__name__}")
    print(f"All modular packaging tests passed ({len(tests)}).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
