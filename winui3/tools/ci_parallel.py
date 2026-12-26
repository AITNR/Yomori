"""Run the three independent Windows build lanes on the same Actions runner."""
from __future__ import annotations

import concurrent.futures
import os
from pathlib import Path
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[2]
LANES = ("host", "agent", "checks")


def run_lane(name: str) -> tuple[int, float]:
    script = Path(__file__).with_name(f"ci_{name}.ps1")
    start = time.monotonic()
    # Keep native stdout and stderr in order per lane. Stream output instead of
    # buffering entire builds; no command string or user-controlled script path.
    with subprocess.Popen(
        ["pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-File", str(script)],
        cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
        encoding="utf-8", errors="replace",
    ) as process:
        for line in process.stdout:
            print(f"[{name}] {line}", end="", flush=True)
        return process.wait(), time.monotonic() - start


def main() -> int:
    start = time.monotonic()
    rows = ["| Build lane | Seconds | Exit |", "|---|---:|---:|"]
    failed = False
    with concurrent.futures.ThreadPoolExecutor(max_workers=len(LANES)) as executor:
        tasks = {executor.submit(run_lane, lane): lane for lane in LANES}
        for task in concurrent.futures.as_completed(tasks):
            lane = tasks[task]
            try:
                code, elapsed = task.result()
            except OSError as error:
                print(f"[{lane}] {error}", file=sys.stderr)
                code, elapsed = 1, time.monotonic() - start
            if code != 0:
                failed = True
                print(f"::error::{lane} build lane failed (exit {code})", flush=True)
            rows.append(f"| {lane} | {elapsed:.1f} | {code} |")
    rows.append(f"| Wall time | {time.monotonic() - start:.1f} | {int(failed)} |")
    report = "\n".join(rows) + "\n"
    print(report)
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(summary, "a", encoding="utf-8") as stream:
            stream.write(report)
    return int(failed)


if __name__ == "__main__":
    sys.exit(main())
