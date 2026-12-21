"""Read-only market evaluation using the matching AUTO-MAS SDK's rules.

Inputs are release metadata, not executable modules. This never installs packages,
loads a plugin, uses the network or reads task/account data.
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

from packaging.utils import canonicalize_name
from packaging.version import InvalidVersion, Version

from app.plugin.runtime.solver_input import (
    SdkIdentity,
    build_marker_environment,
    match_sdk_requirement,
    normalize_platform,
    normalize_python_version,
)

_MAX_BYTES = 8 * 1024 * 1024


def release_channel(version: Version) -> str:
    if version.is_devrelease:
        return "dev"
    return "preview" if version.is_prerelease else "stable"


def evaluate(data: dict) -> dict[str, dict[str, str | bool]]:
    sdk = SdkIdentity(Version(data["sdk"]), "explicit")
    markers = build_marker_environment(normalize_python_version(None), normalize_platform(None))
    result = {}
    for row in data["rows"]:
        name = row["package"]
        plugin_id = row["id"]
        release = row["version"]
        # Same upstream semantics as PluginMeta.compute_update_available: an
        # installed release of the same plugin identity, strictly lower per PEP 440.
        newer = False
        relation = "unknown"
        channel = "unknown"
        try:
            published = Version(release)
            channel = release_channel(published)
            if (plugin_id and plugin_id == row.get("installedId") and
                    row.get("installedVersion") and row.get("installedPackage") and
                    canonicalize_name(name) == canonicalize_name(row["installedPackage"])):
                installed = Version(row["installedVersion"])
                newer = published > installed
                relation = "newer" if newer else "older" if published < installed else "equal"
        except InvalidVersion:
            pass
        match = match_sdk_requirement(row["requiresDist"], sdk, marker_env=markers)
        result[name] = {
            "update": newer,
            "channel": channel,
            "installedComparison": relation,
            "sdk": ("match" if match["matchesTarget"] else "mismatch") if match["declared"] else "unknown",
        }
    return result


def main() -> None:
    payload = sys.stdin.buffer.read(_MAX_BYTES + 1)
    if len(payload) > _MAX_BYTES:
        raise ValueError("market metadata exceeds the byte limit")
    data = json.loads(payload)
    if isinstance(data, dict) and data.get("mode") == "official_install_preflight":
        from yomori_official_preflight import preview
        json.dump(preview(data, Path(__file__).resolve().parent), sys.stdout,
                  ensure_ascii=True, separators=(",", ":"))
        return
    if not isinstance(data["rows"], list) or len(data["rows"]) > 500:
        raise ValueError("invalid market row count")
    json.dump(evaluate(data), sys.stdout, ensure_ascii=True, separators=(",", ":"))


if __name__ == "__main__":
    main()
