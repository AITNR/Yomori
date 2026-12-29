"""Reuse only complete, trusted main-push validations. A lookup failure is a cold run.

No Actions cache is an authority. The proof is an immutable GitHub artifact whose
originating run, attempt, workflow, job, real test steps, and payload are verified.
"""
import argparse
import datetime as dt
import hashlib
import json
import os
import platform
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
RULES = HERE / "ci_validation_inputs.json"

REPO = "AITNR/Yomori"
WORKFLOW = ".github/workflows/ci.yml"
PROTOCOL = 1
SEED_DAYS = 7
MIB = 1 << 20
PROJECT = Path("winui3/tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj")
CORE = Path("winui3/src/Yomori.Core/Yomori.Core.csproj")
RECORD = "validation-record.json"
JOB = {"adaptations": "校验脚本适配"}
HEAVY = {"adaptations": {"校验配置、客户端日志规则和图标"}}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def read_json(path):
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def sha(path):
    with Path(path).open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def packed_hash(obj):
    return hashlib.sha256(json.dumps(obj, sort_keys=True, ensure_ascii=True,
                                     separators=(",", ":")).encode("ascii")).hexdigest()


def command(*args, cwd=ROOT):
    return subprocess.check_output(args, cwd=cwd, timeout=90, stderr=subprocess.DEVNULL).decode("utf-8", "replace").strip()


def selected(path, kind, rules):
    ruleset = rules["shared"] + rules[kind]
    if any(path.startswith(rule) if rule.endswith(("/", "_")) else path == rule for rule in ruleset):
        return True
    parts = path.lower().split("/")
    return (parts[-1] in {"global.json", "nuget.config", "packages.lock.json", "directory.packages.props",
                          "directory.build.rsp", "msbuild.rsp", ".editorconfig", ".globalconfig"}
            or parts[-1].endswith((".props", ".targets", ".slnx")))


def is_core_reference(path):
    return bool(path) and path.replace("\\", "/") == Path(os.path.relpath(CORE, PROJECT.parent)).as_posix()


def core_inputs(root, tracked):
    # Only the self-contained SDK project using default source globs has been reviewed.
    require(CORE.as_posix() in tracked, "missing core project")
    core = ET.parse(root / CORE).getroot()
    require(core.tag == "Project" and core.attrib == {"Sdk": "Microsoft.NET.Sdk"}
            and len(core) == 1 and core[0].tag == "PropertyGroup" and not core[0].attrib
            and all(n.tag in {"TargetFramework", "Nullable", "ImplicitUsings"} and not n.attrib and len(n) == 0
                    for n in core[0]), "unreviewed core project inputs")
    return {p for p in tracked if p.startswith(CORE.parent.as_posix() + "/")}


def project_inputs(root, tracked):
    """Reject unknown item kinds/dynamic imports rather than guessing their file dependencies."""
    # Imported build logic can discover or generate arbitrary new inputs. Changes to the SDK
    # image and resolved packages are tracked; unreviewed repository imports disable reuse.
    parents = set(PROJECT.parents) | set(CORE.parents)
    for p in tracked:
        fp = Path(p)
        if fp.parent in parents and fp.name.lower() in {
            "directory.build.props", "directory.build.targets", "directory.packages.props",
            "directory.build.rsp", "msbuild.rsp", "directory.build.tasks"
        }:
            raise ValueError("unreviewed implicit build import")
    tree = ET.parse(root / PROJECT)
    known_props = {"OutputType", "TargetFramework", "ImplicitUsings", "Nullable", "EnableDefaultCompileItems",
                   "AllowUnsafeBlocks", "NoWarn"}
    require(tree.findtext(".//EnableDefaultCompileItems") == "false", "unknown default source inputs")
    for group in tree.getroot():
        require(group.tag in {"PropertyGroup", "ItemGroup"} and not group.attrib, "dynamic project structure")
        if group.tag == "PropertyGroup":
            require(all(n.tag in known_props and not n.attrib for n in group), "unreviewed project property")
    refs = set()
    for node in tree.iter():
        if node.tag == "Project":
            require(node.get("Sdk") == "Microsoft.NET.Sdk", "unknown test project SDK")
        if node.tag == "ProjectReference":
            require(set(node.attrib) == {"Include"} and len(node) == 0 and is_core_reference(node.get("Include")),
                    "new project reference requires review")
            refs.update(core_inputs(root, tracked))
            continue
        if node.tag in {"Import", "Target", "UsingTask", "Sdk"}:
            raise ValueError("new project input requires review")
        require(not any(a in node.attrib for a in ("Condition", "Exclude", "Update", "Remove")),
                "dynamic MSBuild selection")
        if "Include" not in node.attrib:
            continue
        if node.tag == "PackageReference":  # resolved package content hashes in project.assets.json
            continue
        require(node.tag in {"Compile", "EmbeddedResource", "None", "Content", "AdditionalFiles"},
                "new MSBuild item requires review")
        for pattern in node.attrib["Include"].split(";"):
            require(not re.search(r"[:$@%!?]", pattern), "dynamic MSBuild item")
            pattern = os.path.normpath(str(PROJECT.parent / pattern.replace("\\", "/"))).replace("\\", "/")
            require(not pattern.startswith(("../", "/")), "out-of-tree project input")
            # In MSBuild **/ matches zero or more directories. A single * stays in its directory.
            require("**" not in pattern.replace("**/", ""), "unsupported recursive MSBuild item")
            glob = re.escape(pattern.lower()).replace(r"\*\*/", "(?:.*/)?").replace(r"\*", "[^/]*")
            match = re.compile(glob).fullmatch
            matches = {p for p in tracked if match(p.lower())}
            require(matches or "*" in pattern, "missing project input")
            refs.update(matches)
    return refs


