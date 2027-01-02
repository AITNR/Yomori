# -*- coding: utf-8 -*-
"""P4.1 打包依赖门控的 Python 3.11 离线回归。"""

from __future__ import annotations

import contextlib
import hashlib
import io
import json
import shutil
import sys
import tempfile
import types
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
TOOLS = ROOT / "winui3" / "tools"
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))

import package_release  # noqa: E402
from stage_remote_web import stage_web_client  # noqa: E402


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
        for phrase in ("双击 Yomori.exe 打开原版 WinUI 主窗口", "仅退出界面", "退出全部",
                       "server/", "client/", "HostWorkspaces"):
            assert phrase in help_text, phrase
        for old in ("进入独立工作区", "启动独立后端", "选择工作区", "工作区编号", "--legacy-ui",
                    "--host-workspace", "Open-Workspace.cmd"):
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


def test_web_production_assets() -> None:
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch).resolve()
        dist = root / 'dist'
        shutil.copytree(ROOT / 'winui3/tests/fixtures/remote-web-site', dist)
        index, js, css = 'index.html', 'assets/index-12345678.js', 'assets/index-abcdEF_0.css'
        (dist / (js + '.map')).write_bytes(b'private')
        site = root / 'web/wwwroot'
        assert stage_web_client(dist, site) == 3
        assert {p.relative_to(site).as_posix() for p in site.rglob('*') if p.is_file()} == {index, js, css}
        for name in (index, js, css):
            original = (dist / name).read_bytes()
            assert (site / name).read_bytes() == original
            invalid = [None, b'']
            if name == index:
                invalid.append(original.replace(b'/assets/', b'/src/'))
            for bad in invalid:
                if bad is None:
                    (dist / name).unlink()
                else:
                    (dist / name).write_bytes(bad)
                try:
                    stage_web_client(dist, root / 'rejected')
                except SystemExit:
                    assert not (root / 'rejected').exists()
                else:
                    raise AssertionError(f'invalid web payload accepted for {name}')
            (dist / name).write_bytes(original)


def _media_fixture(root: Path) -> tuple[Path, Path, dict]:
    app, backend = root / 'app', root / 'backend'
    native = b'encoder'
    _touch(app, 'YomoriSkydive.dll', native)
    _touch(app, 'server/Yomori.Host.exe')
    (app / 'webbridge').mkdir()
    flags = {'YomoriWebObservationVerified': 'true', 'YomoriWebInputVerified': 'false'}
    digest = hashlib.sha256(native).hexdigest()
    server = {'SkydiveNativeHash': digest}
    pins = {'desktop': {**flags, 'SkydiveNativeHash': digest}, 'bridge': {**flags, 'YomoriBuildWebMedia': 'true'},
            'server': server, 'media': {}, 'embedded': {}}
    for file, key in [('Yomori.WebCapture.Windows.dll', 'WebCaptureWindowsHash'),
                      *((f'webcapture/{name}.dll', f'WebCaptureDependency.{name}') for name in package_release._PICKER_DEPS)]:
        _touch(backend, 'server/' + file, file.encode())
        server[key] = hashlib.sha256(file.encode()).hexdigest()
    for file, section, key in [('Yomori.WebMedia.Pion.exe', 'media', 'PionHash'),
                               ('Yomori.WebMedia.NOTICES.txt', 'bridge', 'WebMediaNoticesHash')]:
        _touch(backend, 'webbridge/' + file, file.encode())
        pins[section][key] = hashlib.sha256(file.encode()).hexdigest()
    return app, backend, pins


def _stage_media(app: Path, backend: Path, pins: dict, *, reject=False) -> int:
    with patch.object(package_release, '_workspace_media_manifest', return_value=pins):
        try:
            count = package_release._stage_workspace_media(app, backend)
        except SystemExit:
            if reject:
                return 0
            raise
        assert not reject, '打包错误接受了混合、缺失或篡改的媒体组件'
        return count


