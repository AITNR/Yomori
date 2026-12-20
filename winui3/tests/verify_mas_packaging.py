# -*- coding: utf-8 -*-
"""MAS 后端随包内置的静态回归检查（不编译、不联网）。"""

from __future__ import annotations

import ast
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


def main() -> int:
    package_release = read("winui3/tools/package_release.py")
    ast.parse(package_release, "winui3/tools/package_release.py")
    build = read(".github/workflows/build.yml")
    ci = read(".github/workflows/ci.yml")
    release = read(".github/workflows/release.yml")
    mas_workflow = read(".github/workflows/mas-components.yml")
    components = read("winui3/src/Yomori.App/Services/MasComponents.cs")
    update = read("winui3/src/Yomori.App/Services/UpdateService.cs")

    check('"--mas-assets",\n        required=True' in package_release,
          "package_release.py requires --mas-assets")
    check("MAS_RUNTIME_NAME = \"mas-runtime.zip\"" in package_release and
          "shutil.copyfile(mas_runtime_src, mas_target / MAS_RUNTIME_NAME)" in package_release,
          "package_release.py copies the bundled runtime archive")
    check("auto-mas-*.zip" in package_release and
          "不应内置插件 ZIP" in package_release,
          "package_release.py rejects bundled plugin ZIPs")
    check("required=True" in package_release and "--mas-assets" in package_release,
          "package_release.py fail-closes when MAS assets are absent")

    check("uses: ./.github/workflows/mas-components.yml" in ci,
          "ci.yml delegates MAS components to the reusable workflow")
    check("feat/mas-plugin-host" not in ci,
          "MAS components run for main/PR builds instead of one feature branch")
    check("format('pr-{0}-{1}'" in ci and "format('build-{0}'" in ci,
          "ci.yml passes matching release tags for PR and build archives")
    check("workflow_call:" in mas_workflow and
          "mas-assets/" in mas_workflow,
          "reusable workflow uploads mas-assets and accepts workflow_call")
    check("name: mas-components" in mas_workflow,
          "reusable workflow uploads the mas-components artifact")

    check("取回本次 MAS 组件工件" in build and
          "if: inputs.mas_tag != ''" not in build.split("取回本次 MAS 组件工件", 1)[1].split("- name:", 1)[0],
          "build.yml always downloads mas-components when packaging")
    check("package_runtime.py --verify-manifest mas-assets/mas-components.json --assets mas-assets" in build,
          "build.yml verifies MAS archive hashes before packaging")
    check("'--mas-assets', 'mas-assets'" in build,
          "build.yml passes MAS assets to package_release.py")
    check("mas-components/auto-mas-" in build,
          "build.yml asserts packages contain no plugin ZIPs")

    check("needs: [prepare, mas-components]" in release and
          "mas_tag: ${{ needs.mas-components.outputs.tag }}" in release,
          "release.yml builds with the same MAS component tag")
    check("mas-assets/auto-mas-*.zip" in release and
          "mas-assets/mas-runtime.zip" in release,
          "release.yml publishes plugin ZIPs and the runtime as download assets")
    check("tag=v$version" in release,
          "release.yml normalizes the release tag to v<version>")

    check("asset.Name != RuntimeAssetName" in components,
          "bundled archive lookup is restricted to mas-runtime")
    check("HashMatches(candidate, asset.Hash)" in components,
          "bundled runtime must pass size and SHA-256 verification")
    check("TryGetBundledArchive(asset, out var bundled)" in components,
          "install and remote sync try the bundled runtime first")
    check("RuntimeBundled" in components and "MissingPackageBytes" in components,
          "UI can distinguish bundled runtime from plugin download size")

    check(re.search(r"\^Yomori-winui3-\.\+-x64\\\.zip\$", update) is not None and
          re.search(r"\^Yomori-\.\+-setup\\\.exe\$", update) is not None,
          "UpdateService matches only Yomori app assets, not component ZIPs")

    if FAILURES:
        print(f"\n{len(FAILURES)} MAS 打包检查失败：", file=sys.stderr)
        for item in FAILURES:
            print(f"  - {item}", file=sys.stderr)
        return 1
    print("\nAll MAS packaging checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
