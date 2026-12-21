"""Stage exact official candidate wheels and resolve against the pinned MAS host.

This is an artifact-only CI/preflight path, not an installer or a Yomori catalog.
The candidate release is an explicit opt-in and never changes market selection.
"""
from __future__ import annotations

import argparse
import asyncio
import email
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import tomllib
import urllib.parse
import urllib.request
from pathlib import Path
from zipfile import ZipFile

from packaging.requirements import Requirement
from packaging.utils import canonicalize_name, parse_wheel_filename
from packaging.version import Version

LOCK = Path(__file__).with_name("upstream-candidate-maaend.json")
MAX_JSON = 8 * 1024 * 1024
MAX_WHEEL = 16 * 1024 * 1024
AUTO_MAS_ORG = "AUTO-MAS-Project/"
FILE_HOST = "files.pythonhosted.org"
RELEASE_HOSTS = {"github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"}


def require(condition, reason: str) -> None:
    if not condition:
        raise ValueError(reason)


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def trusted_url(url: str, hosts: set[str]) -> bool:
    parts = urllib.parse.urlsplit(url)
    return (parts.scheme == "https" and parts.hostname in hosts and parts.port in (None, 443)
            and not parts.username and not parts.password)


class StrictRedirect(urllib.request.HTTPRedirectHandler):
    def __init__(self, hosts: set[str]):
        self.hosts = hosts

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        require(trusted_url(newurl, self.hosts), "Download redirected outside the expected authority")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def get(url: str, hosts: set[str], limit: int) -> bytes:
    require(trusted_url(url, hosts), "Unexpected download authority")
    opener = urllib.request.build_opener(StrictRedirect(hosts))
    req = urllib.request.Request(url, headers={"User-Agent": "Yomori MAS isolated release preflight"})
    with opener.open(req, timeout=20) as response:
        require(trusted_url(response.geturl(), hosts), "Unexpected response authority")
        result = response.read(limit + 1)
    require(len(result) <= limit, "Response exceeded the size limit")
    return result


def fetch_wheel(pin: dict, destination: Path, verifier: Path) -> tuple[Path, dict]:
    name, version, filename = map(urllib.parse.quote, (pin["name"], pin["version"], pin["wheel"]))
    expected = (canonicalize_name(pin["name"]), Version(pin["version"]))
    parsed = parse_wheel_filename(pin["wheel"])
    require(parsed[:2] == expected, "Pinned wheel name and release identity differ")
    require(pin["repository"].startswith(AUTO_MAS_ORG), "Publisher must be from the reviewed owner")
    details = json.loads(get(f"https://pypi.org/pypi/{name}/{version}/json", {"pypi.org"}, MAX_JSON))
    files = [item for item in details["urls"] if item["filename"] == pin["wheel"] and not item["yanked"]]
    require(len(files) == 1, "Exact official wheel is missing or withdrawn")
    meta = files[0]
    require(meta["digests"]["sha256"] == pin["sha256"], "Official index and reviewed wheel hashes differ")
    blob = get(meta["url"], {FILE_HOST}, MAX_WHEEL)
    require(sha256(blob) == pin["sha256"] and len(blob) == meta["size"], "Wheel size or digest differs")
    target = destination / pin["wheel"]
    target.write_bytes(blob)

    provenance = get(f"https://pypi.org/integrity/{name}/{version}/{filename}/provenance", {"pypi.org"}, MAX_JSON)
    bundles = json.loads(provenance)["attestation_bundles"]
    require(bool(bundles) and all(
        bundle["publisher"] == {"kind": "GitHub", "repository": pin["repository"],
                                "workflow": "publish.yml", "environment": pin["environment"]}
        for bundle in bundles), "PyPI provenance does not match the reviewed GitHub publisher/workflow/environment")
    proof_path = destination / (pin["wheel"] + ".provenance.json")
    proof_path.write_bytes(provenance)
    # The official verifier authenticates the attestation and the wheel, not just these unsigned descriptor fields.
    subprocess.run([str(verifier), "verify", "pypi", "--repository",
                    "https://github.com/" + pin["repository"], "--provenance-file",
                    str(proof_path), str(target)], check=True, timeout=90)

    with ZipFile(target) as archive:
        entries = [entry for entry in archive.infolist() if entry.filename.endswith(".dist-info/METADATA")]
        require(len(entries) == 1 and entries[0].file_size <= MAX_JSON, "Invalid wheel METADATA")
        raw_metadata = archive.read(entries[0])
    metadata = email.message_from_bytes(raw_metadata)
    require((canonicalize_name(metadata["Name"]), Version(metadata["Version"])) == expected,
            "Wheel METADATA differs from the published package identity")
    requirements = metadata.get_all("Requires-Dist", [])
    require(all(Requirement(raw).url is None for raw in requirements), "Unexpected direct dependency in official wheel")
    if "pluginId" in pin:
        keywords = {word.strip() for word in str(metadata["Keywords"]).split(",")}
        identities = {word for word in keywords if word.startswith("auto-mas-id:")}
        require("auto-mas-plugin" in keywords and identities == {"auto-mas-id:" + pin["pluginId"]},
                "Candidate does not declare exactly its reviewed AUTO-MAS plugin ID")
    return target, {"name": pin["name"], "version": pin["version"], "requiresDist": requirements,
                    "repository": pin["repository"], "sha256": pin["sha256"]}