def test_workspace_media_modes() -> None:
    with tempfile.TemporaryDirectory() as scratch:
        root = Path(scratch).resolve()
        app, backend, pins = _media_fixture(root)
        assert _stage_media(app, backend, pins) == 11
        assert len(list((app / 'server/webcapture').glob('*.dll'))) == 8
        assert not (app / 'server/YomoriSkydive.dll').exists()
        for section in ('desktop', 'bridge'):
            for key in ('YomoriWebObservationVerified', 'YomoriWebInputVerified'):
                original = pins[section].pop(key)
                _stage_media(app, backend, pins, reject=True)
                pins[section][key] = 'false' if original == 'true' else 'true'
                _stage_media(app, backend, pins, reject=True)
                pins[section][key] = original
        for section in ('desktop', 'bridge'):
            pins[section]['YomoriWebInputVerified'] = 'true'
        assert _stage_media(app, backend, pins) == 11
        pins['bridge']['YomoriBuildWebMedia'] = 'false'
        _stage_media(app, backend, pins, reject=True)
        for section in ('desktop', 'bridge'):
            pins[section]['YomoriWebObservationVerified'] = 'false'
        pins['server'] = {}
        _stage_media(app, backend, pins, reject=True)  # input without observation
        for section in ('desktop', 'bridge'):
            pins[section]['YomoriWebInputVerified'] = 'false'
        pins['bridge']['YomoriBuildWebMedia'] = 'true'
        _stage_media(app, backend, pins, reject=True)  # helper-only test build
        pins['bridge']['YomoriBuildWebMedia'] = 'false'
        ordinary = root / 'ordinary'
        package_release._copy_tree(app, ordinary, skip_junk=False, skip_workspace=True)
        with patch.dict('os.environ', {'YomoriWebObservationVerified': 'true', 'YomoriWebInputVerified': 'true',
                                       'YomoriBuildWebMedia': 'true'}):
            assert _stage_media(ordinary, backend, pins) == 0
        assert {p.name for p in ordinary.iterdir()} == {'YomoriSkydive.dll'}
        pins['server']['WebCaptureWindowsHash'] = '0' * 64
        _stage_media(ordinary, backend, pins, reject=True)


def test_workspace_media_rejects_missing_or_changed_files() -> None:
    with tempfile.TemporaryDirectory() as scratch:
        app, backend, pins = _media_fixture(Path(scratch).resolve())
        for path in [app / 'YomoriSkydive.dll', *(p for p in backend.rglob('*') if p.is_file())]:
            original = path.read_bytes()
            path.unlink()
            _stage_media(app, backend, pins, reject=True)
            path.write_bytes(original + b'changed')
            _stage_media(app, backend, pins, reject=True)
            path.write_bytes(original)
        for group in pins.values():
            for key in list(group):
                if key.endswith('Hash') or key.startswith('WebCaptureDependency.'):
                    original = group.pop(key)
                    _stage_media(app, backend, pins, reject=True)
                    group[key] = '0' * 64
                    _stage_media(app, backend, pins, reject=True)
                    group[key] = original
        pins['server']['WebCaptureDependency.Extra'] = '0' * 64
        _stage_media(app, backend, pins, reject=True)


def test_workspace_embedded_picker() -> None:
    with tempfile.TemporaryDirectory() as scratch:
        app, backend, pins = _media_fixture(Path(scratch).resolve())
        image = app / 'server/Yomori.Host.exe'
        with image.open('ab') as stream:
            for path in (backend / 'server').rglob('*.dll'):
                name = path.relative_to(backend / 'server').as_posix()
                pins['embedded'][name] = {'type': 1, 'offset': stream.tell(), 'size': path.stat().st_size}
                stream.write(path.read_bytes())
                path.unlink()
        assert _stage_media(app, backend, pins) == 11
        before = image.read_bytes()
        image.write_bytes(before[:-1] + b'!')
        _stage_media(app, backend, pins, reject=True)
        image.write_bytes(before)
        entry = pins['embedded'].pop('Yomori.WebCapture.Windows.dll')
        _stage_media(app, backend, pins, reject=True)
        pins['embedded']['../unexpected.dll'] = entry
        _stage_media(app, backend, pins, reject=True)
        assert not (app / 'unexpected.dll').exists()


def test_workspace_lock_gate() -> None:
    installer = (TOOLS / 'installer.iss').read_text(encoding='utf-8-sig')
    gate = installer.split('function HostCanBeReplaced(', 1)[1].split('end;', 1)[0]
    for name in package_release._WORKSPACE_IMAGES:
        assert "WorkspaceFileAvailable(Directory, '" + name.replace('/', '\\') + "')" in gate
    assert 'if (ErrorCode = 2) or (ErrorCode = 3) then' in installer
    assert "Result := HostCanBeReplaced(ExpandConstant('{app}'))" in installer
    assert 'if not HostCanBeReplaced(Target) then' in installer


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
        test_web_production_assets,
        test_workspace_media_modes,
        test_workspace_media_rejects_missing_or_changed_files,
        test_workspace_embedded_picker,
        test_workspace_lock_gate,
    )
    for test in tests:
        test()
        print(f"PASS {test.__name__}")
    print(f"All modular packaging tests passed ({len(tests)}).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
