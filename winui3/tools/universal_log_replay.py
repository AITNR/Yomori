"""Replay continuous runs. Set observed_start on the first row only when the boundary is known at runtime."""

import argparse
from collections import Counter, deque
from dataclasses import dataclass, field, replace
from hashlib import sha256
import json
from pathlib import Path
from time import perf_counter

import numpy as np

from universal_log_experiment import LABELS, MAX_HISTORY, Message, Model, clean, metrics, read_rows, read_run_context, softmax, template


@dataclass(slots=True)
class Run:
    task: str
    observed_start: bool
    last_line: int = 0
    messages: int = 0
    history: deque = field(default_factory=lambda: deque(maxlen=MAX_HISTORY))


def read_stream(path):
    runs = {}
    records = []
    for raw in path.read_text(encoding="utf-8-sig").splitlines():
        event = json.loads(raw)
        key = tuple(event[name] for name in ("source", "family", "snapshot", "run"))
        if any(not isinstance(value, str) or not value for value in key):
            raise ValueError("Each entry requires a source, family, snapshot and observed run")
        line = event["line"]
        if type(line) is not int or line < 1:
            raise ValueError("Log line numbers must be positive integers")
        uncertain = event.get("uncertain", False)
        if type(uncertain) is not bool:
            raise ValueError("Invalid uncertain marker")
        run = runs.get(key)
        if "observed_start" in event and (run is not None or type(event["observed_start"]) is not bool):
            raise ValueError("An observed start flag must be a boolean on the first row of a run")
        if run is None:
            name = read_run_context({"position": "opening", "task": event.get("task", "")}).task
            run = runs[key] = Run(name, event.get("observed_start", False))
        elif "task" in event and read_run_context({"position": "ongoing", "task": event["task"]}).task != run.task:
            raise ValueError("Configured task changed during a run")
        if run.last_line:
            if line <= run.last_line:
                raise ValueError("Lines must be in order within each run")
            if line != run.last_line + 1:
                run.history.clear()
                run.messages = max(run.messages, 2)
        run.last_line = line
        text = clean(event["text"])
        if not text:
            if event["label"] != "other":
                raise ValueError("A blank line cannot represent a task event")
            continue

        position = "opening" if run.messages < 2 else "ongoing"
        # Context advances after the prediction. Labels and future lines never enter the input.
        context = read_run_context({"position": position, "task": run.task}) if run.observed_start else None
        row = Message(text, tuple(message for _, message in run.history), LABELS.index(event["label"]), *key[:3], context)
        records.append((key, line, uncertain, row))
        run.messages += 1
        if text != "<stack frame>":
            shape = template(text)
            if run.history and run.history[-1][0] == shape:
                run.history.pop()
            run.history.append((shape, text))
    if not records:
        raise ValueError("No nonempty log messages")
    return records


def export_training(records, path):
    with path.open("w", encoding="utf-8") as output:
        for key, line, uncertain, row in records:
            if uncertain:
                continue
            event = {
                "source": row.source, "family": row.family, "snapshot": row.snapshot, "run": key[3], "line": line,
                "text": row.text, "context": row.context, "label": LABELS[row.label],
            }
            if row.run_context:
                event["run_context"] = {"position": row.run_context.position, "task": row.run_context.task}
            output.write(json.dumps(event, ensure_ascii=False) + "\n")


