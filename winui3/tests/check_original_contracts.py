"""Run the original WinUI contract checks only on the hosted split-branch push."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys


ROOT = Path(__file__).resolve().parents[2]
RUNNER_PASS = "PASS calendar V2 MCP task isolation and backup/restore"
GOLDEN = [
    "auth_vectors_match_c_sharp",
    "golden_samples_roundtrip_byte_for_byte",
    "malformed_frames_are_rejected",
    "slug_matches_controller_normalization",
]


def require(condition, label):
    if not condition:
        raise ValueError(label)


def validate_evidence(record, identity):
    """Verify the small report against the independently obtained Actions identity."""
    require(type(record) is dict and set(record) == {
        "schema", "runId", "attempt", "headSha", "modularTests", "calendarAssertions",
        "runner", "goldenTests",
    }, "contracts-fields")
    for key in ("schema", "runId", "attempt", "modularTests", "calendarAssertions"):
        require(type(record[key]) is int and record[key] > 0, "contracts-" + key)
    require(record["schema"] == 1 and type(record["headSha"]) is str and
            re.fullmatch(r"[0-9a-f]{40}", record["headSha"]), "contracts-source")
    for key in ("runId", "attempt", "headSha"):
        require(type(identity.get(key)) is type(record[key]) and record[key] == identity[key],
                "contracts-source-" + key)
    require(record["runner"] == RUNNER_PASS and record["goldenTests"] == GOLDEN, "contracts-results")
    return record


def modular_count(output):
    # unittest writes its own progress, count and outcome to stderr. Plain OK excludes skips.
    progress = sum(len(row) for row in output.splitlines() if re.fullmatch(r"\.+", row))
    summary = re.search(r"^Ran ([1-9]\d*) tests? in \d+(?:\.\d+)?s\n\nOK\n?\Z", output, re.MULTILINE)
    require(summary and progress == int(summary[1]), "modular-results")
    return progress


def calendar_count(output):
    lines = output.splitlines()
    passes = sum(line.startswith("PASS ") and bool(line[5:].strip()) for line in lines)
    summaries = [line for line in lines if line.startswith("全部通过：")]
    require(passes > 0 and summaries == [f"全部通过：{passes} 项回归检查"] and lines[-1] == summaries[0],
            "calendar-results")
    return passes


def runner_result(output):
    lines = output.splitlines()
    require(lines.count(RUNNER_PASS) == 1 and lines[-1] == RUNNER_PASS, "runner-calendar-v2")
    return lines[-1]


def golden_results(output):
    # Only libtest stdout, never Cargo's status lines, a source scan or a --list result.
    lines = [line for line in output.splitlines() if line]
    require(len(lines) == 6 and lines[0] == "running 4 tests" and re.fullmatch(
        r"test result: ok\. 4 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in \d+(?:\.\d+)?s",
        lines[-1]), "golden-summary")
    names = sorted(re.findall(r"^test (\w+) \.\.\. ok$", output, re.MULTILINE))
    require(names == GOLDEN, "golden-names")
    return names


def run(*args, stderr=False):
    print("+", "python" if args[0] == sys.executable else args[0], *args[1:], flush=True)
    result = subprocess.run(args, cwd=ROOT, capture_output=True, encoding="utf-8", errors="replace")
    if result.returncode:
        # Keep private fixture values and source excerpts out of the report and console.
        codes = sorted(set(re.findall(r"\berror[ :\[]+([A-Z]+\d+)\b", result.stdout + result.stderr)))
        raise ValueError(f"command failed (exit {result.returncode}) {' '.join(codes)}")
    return result.stderr if stderr else result.stdout


def main():
    env = os.environ
    require(env.get("GITHUB_ACTIONS") == "true" and env.get("RUNNER_ENVIRONMENT") == "github-hosted"
            and env.get("GITHUB_JOB") == "original-contracts" and env.get("GITHUB_EVENT_NAME") == "push"
            and re.fullmatch(r"refs/heads/codex/host-split-[^/]+", env.get("GITHUB_REF", "")),
            "hosted-split-push-required")
    sha = env["GITHUB_SHA"]
    require(re.fullmatch(r"[0-9a-f]{40}", sha) and run("git", "rev-parse", "HEAD").strip() == sha,
            "contracts-checkout")
    identity = dict(runId=int(env["GITHUB_RUN_ID"]), attempt=int(env["GITHUB_RUN_ATTEMPT"]), headSha=sha)
    print(f"run={identity['runId']} attempt={identity['attempt']} sha={sha}", flush=True)
    modular = modular_count(run(sys.executable, "-X", "utf8", "-B", "-m", "unittest", "discover",
                                "-s", "winui3/tests", "-p", "test_modular_*.py", stderr=True))
    print(f"PASS test_modular_*.py ({modular} tests)")
    calendar = calendar_count(run("dotnet", "run", "--project", "winui3/tests/CalendarV2Checks/CalendarV2Checks.csproj",
                                  "--configuration", "Release"))
    print(f"PASS CalendarV2Checks ({calendar} assertions)")
    runner = runner_result(run("dotnet", "run", "--project", "winui3/tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj",
                               "--configuration", "Release", "--", "--calendar-v2"))
    print(runner)
    golden = golden_results(run("cargo", "test", "--locked", "--manifest-path", "winui3/agent-rs/Cargo.toml",
                                "--test", "golden", "--", "--format", "pretty", "--color", "never"))
    print(f"PASS golden ({len(golden)} tests): {', '.join(golden)}")
    require(run("git", "rev-parse", "HEAD").strip() == sha, "contracts-head-changed")
    record = validate_evidence(dict(identity, schema=1, modularTests=modular, calendarAssertions=calendar,
                                    runner=runner, goldenTests=golden), identity)
    with (Path(env["RUNNER_TEMP"]) / "original-contracts.json").open("x", encoding="utf-8") as report:
        json.dump(record, report, sort_keys=True)


if __name__ == "__main__":
    main()