def verify_host(host: Path, lock: dict) -> tuple[str, str]:
    def git(*args):
        return subprocess.check_output(["git", "-C", str(host), *args], text=True).strip()
    require(git("rev-parse", "HEAD") == lock["hostCommit"], "AUTO-MAS checkout is not the reviewed host commit")
    require(not git("status", "--porcelain", "--untracked-files=all"), "AUTO-MAS checkout must be clean")
    sdk = tomllib.loads((host / "plugins/auto_mas_core/pyproject.toml").read_text("utf-8"))
    require(sdk["project"]["version"] == lock["sdk"], "Reviewed host SDK does not match release contract")
    return (host / "pyproject.toml").read_text("utf-8"), (host / "uv.lock").read_text("utf-8")


def baseline_manifest(lock: dict) -> dict:
    pin = lock["baseline"]
    tag = pin["tag"]
    require(bool(re.fullmatch(r"build-[0-9]+", tag)), "Invalid reviewed baseline tag")
    raw = get(f"https://github.com/AITNR/Yomori/releases/download/{tag}/mas-components.json",
              RELEASE_HOSTS, MAX_JSON)
    require(sha256(raw) == pin["sha256"], "Baseline manifest does not match the reviewed published artifact")
    data = json.loads(raw)
    require(data["schema"] == 2 and data["tag"] == tag and data["sdk"] == lock["sdk"] and
            data["runtime"]["sdk"] == lock["sdk"], "Baseline manifest is from another runtime or SDK")
    return data