def source_identity(kind, root=ROOT):
    rules = read_json(root / RULES.relative_to(ROOT))
    raw = subprocess.check_output(["git", "ls-tree", "-rz", "HEAD"], cwd=root)
    tracked = {}
    for item in raw.split(b"\0"):
        if item:
            meta, name = item.split(b"\t", 1)
            mode, _type, oid = meta.decode().split(" ")
            tracked[name.decode("utf-8")] = (mode, oid)
    paths = {p for p in tracked if selected(p, kind, rules)}
    if kind == "adaptations":
        paths |= project_inputs(root, tracked)
    require(len(paths) > 8, "incomplete input inventory")
    result = []
    for p in sorted(paths):
        mode, oid = tracked[p]
        file = root / p
        require(mode in ("100644", "100755") and file.is_file() and not file.is_symlink(), "unexpected input type")
        result.append((p, mode, oid, sha(file)))
    # Rules themselves identify optional paths (absence/addition is represented in the list).
    return packed_hash([rules["schema"], result])


def has_library_identity(library):
    if library.get("type") == "project":
        return is_core_reference(library.get("msbuildProject"))
    return library.get("type") == "package" and bool(library.get("sha512"))


def tool_identity(kind):
    require(kind in JOB, "unsupported validation kind")
    e = os.environ
    for key in ("RUNNER_OS", "RUNNER_ARCH", "VALIDATION_HOST", "ImageOS", "ImageVersion"):
        require(e.get(key, "").strip(), "missing hosted image identity")
    require((e["RUNNER_OS"], e["RUNNER_ARCH"], e["VALIDATION_HOST"]) ==
            ("Windows", "X64", "github-hosted"), "unsupported hosted runner")
    data = {k: e[k] for k in ("RUNNER_OS", "RUNNER_ARCH", "VALIDATION_HOST", "ImageOS", "ImageVersion")}
    data.update(os_version=platform.version(), python=sys.version, executable=sha(sys.executable),
                git=command("git", "--version"))
    # Resolve NuGet for THIS environment. A mutable transitive resolution cannot reuse older results.
    assets = read_json(ROOT / PROJECT.parent / "obj/project.assets.json")
    libs = assets["libraries"]
    require(libs and all(has_library_identity(v) for v in libs.values()),
            "incomplete NuGet content identities")
    data.update(dotnet=command("dotnet", "--version"), runtimes=command("dotnet", "--list-runtimes"),
                sdks=command("dotnet", "--list-sdks"), packages=libs, targets=assets["targets"])
    return packed_hash(data)


