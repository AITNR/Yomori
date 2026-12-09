"""Train and replay a CPU-only BetterGI log classifier on local log snapshots.

Requires Python 3.10 or later. Training uses NumPy. Replay and the Windows
memory probe use the standard library. Neither the model nor the aggregate
metrics contain source log text.
"""

import argparse
from array import array
from collections import Counter
import ctypes
from dataclasses import dataclass
import hashlib
import json
import math
from pathlib import Path
import random
import re
import struct
import sys
from time import perf_counter
from zlib import crc32


LABELS = ("other", "start", "progress", "complete", "failure")
FEATURE_COUNT = 65_536
MODEL_MAGIC = b"YBGI\x01"
HEADER = re.compile(r"^\[\d{2}:\d{2}:\d{2}\.\d{3}\]\s+\[([A-Z]{3})\]\s+\[([^\]]+)\]\s+(\S+)\s*$")
FILE_NAME = re.compile(r"better-genshin-impact(\d{8})\.log")
PRIVATE_FIELDS = re.compile(
    r'https?://\S+|[A-Za-z]:\\[^\r\n"“”]*|["“][^"”]+["”]|'
    r'[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}', re.IGNORECASE,
)
NUMBER = re.compile(r"\d+(?:\.\d+)?")
WHITESPACE = re.compile(r"\s+")

# The task boundaries are the corresponding subset of BetterGIGrammar and
# BetterGILogAdapter.TryEmitBoundary. This replay does not simulate rendering.
START = re.compile(r'^→\s*(?:"任务启动！"|开始执行(?:JS脚本|地图追踪任务)\s*[:：]\s*".+?")\s*$')
ONE_DRAGON = re.compile(r"^一条龙任务执行\s*[:：]\s*\d+\s*/\s*\d+$")
PROGRESS = re.compile(r'^(?:配置组任务执行\s*[:：]\s*\d+\s*/\s*\d+|配置组\s*".+?"\s*加载完成[，,]\s*共\s*\d+\s*个脚本[，,]\s*开始执行)$')
COMPLETE = re.compile(r'^(?:→\s*"任务结束"|配置组\s*".+?"\s*执行结束|→\s*脚本执行结束\s*[:：]\s*".+?"\s*[，,]\s*耗时\s*[:：]\s*.+?)\s*$')

EXTRA_START = re.compile(r'^(?:开始执行原神每日委托识别脚本|执行最近的脚本\s*[:：].+|→\s*".+?"\s*开始)$')
EXTRA_COMPLETE = re.compile(r'^(?:路径追踪脚本执行完成|一条龙和配置组任务结束|脚本执行完成[，,]总耗时\s*[:：].+|→\s*".+?"\s*结束)$')
SCRIPT_FAILURE = re.compile(r'^(?:执行脚本时发生异常\s*[:：].+|此追踪脚本未正常走完[！!]?|委托\s*".+?"\s*重试\s*\d+\s*次后仍未完成[，,]\s*跳过该委托)$')


@dataclass(frozen=True, slots=True)
class Group:
    line: int
    level: str
    module: str
    body: str
    previous: str


def normalize(body):
    return WHITESPACE.sub(" ", NUMBER.sub("#", PRIVATE_FIELDS.sub("¤", body))).strip().lower()[:192]


def read_snapshot(path, recorded_size=None):
    with path.open("rb") as source:
        size = recorded_size if recorded_size is not None else source.seek(0, 2)
        source.seek(0)
        data = source.read(size)
    if len(data) != size:
        raise ValueError(f"Log truncated during snapshot: {path.name}")
    text = data.decode("utf-8-sig", errors="replace")
    groups = []
    header = None
    previous = ""
    context = None
    # Match the adapter's header-to-body grouping. Classify the first body
    # line only, as the adapter does before forwarding continuation lines.
    for line_number, raw in enumerate(text.splitlines(), 1):
        match = HEADER.fullmatch(raw)
        if match:
            header = match.groups()
        elif header is not None and raw.strip():
            level, new_context, module = header
            if context != new_context:
                previous = ""
                context = new_context
            body = raw.rstrip()
            groups.append(Group(line_number, level, module.rsplit(".", 1)[-1], body, previous))
            previous = normalize(body)[:96]
            header = None
    if not groups:
        raise ValueError(f"No BetterGI log groups in {path.name}")
    return groups, {"file": path.name, "bytes": size, "sha256": hashlib.sha256(data).hexdigest(), "groups": len(groups)}