async def solve(host: Path, uv: Path, work: Path, lock: dict, baseline: dict, wheels: list[Path]) -> dict:
    project, lockfile = verify_host(host, lock)
    require(uv.is_file() and uv.is_absolute(), "Use the explicit reviewed resolver executable")
    require(subprocess.check_output([str(uv), "--version"], text=True).split()[1] == "0.12.3",
            "The isolated resolver must use the same locked uv version as component CI")
    os.chdir(work)
    # Upstream supplies --refresh, which uv rejects together with --offline.
    # Use a private empty file index instead, with only verified direct wheels
    # and upstream-generated metadata links. No user's index/cache can leak in.
    for variable in tuple(os.environ):
        if variable.upper().startswith(("UV_", "PIP_")):
            del os.environ[variable]
    empty_index = work / "empty-index"
    empty_index.mkdir()
    os.environ.update(
        AUTO_MAS_ENV="production", AUTO_MAS_LOGFLOW_WORKER="1", AUTO_MAS_UV_EXE=str(uv),
        UV_NO_CONFIG="1", UV_PYTHON_DOWNLOADS="never",
        UV_CACHE_DIR=str(work / "cache"), TMP=str(work), TEMP=str(work),
    )
    tempfile.tempdir = str(work)
    sys.path.insert(0, str(host))
    from app.plugin.uv import precheck
    from app.plugin.runtime.solver_input import normalize_python_version

    # Only configure the standalone adapter's storage and index. The joint solving
    # logic, SDK wheels, host exports, PEP markers and uv arguments remain upstream.
    # It must not read or persist a user's AUTO-MAS Config/preferred mirror.
    async def do_not_write_config(_mirror):
        return None

    precheck.candidates = lambda: [empty_index.as_uri() + "/"]
    precheck.mark_ok = do_not_write_config
    precheck._resolution_cache_enabled = lambda: False

    current_python = normalize_python_version(None)
    pinned_host = await precheck.locked_dependencies(
        project=project, lockfile=lockfile, python_version=current_python)
    host_requirements = tomllib.loads(project)["project"]["dependencies"]
    require(all(Requirement(raw).url is None for raw in [*host_requirements, *pinned_host]),
            "Unexpected direct network requirement in the reviewed host")
    locked_metadata = precheck.locked_host_metadata(lockfile, dependencies=pinned_host)
    synthetic = work / "retained-metadata-only"
    synthetic.mkdir()
    retained = {}
    for name, record in sorted(baseline["plugins"].items()):
        if name == lock["candidate"]["name"]:
            continue
        require(bool(re.fullmatch(r"auto-mas-[a-z0-9][a-z0-9-]*", name)), "Invalid baseline package name")
        version = str(Version(record["version"]))
        requirements = [Requirement(value) for value in record["dependencies"]]
        require(all(req.url is None for req in requirements), "Unexpected direct dependency in baseline manifest")
        # Verified baseline releases are represented solely by package metadata.
        # These synthetic records are never installed, published, or included in the artifact.
        raw = "\n".join(["Metadata-Version: 2.1", f"Name: {name}", f"Version: {version}",
                         *(f"Requires-Dist: {dep}" for dep in requirements), "", ""])
        retained[name] = precheck.write_raw_metadata_wheel(synthetic, name, version, raw)
    targets = []
    for wheel in [*wheels, *retained.values()]:
        name = parse_wheel_filename(wheel.name)[0]
        targets.append(f"{name} @ {wheel.as_uri()}")
    async def resolve(rows, *, retry_note=None):
        return await asyncio.wait_for(precheck.resolve_environment(
            targets=rows, core_version=lock["sdk"], dependencies=host_requirements,
            constraints=pinned_host, host_metadata=locked_metadata, python_version=current_python,
            destination=None, partial=True, retry_note=retry_note,
        ), timeout=90)

    result = await resolve(targets)
    expected = {parse_wheel_filename(wheel.name)[0] for wheel in wheels} | set(retained)
    require(result.ok and not result.incomplete and set(result.resolved) == expected,
            "Upstream joint solver did not confirm exactly the supplied official wheels and baseline")
    # A real negative control: withhold the candidate's extra library while
    # preserving the runtime and every retained component. It must not pass.
    missing = await resolve([targets[0], *targets[len(wheels):]], retry_note="验收用例：移除候选共享依赖")
    require(not missing.ok and not missing.incomplete, "Missing dependency must be rejected, not skipped")
    return {"resolved": sorted(result.resolved), "retained": sorted(retained),
            "missingCandidateLibraryRejected": True,
            "hostLockSha256": sha256((host / "uv.lock").read_bytes()), "python": current_python}


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--candidate", required=True, choices=["maaend-1.0.0b1"])
    parser.add_argument("--host", type=Path, required=True)
    parser.add_argument("--uv", type=Path, required=True)
    parser.add_argument("--verifier", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    # Resolve paths before entering the isolated working directory. Output must be new.
    host, uv, verifier, output = (p.resolve(strict=False) for p in (args.host, args.uv, args.verifier, args.output))
    require(not output.exists() and verifier.is_file(), "Output must be new and official attestation verifier available")
    lock = json.loads(LOCK.read_text("utf-8"))
    require(lock["candidate"]["name"] == "auto-mas-maaend-adapter" and
            lock["candidate"]["version"] == "1.0.0b1", "Unexpected preflight selection")
    baseline = baseline_manifest(lock)
    original_cwd = Path.cwd()
    original_tempdir = tempfile.tempdir
    with tempfile.TemporaryDirectory(prefix="yomori-mas-preflight-") as temporary:
        work = Path(temporary).resolve()
        verified = work / "verified"
        verified.mkdir()
        packages = [fetch_wheel(pin, verified, verifier) for pin in [lock["candidate"], *lock["dependencies"]]]
        try:
            result = asyncio.run(solve(host, uv, work, lock, baseline, [file for file, _ in packages]))
        finally:
            os.chdir(original_cwd)
            tempfile.tempdir = original_tempdir
        report = {
            "scope": "review-only: no plugin was installed or executed; not an installable Yomori component",
            "marketCandidateOverride": False,
            "published": False,
            "hostCommit": lock["hostCommit"], "sdk": lock["sdk"],
            "baseline": lock["baseline"], "reviewedCandidateSource": lock["candidate"]["commit"],
            "packages": [meta for _, meta in packages], "jointResolution": result,
        }
        (verified / "review.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
        shutil.copytree(verified, output)
    print(f"AUTO-MAS joint resolver confirmed: {len(result['retained'])} retained components and the review wheels")


if __name__ == "__main__":
    main()