def eligible(env, kind):
    require(kind in JOB, "unsupported validation kind")
    return (env.get("GITHUB_REPOSITORY") == REPO and env.get("GITHUB_REF") == "refs/heads/main"
            and env.get("GITHUB_EVENT_NAME") == "push" and env.get("GITHUB_RUN_ATTEMPT") == "1"
            and env.get("GITHUB_WORKFLOW_REF") == f"{REPO}/{WORKFLOW}@refs/heads/main"
            and env.get("REUSE_ALLOWED") == "true"
            and env.get("DISABLE_VALIDATION_REUSE", "").strip().lower() in {"", "0", "false", "off", "no"})


def positive(value):
    return type(value) is int and value > 0


def proof_name(kind, key):
    require(kind in JOB and re.fullmatch("[0-9a-f]{64}", key), "invalid proof key")
    return f"validation-v{PROTOCOL}-{kind}-{key}"


def digest_value(value):
    require(isinstance(value, str) and re.fullmatch(r"sha256:[0-9a-f]{64}", value), "missing GitHub artifact digest")
    return value.split(":")[1]


def same_origin(art, run_id, sha_value, repo_id):
    origin = art.get("workflow_run") or {}
    return (origin.get("id") == run_id and origin.get("head_sha") == sha_value
            and origin.get("head_branch") == "main" and origin.get("repository_id") == repo_id
            and origin.get("head_repository_id") == repo_id and art.get("expired") is False)


def validate_run(run, env):
    now = dt.datetime.now(dt.timezone.utc)
    started = dt.datetime.fromisoformat(run["created_at"].replace("Z", "+00:00"))
    rid = int(env["GITHUB_REPOSITORY_ID"])
    require(run["id"] != int(env["GITHUB_RUN_ID"]) and positive(run["id"]) and run["run_attempt"] == 1
            and run["event"] == "push" and run["status"] == "completed" and run["conclusion"] == "success"
            and run["path"] == WORKFLOW and run["head_branch"] == "main" and re.fullmatch("[0-9a-f]{40}", run["head_sha"])
            and run["repository"]["id"] == rid and run["head_repository"]["id"] == rid
            and dt.timedelta() <= now - started < dt.timedelta(days=SEED_DAYS), "source is not a fresh successful main run")


def validated_job(kind, jobs):
    return any(j["name"].split(" / ")[-1] == JOB[kind] and j["status"] == "completed" and j["conclusion"] == "success"
               and HEAVY[kind] | {"保存完整验证证明"} <=
               {s["name"] for s in j.get("steps", []) if s.get("conclusion") == "success"} for j in jobs)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class Actions:
    """Token goes exclusively to the GitHub API. Signed download URLs are never logged."""
    def __init__(self, token):
        self.token = token
        self.opener = urllib.request.build_opener(NoRedirect)

    def request(self, path):
        url = f"https://api.github.com/repos/{REPO}/actions/{path}"
        req = urllib.request.Request(url, headers={"Authorization": f"Bearer {self.token}",
                    "Accept": "application/vnd.github+json", "X-GitHub-Api-Version": "2022-11-28"})
        return self.opener.open(req, timeout=15)

    def get(self, path):
        with self.request(path) as f:
            return json.loads(f.read(4*MIB+1))

    def download(self, art, dest, cap):
        expected = digest_value(art["digest"])
        require(positive(art["id"]) and 0 < art["size_in_bytes"] <= cap, "artifact is too large")
        try:
            stream = self.request(f"artifacts/{art['id']}/zip")
        except urllib.error.HTTPError as exc:
            if exc.code != 302:
                raise
            url = exc.headers["Location"]
            require(urllib.parse.urlsplit(url).scheme == "https", "no insecure artifact downloads")
            # GitHub documents a 302 for this endpoint. No auth on the object-store request.
            stream = self.opener.open(url, timeout=45)
        h = hashlib.sha256()
        size = 0
        with stream, dest.open("xb") as out:
            while chunk := stream.read(MIB):
                size += len(chunk)
                require(size <= cap, "oversize artifact stream")
                out.write(chunk)
                h.update(chunk)
        require(h.hexdigest() == expected and size == art["size_in_bytes"], "artifact size/digest mismatch")


def unpack_receipt(file, dest):
    with zipfile.ZipFile(file) as z:
        members = z.infolist()
        require(len(members) == 1, "bad artifact membership")
        require(sum(i.file_size for i in members) <= MIB, "artifact expands too large")
        for i in members:
            require(i.filename == RECORD and not i.is_dir() and not stat.S_ISLNK(i.external_attr >> 16),
                    "unexpected artifact entry")
        for i in members:
            with z.open(i) as src, (dest / i.filename).open("xb") as out:
                shutil.copyfileobj(src, out, MIB)


