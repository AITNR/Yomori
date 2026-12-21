"""Read-only forwarding adapter for the pinned AUTO-MAS T06 input constructor.

The returned summary is never an installation plan or authorization. This
adapter does not run uv, download archives, write user files, or import plugins.
"""
from __future__ import annotations

import re
import sys
from pathlib import Path

from packaging.requirements import Requirement
from packaging.utils import canonicalize_name
from packaging.version import Version

from app.plugin.runtime.solver_input import (
    InstalledPluginRecord,
    SdkIdentity,
    SolverInputError,
    SolverInputRequest,
    build_marker_environment,
    build_solver_input,
    match_sdk_requirement,
    normalize_platform,
    normalize_python_version,
)

PACKAGE = re.compile(r"[A-Za-z0-9](?:[A-Za-z0-9._-]{0,158}[A-Za-z0-9])?\Z")
IDENTITY = re.compile(r"[A-Za-z0-9_.-]{1,80}\Z")
CORE = "auto-mas-core"


def _identity(row: dict) -> tuple[str, str, str]:
    package, plugin, version = row["package"], row["id"], row["version"]
    if not all(isinstance(v, str) for v in (package, plugin, version)):
        raise ValueError("invalid identity")
    if not PACKAGE.fullmatch(package) or not IDENTITY.fullmatch(plugin) or not 0 < len(version) <= 80:
        raise ValueError("invalid identity")
    package = canonicalize_name(package, validate=True)
    if package == CORE or canonicalize_name(plugin) == CORE:
        raise ValueError("core is not an install candidate")
    return package, plugin, str(Version(version))


def _requirements(values: list[str]) -> tuple[str, ...]:
    if not isinstance(values, list) or len(values) > 128:
        raise ValueError("invalid requirements")
    result = []
    for value in values:
        if not isinstance(value, str) or not 0 < len(value) <= 2048 or any(ord(ch) < 32 for ch in value):
            raise ValueError("invalid requirement")
        req = Requirement(value)
        if req.url:
            raise ValueError("direct sources are not admitted by this preview")
        result.append(str(req))
    return tuple(result)


def preview(data: dict, root: Path, *, platform_name: str = "win32-x64") -> dict:
    try:
        if (not isinstance(data, dict) or set(data) - {"mode", "sdk", "candidate", "installed"} or
                data.get("mode", "official_install_preflight") != "official_install_preflight"):
            raise ValueError("invalid preview request fields")
        candidate = data["candidate"]
        installed = data["installed"]
        if (not isinstance(candidate, dict) or set(candidate) != {"package", "id", "version", "requiresDist"} or
                not isinstance(installed, list) or len(installed) > 500):
            raise ValueError("invalid preview request")
        package, identity, version = _identity(candidate)
        requires = _requirements(candidate["requiresDist"])
        sdk = Version(data["sdk"])
        runtime_py = normalize_python_version(".".join(str(v) for v in sys.version_info[:3]))
        platform = normalize_platform(platform_name)
        markers = build_marker_environment(runtime_py, platform)
        match = match_sdk_requirement(requires, SdkIdentity(sdk, "explicit"), marker_env=markers)
        if not match["declared"]:
            return {"state": "metadata_unknown"}
        if not match["matchesTarget"]:
            return {"state": "sdk_mismatch"}

        records = []
        retained = {}
        ids = {identity: package}
        for item in installed:
            if not isinstance(item, dict) or set(item) != {"package", "id", "version", "requiresDist"}:
                raise ValueError("invalid installed metadata")
            name, plugin, previous = _identity(item)
            if (name == package and plugin != identity) or name in retained or ids.get(plugin, name) != name:
                raise ValueError("ambiguous retained identity")
            retained[name] = previous
            ids[plugin] = name
            records.append(InstalledPluginRecord(
                plugin_name=plugin, package_name=name, version=previous, source="installed",
                enabled=False, requires_dist=_requirements(item["requiresDist"]),
            ))

        request = SolverInputRequest.model_validate({
            "operationKind": "online_plugin_batch",
            "target": {"sdkVersion": str(sdk), "pythonVersion": runtime_py, "platform": platform},
            "sources": [{"key": "pypi", "simpleUrl": "https://pypi.org/simple/"}],
            "includePresets": False,
            "requestedInstalls": [{"packageName": package, "pluginName": identity,
                                   "version": version, "requiresDist": list(requires)}],
            "confirmedUninstalls": [],
        })
        # No data root/config or external site directories: only a verified copy
        # of the pinned host's declarations and the caller's verified metadata.
        result = build_solver_input(request, installed_records=records, repo_root=root)
        solver_input = result["solverInput"]
        parsed = [Requirement(text) for text in solver_input["requirements"]]
        names = [canonicalize_name(item.name) for item in parsed]
        selected = [item for item in parsed if canonicalize_name(item.name) == package]
        exact = False
        if len(selected) == 1:
            # The official constructor can represent a pin as equal inclusive
            # bounds (>=x, <=x) rather than spelling it as ==x.
            operators = {part.operator for part in selected[0].specifier
                         if part.operator in {"==", ">=", "<="}
                         and not part.version.endswith(".*") and Version(part.version) == Version(version)}
            exact = ("==" in operators or {">=", "<="} <= operators) and selected[0].specifier.contains(
                version, prereleases=True)
        if (result["status"] != "ok" or not result["readyToSolve"] or result["confirmedUninstalls"] or
                result["uninstallConflicts"] or len(names) != len(set(names)) or
                set(names) != set(retained) | {package} or not exact or
                solver_input["target"]["sdkVersion"] != str(sdk)):
            return {"state": "input_rejected"}
        # Do not return the full input/constraints. No consumer can pass this
        # enum/count to an installer or use it to skip any verification.
        return {"state": "input_ready", "package": package, "id": identity, "version": version,
                "sdk": str(sdk), "retained": len(set(retained) - {package})}
    except SolverInputError as error:
        if error.code == "SDK_VERSION_MISMATCH":
            return {"state": "sdk_mismatch"}
        return {"state": "input_rejected"}
    except (KeyError, TypeError, ValueError, OSError):
        return {"state": "input_rejected"}