def score(model, records, ignore_run_context=False):
    rows = [replace(row, run_context=None) if ignore_run_context else row for _, _, _, row in records]
    unique = {}
    for row in rows:
        key = (row.text, row.context, row.run_context)
        if key not in unique:
            unique[key] = (len(unique), row)
    indexes = [unique[(row.text, row.context, row.run_context)][0] for row in rows]
    started = perf_counter()
    logits = model.scores([row for _, row in unique.values()])
    inference_seconds = perf_counter() - started
    if logits.shape != (len(unique), len(LABELS)) or not np.isfinite(logits).all():
        raise ValueError("The model returned invalid logits")
    probabilities = softmax(logits)[indexes]
    predicted = probabilities.argmax(axis=1)
    accepted = (predicted != 0) & (probabilities.max(axis=1) >= model.thresholds[predicted])
    gold = np.array([row.label for row in rows])
    certain = np.array([not uncertain for _, _, uncertain, _ in records])
    if not certain.any():
        raise ValueError("No scored log messages")
    false_events = accepted & certain & (predicted != gold)
    per_run = {}
    for index, (key, _, uncertain, row) in enumerate(records):
        counts = per_run.setdefault(key, Counter())
        if uncertain:
            counts["uncertain"] += 1
            continue
        counts["rows"] += 1
        if row.label:
            counts[f"actual_{LABELS[row.label]}"] += 1
        if accepted[index]:
            label = LABELS[predicted[index]]
            counts[f"displayed_{label}"] += 1
            counts[f"{'false' if false_events[index] else 'correct'}_{label}"] += 1
    # Some sources report the same terminal outcome on multiple lines.
    terminal_runs = missed_terminal_runs = repeated_terminal_runs = 0
    for counts in per_run.values():
        actual = counts["actual_complete"] + counts["actual_failure"]
        correct = counts["correct_complete"] + counts["correct_failure"]
        displayed = counts["displayed_complete"] + counts["displayed_failure"]
        terminal_runs += actual > 0
        missed_terminal_runs += actual > 0 and not correct
        repeated_terminal_runs += displayed > 1
    families = {key[1] for key, _, _, _ in records}
    by_family = {}
    for family in sorted(families):
        selected = certain & np.array([key[1] == family for key, *_ in records])
        if selected.any():
            by_family[family] = metrics(gold[selected], probabilities[selected], model.thresholds)
    return {
        "aggregate": metrics(gold[certain], probabilities[certain], model.thresholds),
        "raw_argmax": metrics(gold[certain], probabilities[certain], np.zeros(len(LABELS))),
        "by_family": by_family,
        "rows_with_run_context": sum(row.run_context is not None for row in rows),
        "unique_inference_inputs": len(unique),
        "mean_inference_ms_per_unique_input": inference_seconds * 1000 / len(unique),
        "false_events_per_100_lines": float(false_events.sum() * 100 / certain.sum()),
        "false_terminal_events": int((false_events & np.isin(predicted, (3, 4))).sum()),
        "terminal_runs": terminal_runs,
        "missed_terminal_runs": missed_terminal_runs,
        "repeated_terminal_runs": repeated_terminal_runs,
        "runs": [{"family": key[1], "run_number": number, **counts}
                 for number, (key, counts) in enumerate(per_run.items(), 1)],
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--stream", type=Path, required=True)
    parser.add_argument("--model", type=Path, nargs="*")
    parser.add_argument("--exclude", type=Path, nargs="*", default=[])
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    records = read_stream(args.stream)
    if not args.model:
        export_training(records, args.out)
        print(json.dumps({"records": len(records), "runs": len({key for key, *_ in records})}))
        return
    prior_families, prior_snapshots = set(), set()
    prior_signatures = set()
    for path in args.exclude:
        for row in read_rows(path, "real"):
            prior_families.add(row.family.casefold())
            prior_families.add(row.source.casefold())
            prior_snapshots.add(row.snapshot)
            if row.context:
                prior_signatures.add(row.signature)
    if any(key[0].casefold() in prior_families or key[1].casefold() in prior_families or key[2] in prior_snapshots
           for key, *_ in records):
        raise ValueError("Held-out runs share a source family or snapshot with fitting or tuning data")
    signature_overlaps = [(uncertain, row.label) for _, _, uncertain, row in records
                          if row.signature in prior_signatures]
    if any(label and not uncertain for uncertain, label in signature_overlaps):
        raise ValueError("A scored task event repeats a fitting or tuning text-and-history signature")
    report = {"stream_sha256": sha256(args.stream.read_bytes()).hexdigest(),
              "shared_non_event_signatures": sum(not label for _, label in signature_overlaps), "models": []}
    for path in args.model:
        model = Model(path)
        entry = {"sha256": sha256(path.read_bytes()).hexdigest(), "package": path.parent.name,
                 "as_packaged": score(model, records)}
        observed = [record for record in records if record[3].run_context is not None]
        if observed and getattr(getattr(model, "encoder", None), "use_run_context", False):
            entry["observed_runs_with_context"] = score(model, observed)
            entry["observed_runs_without_context"] = score(model, observed, ignore_run_context=True)
        report["models"].append(entry)
        print(json.dumps({"package": entry["package"], "aggregate": entry["as_packaged"]["aggregate"]}), flush=True)
    args.out.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
