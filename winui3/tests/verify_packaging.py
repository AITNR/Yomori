# -*- coding: utf-8 -*-
"""CI、打包与安装器的静态约定检查（不编译、不联网）。"""

from __future__ import annotations

import ast
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
FAILURES: list[str] = []


def read(relative: str) -> str:
    path = ROOT / relative
    if not path.is_file():
        raise AssertionError(f"缺少文件：{relative}")
    return path.read_text(encoding="utf-8")


def check(condition: bool, name: str) -> None:
    if condition:
        print(f"PASS {name}")
    else:
        FAILURES.append(name)
        print(f"FAIL {name}", file=sys.stderr)


def absent(relative: str, name: str) -> None:
    check(not (ROOT / relative).exists(), name)


def main() -> int:
    package_release = read("winui3/tools/package_release.py")
    ast.parse(package_release, "winui3/tools/package_release.py")
    modular_package = read("winui3/tests/test_modular_package.py")
    ast.parse(modular_package, "winui3/tests/test_modular_package.py")
    build = read(".github/workflows/build.yml")
    payloads = read("winui3/tools/verify_modular_artifacts.ps1")
    check("verify_skydive_payloads.ps1" in build and all(
        f"verify_modular_artifacts.ps1 -SourceDir 'dist/app' -Verify{kind}" in build for kind in ("Dir", "Zip")),
        "安装目录和绿色版均执行最终载荷比对")
    for name in ("Yomori.Core.dll", "Yomori.deps.json", "YomoriSkydive.dll", "yomori-skydive.exe", "Skydive-NOTICES.txt"):
        check(name in payloads, f"交付哈希覆盖 {name}")
    check("WindowInputProbe.exe" in payloads and "-icontains" in payloads, "输入探针不随主程序安装")
    parallel = read("winui3/tools/ci_parallel.py")
    ast.parse(parallel, "winui3/tools/ci_parallel.py")
    host = read("winui3/tools/ci_host.ps1")
    agent = read("winui3/tools/ci_agent.ps1")
    checks = read("winui3/tools/ci_checks.ps1")
    build_scripts = "\n".join((build, parallel, host, agent, checks))
    ci = read(".github/workflows/ci.yml")
    release = read(".github/workflows/release.yml")
    shared_rdp = read(".github/workflows/verify-shared-rdp-rollout.yml")
    installer = read("winui3/tools/installer.iss")
    gitignore = read(".gitignore")
    inputs = json.loads(read("winui3/tools/ci_validation_inputs.json"))
    reuse = read("winui3/tools/ci_validation_reuse.py")
    ast.parse(reuse, "winui3/tools/ci_validation_reuse.py")
    readme = read("winui3/README.md")

    for token in (
        "--mas-assets", "MAS_COMPONENTS_DIR", "MAS_MANIFEST_NAME", "MAS_RUNTIME_NAME",
        "mas-components", "mas-components.json", "mas-runtime.zip", "_check_mas_components",
        "package_runtime", "auto-mas-",
    ):
        check(token not in package_release, f"package_release.py 不含 {token}")
    for token in (
        "--build-dir", "--publish-dir", "--assets", "--agent-rust-dir", "--out", "--name",
        "--capabilities", "--vcpkg-inst", "THIRD-PARTY-NOTICES.txt", "LICENSE.txt",
        "verify_rdp_wrapper_package", "_verify_native_runtime", "_deps_project_depends_on",
        "agent-rust/Yomori.Agent.exe",
    ):
        check(token in package_release, f"package_release.py 保留 {token}")
    for token in (
        "_deps_active_target", "_deps_project_runtime_names", "runtimeTarget",
        "Yomori.Core/1.0.0", "TARGET_ARM64", "resources/en/Yomori.Core.dll",
        "runtimes/win-x64/native/Yomori.Core.dll", "test_rejects_core_without_main_project_dependency",
        "test_rejects_damaged_deps_manifest",
    ):
        check(token in modular_package, f"模块化打包离线回归覆盖 {token}")
    check("文件为空，核心程序集未实际生成" in package_release,
          "打包自检拒绝空 Yomori.Core.dll")

    for token in (
        "mas_tag", "mas-assets", "mas-components", "mas-runtime", "MAS_", "package_runtime",
        "verify_mas_packaging", "mas-host", "Run-MasCiSuite", "MasProfileChecks",
        "MasHostServiceChecks", "MasComponentsChecks", "MasNotificationArchiveChecks",
        "MasRedactionChecks", "mas::tests::", "mas_transport::tests::", "mas_assets::tests::",
        "zip_safe::tests::", "mas_timeout_never_leaves_worker_running",
    ):
        check(token not in build_scripts, f"构建流程不含 MAS 残留 {token}")
    for token in (
        "python winui3/tests/verify_packaging.py", "--build-dir", "--assets",
        "--agent-rust-dir", "--deploy-agent", "--expect-admin",
        "stage_shared_rdp.ps1 -VerifyDir", "app-package", "actions/upload-artifact",
        "package_rdp_wrapper.py", "python winui3/tools/ci_parallel.py", "python winui3/tests/test_ci_parallel.py",
    ):
        check(token in build, f"build.yml 保留普通构建约定 {token}")
    check("--mas-assets" not in build_scripts and "mas-assets" not in build_scripts,
          "build.yml 不再向打包脚本传入 MAS 资产")
    for token in (
        "winui3/agent-rs/Cargo.toml", "cargo test --locked --manifest-path $manifest --lib",
        "cargo build --locked --release --manifest-path $manifest",
        "task::tests::", "proto::tests::",
        "hello_does_not_advertise_mas_capability",
        "legacy_mas_frames_are_recognized_for_wire_compatibility_only",
        "enabled_legacy_mas_task_rejects_whole_batch",
        "legacy_mas_command_payload_shape_is_detected_after_frame_parse",
        "test result: ok\\. [1-9][0-9]* passed",
    ):
        check(token in agent, f"代理构建脚本保留编译和协议校验 {token}")
    for token in ("Yomori.App.csproj", "Yomori.Watchdog.csproj", "--dump-self-test", "dotnet publish",
                  "--self-contained true", "YOMORI_SELF_CONTAINED", "YOMORI_BUILD_VERSION", "ci-build", "ci-publish"):
        check(token in host, f"主控构建脚本保留 {token}")
    for token in ("DailyOrchestrationChecks", "RunnerMemoryChecks", "DiagnosticChecks", "HomeBannerPickerChecks",
                  "Yomori.LogChecks", "DecodeChecks", "ProcessHelperChecks", "NotificationChecks", "AgentWindowChecks",
                  "YOMORI_TASK_LOG_PACKAGE_TEST_DIR", "window_pipe_checks.cpp", "window_video_reader.cpp", "--self-test"):
        check(token in checks, f"并行回归保留 {token}")

    for token in (
        "mas-compatibility", "mas-components", "mas-assets", "mas_tag", "mas-host",
        "package_runtime", "Run-MasCiSuite", "mas_measure",
    ):
        check(token not in ci, f"ci.yml 不含 MAS 残留 {token}")
    for token in (
        "校验脚本适配", "ci_validation_reuse.py probe adaptations",
        "ci_validation_reuse.py record adaptations", "保存完整验证证明", "data_only",
        "needs: [adaptations, calendar-v2]", "calendar-v2", "archive:",
        'tag="pr-${PR_NUM}-${RUN_NUM}"', 'tag="build-${RUN_NUM}"',
    ):
        check(token in ci, f"ci.yml 保留普通 CI 约定 {token}")

    for token in (
        "mas-compatibility", "mas-components", "mas-assets", "mas_tag", "mas-runtime",
        "auto-mas-", "package_runtime",
    ):
        check(token not in release, f"release.yml 不含 MAS 资产 {token}")
    for token in (
        "uses: ./.github/workflows/build.yml", "needs: [prepare, build]",
        'assets=("dist/$SETUP" "dist/$ZIP")', 'gh release create "v$VER"',
    ):
        check(token in release, f"release.yml 保留普通发布约定 {token}")

    check("uses: ./.github/workflows/build.yml" in shared_rdp,
          "共享 RDP 验证直接复用普通 build.yml")
    check("self_contained: true" in shared_rdp and "retention_days: 7" in shared_rdp,
          "共享 RDP 验证保留普通构建参数")
    for token in ("mas-components", "mas_tag", "mas-assets"):
        check(token not in shared_rdp, f"共享 RDP 验证不含 {token}")

    workflow_refs = re.findall(r"uses:\s*\./([^\s]+)", "\n".join(
        p.read_text(encoding="utf-8") for p in (ROOT / ".github/workflows").glob("*.yml")
    ))
    missing = sorted({ref for ref in workflow_refs if not (ROOT / ref).exists()})
    check(not missing, "所有本地 workflow/action 引用均存在" + (f"：{missing}" if missing else ""))
    check(not list((ROOT / ".github/workflows").glob("mas-*.yml")),
          "MAS 专用工作流已移除")

    check('Type: filesandordirs; Name: "{app}\\agent"' in installer,
          "安装器继续清理旧 .NET 代理目录")
    check("--deploy-agent" in installer and "ewWaitUntilTerminated" in installer,
          "安装器保留代理部署与等待")
    check("Stop-Process -InputObject" in installer and "RemoveAgentCopy" in installer,
          "安装器保留停止旧代理与卸载副本逻辑")
    check("mas-components" not in installer and "MAS" not in installer,
          "安装器不部署或清理旧 MAS 目录")

    check("mas-assets/" not in gitignore and "mas-components.json" not in gitignore,
          ".gitignore 不再保留 MAS 产物规则")
    check(set(inputs) == {"schema", "shared", "adaptations"},
          "ci_validation_inputs.json 仅保留共享与脚本适配输入")
    check("mas" not in inputs and "mas-host" not in json.dumps(inputs, ensure_ascii=False),
          "脚本适配输入清单不含 MAS 目录")
    for token in ("package_runtime", "mas-host", "retag_verified_assets", "mas-components"):
        check(token not in reuse, f"ci_validation_reuse.py 已解耦 {token}")
    check('JOB = {"adaptations": "校验脚本适配"}' in reuse and "unpack_receipt" in reuse,
          "脚本适配复用仅保留 adaptations 与回执解包")

    for relative in (
        ".github/workflows/mas-components.yml", ".github/workflows/mas-catalog-release.yml",
        ".github/workflows/mas-upstream-candidate-review.yml", "winui3/mas-host",
        "winui3/tools/Measure-MasSession.ps1", "winui3/tools/Run-MasCiSuite.ps1",
        "winui3/tests/verify_mas_packaging.py",
    ):
        absent(relative, f"已移除 {relative}")

    for token in ("--mas-assets", "mas-assets", "mas-components", "mas-runtime.zip"):
        check(token not in readme, f"README 不再说明 MAS 打包参数 {token}")
    check("package_release.py --build-dir" in readme and "--agent-rust-dir" in readme,
          "README 保留普通发布包复现命令")

    if FAILURES:
        print(f"\n{len(FAILURES)} 静态检查失败：", file=sys.stderr)
        for item in FAILURES:
            print(f"  - {item}", file=sys.stderr)
        return 1
    print("\nAll packaging/CI checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