def legacy_label(group):
    body = group.body
    if START.fullmatch(body) or ONE_DRAGON.fullmatch(body):
        return "start"
    if PROGRESS.fullmatch(body):
        return "progress"
    if COMPLETE.fullmatch(body):
        return "complete"
    return "failure" if group.level == "ERR" else "other"


def weak_label(group):
    label = legacy_label(group)
    if label in {"start", "progress", "complete"}:
        return label
    if SCRIPT_FAILURE.fullmatch(group.body):
        return "failure"
    if group.level == "INF":
        if EXTRA_START.fullmatch(group.body):
            return "start"
        if EXTRA_COMPLETE.fullmatch(group.body):
            return "complete"
    return "other"


def feature_ids(group):
    tokens = ["level:" + group.level, "module:" + group.module]
    for prefix, body, sizes in (("b", normalize(group.body), (2, 3, 4)), ("p", group.previous, (3,))):
        if body:
            text = "^" + body + "$"
            for size in sizes:
                tokens.extend(prefix + text[i:i + size] for i in range(len(text) - size + 1))
    return sorted({crc32(token.encode("utf-8")) % FEATURE_COUNT for token in tokens})


def template_key(group):
    return group.level, group.module, normalize(group.body)


def load_model(path):
    with path.open("rb") as source:
        if source.read(len(MODEL_MAGIC)) != MODEL_MAGIC:
            raise ValueError("Unrecognized BetterGI model format")
        thresholds = dict(zip(LABELS, struct.unpack("<5f", source.read(20)), strict=True))
        values = array("f")
        values.fromfile(source, (FEATURE_COUNT + 1) * len(LABELS))
        if source.read(1):
            raise ValueError("Unexpected data after model weights")
    if sys.byteorder != "little":
        values.byteswap()
    return values, thresholds


def predict(group, values):
    scores = list(values[-len(LABELS):])
    features = feature_ids(group)
    scale = 1.0 / math.sqrt(len(features))
    for feature in features:
        offset = feature * len(LABELS)
        for index in range(len(LABELS)):
            scores[index] += values[offset + index] * scale
    top = max(range(len(LABELS)), key=scores.__getitem__)
    confidence = 1 / sum(math.exp(score - scores[top]) for score in scores)
    return LABELS[top], confidence


def dated_logs(directory):
    return [(match[1], path) for path in sorted(directory.glob("*.log")) if (match := FILE_NAME.fullmatch(path.name))]


