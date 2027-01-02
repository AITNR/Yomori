"""Check a finished check_backend.py --local-soak log without touching live processes."""
import argparse
import json
import math
import statistics
import uuid
from pathlib import Path


def summarize(lines, mode):
    duration = {"smoke": 1, "8h": 28800}[mode]
    samples = []
    finished = False
    identity = None
    for line in lines:
        line = line.strip()
        if not line:
            continue
        if finished:
            raise ValueError("unexpected output after completion")
        if line.startswith("PASS isolated reopen duration_seconds "):
            if line != f"PASS isolated reopen duration_seconds {duration}":
                raise ValueError("duration does not match requested run")
            finished = True
        elif line.startswith("SOAK_SAMPLE "):
            item = json.loads(line.split(" ", 1)[1])
            host = item["host"]
            key = (host["Id"], host["Start"], uuid.UUID(item["epoch"]))
            identity = identity or key
            if identity != key or not key[2].int or item["retired"] == host["Id"]:
                raise ValueError("host identity changed or invalid worker")
            if item["cycle"] != len(samples) or item["viewers"] != 1 + len(samples) % 2:
                raise ValueError("missing or out-of-order cycle or incorrect viewer count")
            elapsed = item["elapsed"]
            if not math.isfinite(elapsed) or elapsed < 0 or (samples and elapsed <= samples[-1]["elapsed"]):
                raise ValueError("invalid elapsed time")
            if mode == "8h" and elapsed < item["cycle"] * 576:
                raise ValueError("cycle precedes scheduled sample")
            for value in (host["Id"], host["Start"], item["retired"], item["client_ns"], host["HandleCount"],
                          host["Threads"], host["PrivateMemorySize64"], host["WorkingSet64"]):
                if type(value) is not int or value <= 0:
                    raise ValueError("invalid process metric")
            samples.append(item)
    if not finished or len(samples) != 51 or samples[-1]["elapsed"] < duration:
        raise ValueError(f"incomplete {mode} run ({len(samples)}/51 samples, completion={finished})")
    result = dict(mode=mode, samples=len(samples), host=identity[0], epoch=str(identity[2]), seconds=samples[-1]["elapsed"])
    for name in ("HandleCount", "Threads", "PrivateMemorySize64", "WorkingSet64", "client_ms"):
        values = [r["client_ns"] / 1e6 if name == "client_ms" else r["host"][name] for r in samples]
        result[name] = dict(first=values[0], last=values[-1], minimum=min(values), maximum=max(values),
                            p50=statistics.median(values), p95=sorted(values)[math.ceil(.95 * len(values)) - 1],
                            first10=statistics.median(values[:10]), last10=statistics.median(values[-10:]))
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", type=Path)
    parser.add_argument("mode", choices=("smoke", "8h"))
    args = parser.parse_args()
    try:
        with args.log.open(encoding="utf-8-sig") as stream:
            print(json.dumps(summarize(stream, args.mode), indent=2))
    except (OSError, KeyError, TypeError, ValueError) as error:
        parser.error(str(error))