def restore(api, kind, key, env):
    name = proof_name(kind, key)
    started = time.monotonic()
    # Bind access to the actual caller run before trusting any seed.
    current = api.get(f"runs/{int(env['GITHUB_RUN_ID'])}")
    require(current["id"] == int(env["GITHUB_RUN_ID"]) and current["path"] == WORKFLOW
            and current["event"] == "push" and current["head_branch"] == "main" and current["run_attempt"] == 1
            and current["head_sha"] == env["GITHUB_SHA"]
            and current["head_repository"]["id"] == current["repository"]["id"] == int(env["GITHUB_REPOSITORY_ID"]),
            "current run is not the trusted CI push")
    arts = api.get(f"artifacts?name={name}&per_page=5")["artifacts"]
    for art in arts:
        # Miss fast instead of letting an index full of stale or deleted proofs slow the build.
        if time.monotonic() - started > 30:
            break
        try:
            if art["name"] != name or art["expired"]:
                continue
            with tempfile.TemporaryDirectory(dir=env["RUNNER_TEMP"]) as temp:
                stage = Path(temp)
                run_id = art["workflow_run"]["id"]
                require(positive(run_id), "bad source run")
                run = api.get(f"runs/{run_id}")
                validate_run(run, env)
                repo_id = int(env["GITHUB_REPOSITORY_ID"])
                sha_value = run["head_sha"]
                require(same_origin(art, run_id, sha_value, repo_id), "wrong receipt origin")
                jobs = api.get(f"runs/{run_id}/attempts/1/jobs?per_page=100")["jobs"]
                require(validated_job(kind, jobs), "source validation did not fully run")
                api.download(art, stage/"receipt.zip", MIB)
                unpack_receipt(stage/"receipt.zip", stage)
                proof = read_json(stage/RECORD)
                require(all(proof.get(k) == v for k,v in {
                    "schema":PROTOCOL,"kind":kind,"key":key,"run":run_id,"attempt":1,"sha":sha_value
                }.items()), "proof does not match")
                return run_id
        except Exception as exc:
            print(f"Rejected validation evidence ({type(exc).__name__}); trying next candidate.")
    return None


def output(k, v):
    require(not any(c in str(v) for c in "\r\n"), "invalid step output")
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf8") as out:
        out.write(f"{k}={v}\n")


def note(msg):
    print(msg)
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf8") as f:
            f.write(msg + "\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=["probe","record"])
    parser.add_argument("kind", choices=sorted(JOB))
    args = parser.parse_args()
    e, kind = os.environ, args.kind
    if not eligible(e, kind):
        note(f"{kind}: full validation (not eligible for reuse).")
        return
    if args.operation == "probe":
        start = time.monotonic()
        try:
            key = packed_hash([PROTOCOL, kind, source_identity(kind), tool_identity(kind)])
            output("key", key)
            if e.get("FORCE_FRESH") != "false":
                note("adaptations: full validation (changed adaptation data or unknown base).")
                return
            run = restore(Actions(e["GH_TOKEN"]), kind, key, e)
        except Exception as exc:
            note(f"{kind}: full validation; lookup unavailable ({type(exc).__name__}).")
            return
        # Fail closed: no hit output until all checks and the local handoff succeed.
        if run:
            output("hit","true")
            note(f"{kind}: reused full validation from [run {run}](https://github.com/{REPO}/actions/runs/{run}); "
                 f"lookup/restore/validation: {time.monotonic()-start:.1f}s.")
        else:
            note(f"{kind}: full validation (no matching trusted seed; lookup {time.monotonic()-start:.1f}s).")
    else:
        key = e["VALIDATION_KEY"]
        proof_name(kind, key)
        proof = dict(schema=PROTOCOL,kind=kind,key=key,run=int(e["GITHUB_RUN_ID"]),
                     attempt=int(e["GITHUB_RUN_ATTEMPT"]),sha=e["GITHUB_SHA"])
        dest = Path(e["RUNNER_TEMP"])/RECORD
        dest.write_text(json.dumps(proof,sort_keys=True),encoding="utf8")
        output("written", "true")


if __name__ == "__main__":
    main()