def write_json(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def train(args):
    import numpy as np

    paths = [path for date, path in dated_logs(args.logs) if date < args.before]
    if len(paths) < 3:
        raise ValueError("Training requires at least three dated logs before the cutoff")
    args.out.mkdir(parents=True, exist_ok=True)
    rng = random.Random(17)
    training = []
    examples = Counter()
    manifest = []
    for path in paths[:-1]:
        groups, source = read_snapshot(path)
        manifest.append(source)
        for group in groups:
            label = weak_label(group)
            key = (label, *template_key(group))
            if examples[key] < 12:
                training.append((feature_ids(group), LABELS.index(label)))
                examples[key] += 1
    counts = Counter(index for _, index in training)
    if min(counts.get(index, 0) for index in range(len(LABELS))) < 5:
        raise ValueError("Need at least five labeled training groups per class")
    weights = np.zeros((FEATURE_COUNT + 1, len(LABELS)), dtype=np.float32)
    for epoch in range(16):
        rng.shuffle(training)
        for features, index in training:
            scale = 1.0 / math.sqrt(len(features))
            rows = weights[features]
            scores = rows.sum(axis=0) * scale + weights[-1]
            probabilities = np.exp(scores - scores.max())
            gradient = probabilities / probabilities.sum()
            gradient[index] -= 1
            balance = min(5.0, math.sqrt(counts[0] / counts[index]))
            gradient *= balance * (0.2 / math.sqrt(1 + epoch))
            weights[features] = rows * 0.9999 - gradient * scale
            weights[-1] -= gradient
    calibration, calibration_source = read_snapshot(paths[-1])
    values = array("f", weights.ravel())
    scored = [
        (weak_label(group), *predict(group, values))
        for group in calibration
        if legacy_label(group) == "other" and group.level not in {"WRN", "ERR"}
    ]
    thresholds = dict.fromkeys(LABELS, 1.1)
    evidence = {}
    for label in LABELS[1:]:
        for cutoff in (0.50, 0.60, 0.70, 0.80, 0.90, 0.95, 0.98):
            predictions = [expected for expected, predicted, score in scored if predicted == label and score >= cutoff]
            correct = predictions.count(label)
            if correct >= 5 and correct / len(predictions) >= 0.98:
                thresholds[label] = cutoff
                evidence[label] = {"predictions": len(predictions), "correct": correct}
                break
    model = args.out / "bettergi-log-model.bin"
    with model.open("wb") as output:
        output.write(MODEL_MAGIC)
        output.write(struct.pack("<5f", *thresholds.values()))
        output.write(weights.astype("<f4", copy=False).tobytes())
    summary = {
        "training_snapshots": manifest,
        "calibration_snapshot": calibration_source,
        "fit_counts": {name: counts[index] for index, name in enumerate(LABELS)},
        "thresholds": thresholds,
        "threshold_evidence": evidence,
        "model_bytes": model.stat().st_size,
        "model_sha256": hashlib.sha256(model.read_bytes()).hexdigest(),
    }
    write_json(args.out / "training.json", summary)
    print(json.dumps({key: summary[key] for key in ("fit_counts", "thresholds", "threshold_evidence", "model_bytes")}))


def metrics(confusion):
    per_class = {}
    for label in LABELS:
        correct = confusion[label, label]
        actual = sum(confusion[label, guessed] for guessed in LABELS)
        predicted = sum(confusion[expected, label] for expected in LABELS)
        per_class[label] = {
            "actual": actual, "predicted": predicted, "correct": correct,
            "precision": correct / predicted if predicted else None,
            "recall": correct / actual if actual else None,
        }
    return per_class


def replay(args):
    values, thresholds = load_model(args.model)
    training_manifest = json.loads(args.model.with_name("training.json").read_text(encoding="utf-8"))
    if hashlib.sha256(args.model.read_bytes()).hexdigest() != training_manifest["model_sha256"]:
        raise ValueError("Model and training manifest do not match")
    sources = training_manifest["training_snapshots"] + [training_manifest["calibration_snapshot"]]
    train_names = {source["file"] for source in sources}
    train_hashes = {source["sha256"] for source in sources}
    known_templates = set()
    for source in training_manifest["training_snapshots"]:
        groups, snapshot = read_snapshot(args.logs / source["file"], source["bytes"])
        if snapshot["sha256"] != source["sha256"]:
            raise ValueError(f"Training snapshot changed: {source['file']}")
        known_templates.update(template_key(group) for group in groups)
    audit = {}
    if args.audit:
        for row in json.loads(args.audit.read_text(encoding="utf-8")):
            key = (row["file"], row["line"])
            if key in audit or row["label"] not in LABELS:
                raise ValueError(f"Invalid audit entry: {key}")
            audit[key] = row["label"]
    audited = {name: Counter() for name in ("legacy", "model", "assisted")}
    weak = {name: Counter() for name in audited}
    additions = Counter()
    unseen_additions = Counter()
    additional_templates = set()
    protected_levels = Counter()
    seen_audit = set()
    held_out = []
    for date, path in dated_logs(args.logs):
        if date < args.start or (args.end and date > args.end):
            continue
        groups, source = read_snapshot(path)
        if path.name in train_names or source["sha256"] in train_hashes:
            raise ValueError(f"Replay overlaps training or calibration: {path.name}")
        held_out.append(source)
        for group in groups:
            legacy = legacy_label(group)
            label, score = predict(group, values)
            assisted = legacy
            if group.level in {"WRN", "ERR"}:
                protected_levels[group.level] += 1
            elif legacy == "other" and score >= thresholds[label]:
                assisted = label
                additions[label] += 1
                key = template_key(group)
                additional_templates.add(key)
                if key not in known_templates:
                    unseen_additions[label] += 1
            guesses = {"legacy": legacy, "model": label, "assisted": assisted}
            expected = weak_label(group)
            key = (path.name, group.line)
            for name, guess in guesses.items():
                weak[name][expected, guess] += 1
                if key in audit:
                    audited[name][audit[key], guess] += 1
                    seen_audit.add(key)
    if not held_out or seen_audit != audit.keys():
        raise ValueError("Empty holdout or audit references unmatched log lines")
    result = {
        "held_out_snapshots": held_out,
        "additional_events_by_assisted": dict(additions),
        "additional_events_with_unseen_template": {label: unseen_additions[label] for label in additions},
        "additional_normalized_templates": len(additional_templates),
        "warning_and_error_groups_excluded": dict(protected_levels),
        "weak_rule_agreement": {name: metrics(counts) for name, counts in weak.items()},
        "reviewed_sample_size": len(audit),
        "reviewed_sample_metrics": {name: metrics(counts) for name, counts in audited.items()},
    }
    write_json(args.out, result)
    print(json.dumps({"logs": len(held_out), "groups": sum(source["groups"] for source in held_out), "additional": dict(additions), "reviewed": len(audit)}))


def private_bytes():
    # PROCESS_MEMORY_COUNTERS_EX adds PrivateUsage after the standard counters.
    class Counters(ctypes.Structure):
        _fields_ = [("cb", ctypes.c_uint32), ("faults", ctypes.c_uint32)] + [
            (name, ctypes.c_size_t) for name in (
                "peak_ws", "ws", "peak_paged", "paged", "peak_nonpaged", "nonpaged",
                "pagefile", "peak_pagefile", "private_usage",
            )
        ]

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.GetCurrentProcess.restype = ctypes.c_void_p
    counters = Counters()
    counters.cb = ctypes.sizeof(counters)
    ok = kernel.K32GetProcessMemoryInfo(ctypes.c_void_p(kernel.GetCurrentProcess()), ctypes.byref(counters), counters.cb)
    if not ok:
        raise ctypes.WinError(ctypes.get_last_error())
    return counters.private_usage


def benchmark(args):
    group = Group(0, "INF", "ScriptService", '→ 开始执行JS脚本: "任务"', "配置组 ¤ 加载完成，共#个脚本")
    private_bytes()
    before = private_bytes()
    values, _ = load_model(args.model)
    loaded = private_bytes()
    started = perf_counter()
    for _ in range(2000):
        predict(group, values)
    elapsed = perf_counter() - started
    result = {
        "runtime": "Python standard library, Windows private bytes",
        "load_delta_bytes": loaded - before,
        "warm_delta_bytes": private_bytes() - before,
        "mean_ms_per_group": elapsed * 1000 / 2000,
    }
    write_json(args.out, result)
    print(json.dumps(result))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    fit = commands.add_parser("train")
    fit.add_argument("--logs", type=Path, required=True)
    fit.add_argument("--before", required=True, help="Exclusive file date cutoff, YYYYMMDD")
    fit.add_argument("--out", type=Path, required=True, help="Output directory")
    fit.set_defaults(run=train)
    evaluate = commands.add_parser("replay")
    evaluate.add_argument("--logs", type=Path, required=True)
    evaluate.add_argument("--model", type=Path, required=True)
    evaluate.add_argument("--from", dest="start", required=True, help="First held-out date, YYYYMMDD")
    evaluate.add_argument("--through", dest="end", help="Last held-out date, YYYYMMDD")
    evaluate.add_argument("--audit", type=Path, help="Optional JSON array of {file, line, label} reviews")
    evaluate.add_argument("--out", type=Path, required=True, help="Aggregate JSON output file")
    evaluate.set_defaults(run=replay)
    probe = commands.add_parser("benchmark")
    probe.add_argument("--model", type=Path, required=True)
    probe.add_argument("--out", type=Path, required=True, help="Benchmark JSON output file")
    probe.set_defaults(run=benchmark)
    args = parser.parse_args()
    args.run(args)


if __name__ == "__main__":
    main()
