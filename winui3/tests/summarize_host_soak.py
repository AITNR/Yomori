"""Check a finished check_backend.py --local-soak log without touching live processes."""
import argparse
import json
import math
import re
import statistics
import sys
import uuid
from pathlib import Path


SAMPLE_FIELDS = {"cycle", "elapsed", "client_ns", "host", "retired", "viewers", "epoch"}
HOST_FIELDS = {"Id", "Start", "Threads", "HandleCount", "PrivateMemorySize64", "WorkingSet64"}


def _unique_object(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("duplicate JSON key in soak log")
    return result


def _record(line):
    try:
        row = json.loads(line.split(" ", 1)[1], object_pairs_hook=_unique_object)
    except RecursionError as error:
        raise ValueError("invalid JSON nesting in soak log") from error
    if not isinstance(row, dict):
        raise ValueError("expected a JSON object in soak log")
    return row


def _sample(line, pid):
    item = _record(line)
    host = item.get("host")
    if not isinstance(host, dict) or not SAMPLE_FIELDS <= item.keys() or not HOST_FIELDS <= host.keys():
        raise ValueError("missing sample or host fields")
    if pid is not None:
        if item.keys() != SAMPLE_FIELDS or host.keys() != HOST_FIELDS:
            raise ValueError("unexpected sample or host fields")
        if host["Id"] != pid:
            raise ValueError("sample host does not match second ready PID")
    if (type(item["cycle"]) is not int or type(item["viewers"]) is not int or
            type(item["elapsed"]) not in (int, float) or not isinstance(item["epoch"], str)):
        raise ValueError("invalid sample type")
    # The driver emits integer process counters, FILETIME and a nanosecond delta.
    # Reject values that cannot be represented by the 64-bit sources before computing medians.
    for value in (item["retired"], item["client_ns"], *(host[name] for name in HOST_FIELDS)):
        if type(value) is not int or not 0 < value < 2**63:
            raise ValueError("invalid process metric")
    return item


def summarize(lines, mode, *, trusted=None, head_sha=None):
    duration = {"smoke": 1, "8h": 28800}[mode]
    samples = []
    finished = False
    identity = None
    source = None
    pid = None
    for index, raw in enumerate(lines):
        line = raw.removesuffix("\n").removesuffix("\r")
        if index == 0 and line.startswith("SOAK_SOURCE "):
            if trusted is None or head_sha is None:
                raise ValueError("new soak logs require --trusted and --head-sha from outside the log")
            from prepare_host_soak import read_trust, source_record
            run, _, kit = read_trust(trusted, head_sha)
            source = dict(source_record(run, kit), mode=mode)
            if json.dumps(_record(line), sort_keys=True, allow_nan=False) != json.dumps(source, sort_keys=True):
                raise ValueError("soak source does not match trusted Actions records")
            continue
        if source is None:
            line = line.strip()
            if not line:
                continue
        elif index in (1, 2):
            # The first boot completes the wizard. Only the second host is sampled.
            ready = re.fullmatch(r"ready pid=([1-9][0-9]*) workers=0", line)
            if not ready:
                raise ValueError("missing or invalid ready line")
            if index == 2:
                pid = int(ready[1])
            continue
        if finished:
            raise ValueError("unexpected output after completion")
        if line.startswith("SOAK_SOURCE"):
            raise ValueError("expected exactly one source header on the first line")
        if line.startswith("PASS isolated reopen duration_seconds "):
            if line != f"PASS isolated reopen duration_seconds {duration}":
                raise ValueError("duration does not match requested run")
            finished = True
        elif line.startswith("SOAK_SAMPLE "):
            item = _sample(line, pid)
            host = item["host"]
            key = (host["Id"], host["Start"], uuid.UUID(item["epoch"]))
            identity = identity or key
            if identity != key or not key[2].int or item["retired"] == host["Id"]:
                raise ValueError("host identity changed or invalid worker")
            if item["cycle"] != len(samples) or item["viewers"] != 1 + len(samples) % 2:
                raise ValueError("missing or out-of-order cycle or incorrect viewer count")
            elapsed = item["elapsed"]
            if not 0 <= elapsed <= sys.float_info.max or (samples and elapsed <= samples[-1]["elapsed"]):
                raise ValueError("invalid elapsed time")
            if mode == "8h" and elapsed < item["cycle"] * 576:
                raise ValueError("cycle precedes scheduled sample")
            samples.append(item)
        elif source is not None:
            raise ValueError("unexpected output in sourced soak log")
    if not finished or len(samples) != 51 or samples[-1]["elapsed"] < duration:
        raise ValueError(f"incomplete {mode} run ({len(samples)}/51 samples, completion={finished})")
    if source is None and (trusted is not None or head_sha is not None):
        raise ValueError("legacy soak log has no source to verify")
    result = dict(mode=mode, samples=len(samples), host=identity[0], epoch=str(identity[2]), seconds=samples[-1]["elapsed"],
                  source=source, sourceStatus="matches-actions-records" if source else "legacy-unverified")
    for name in ("HandleCount", "Threads", "PrivateMemorySize64", "WorkingSet64", "client_ms"):
        values = [r["client_ns"] / 1e6 if name == "client_ms" else r["host"][name] for r in samples]
        result[name] = dict(first=values[0], last=values[-1], minimum=min(values), maximum=max(values),
                            p50=statistics.median(values), p95=sorted(values)[math.ceil(.95 * len(values)) - 1],
                            first10=statistics.median(values[:10]), last10=statistics.median(values[-10:]))
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", type=Path)
    parser.add_argument("mode", choices=("smoke", "8h"))
    parser.add_argument("--trusted", type=Path, help="independent GitHub run.json and artifacts.json for new logs")
    parser.add_argument("--head-sha", help="reviewed full commit SHA for new logs")
    args = parser.parse_args()
    try:
        with args.log.open(encoding="utf-8-sig") as stream:
            print(json.dumps(summarize(stream, args.mode, trusted=args.trusted, head_sha=args.head_sha), indent=2))
    except (OSError, KeyError, TypeError, ValueError, AttributeError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
