"""Train and evaluate one source-independent CPU log classifier.

Inputs are labeled JSONL files. Real data needs source/family/snapshot metadata
for splitting, but neither classifier receives any of those fields. Experiments
need NumPy; the optional semantic encoder needs ONNX Runtime and tokenizers.
"""

import argparse
from collections import Counter, defaultdict
from dataclasses import dataclass
import hashlib
from io import BytesIO
import json
import math
from pathlib import Path
import random
import re
import statistics
from time import perf_counter
import unicodedata
from zipfile import ZIP_STORED, ZipFile
from zlib import crc32

import numpy as np

from bettergi_log_experiment import private_bytes


LABELS = ("other", "start", "progress", "complete", "failure")
FEATURES = 65_536
MAX_TOKENS = 112
MAX_HISTORY = 8
ANSI_ESCAPE = re.compile(r"\x1b(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\))")
LOG_CLOCK = r"\d{1,2}:\d{2}(?::\d{2})?(?:[.,]\d{1,6})?"
LOG_DATE = r"(?:\d{4}[-/]\d{2}[-/]\d{2}|\d{1,2}-[A-Za-z]{3}-\d{2,4})"
LOG_LEVEL = r"(?:TRACE|TRC|DEBUG|DBG|INFO|INF|WARN(?:ING)?|WRN|ERROR|ERR|CRITICAL|FATAL|FTL)"
LOG_VERSION = r"v?\d+(?:\.\d+){2,3}(?:-[A-Za-z][\w.-]*)?"
LOG_HEADER = re.compile(
    rf"^(?:{LOG_VERSION}\s+[-|]\s+)?"
    rf"(?:\[(?:{LOG_VERSION}\s+)?(?:{LOG_DATE}[ T])?{LOG_CLOCK}\]|(?:{LOG_DATE}[ T])?{LOG_CLOCK})\s*"
    rf"(?:\[\s*{LOG_LEVEL}\s*\]|[-|]\s*{LOG_LEVEL}\s*[-|:]|{LOG_LEVEL}(?=[:\s])\s*:?)\s*",
    re.IGNORECASE,
)
LOGGER_FIELDS = re.compile(r"^(?:\[[A-Za-z][\w.-]*=[^\]\r\n]{1,128}\]\s*){2,}")
EVENT_FIELDS = re.compile(r"\[(?:msg|message|event|state|status|outcome|result|details)=", re.IGNORECASE)
STACK_FRAME = re.compile(r"^(?:at\s+(?:[\w`+<>]+\.)+[\w`+<>]+\(.*\)|File [\"'].+[\"'], line \d+(?:, in \S+)?)")
PATH = re.compile(r"[A-Za-z]:\\[^\r\n\"<>|?*：！？，。；:]*")
URL = re.compile(r"https?://[^\s\"<>，。；]+", re.IGNORECASE)
EMAIL = re.compile(r"[\w.+-]+@[\w.-]+\.[a-z]{2,}", re.IGNORECASE)
NUMBER = re.compile(r"\d+(?:\.\d+)?")
SPACE = re.compile(r"\s+")
CAMEL_CASE = re.compile(r"(?<=[a-z])(?=[A-Z])")
CUE_PATTERNS = tuple((name, re.compile(pattern, re.IGNORECASE)) for name, pattern in {
    "task": r"任务|脚本|作业|本轮|整轮|全程|流程|关卡|副本|路线|队列|批次|阶段|行动|计划|委托|\b(?:tasks?|jobs?|runs?|stages?|missions?|sessions?|workflows?|routes?|batches?|rounds?|quests?|steps?|passes|cycle|routine|operation|chain)\b",
    "start": r"开始|开跑|启动|起跑|启程|开工|开局|发车|进入执行|投入运行|正式运行|投入执行|\b(?:start\w*|beg[ia]n\w*|launch\w*|initiated|kick\w* off|commenc\w*|dispatch\w*|enter\w*|underway|picked up|took control|running now)\b",
    "run_transition": r"正在执行|开始执行|切换到执行|获得控制权|状态.{0,10}(?:运行中|执行中)|\b(?:running|executing|active|in progress|admitted|dequeued)\b",
    "advance": r"推进|进度|累计|更新至|已到达|抵达|完成第|剩余|继续|恢复|收集到|已采集|已进入|已通过|已领取|已击败|已切换|已结算|正在|\b(?:progress|advanced|reached|continued|resum\w*|moving|remain\w*|collected|processed|visited|passed|checkpoint|acquired|cleared|remaining)\b|\d+\s*(?:%|/\d+)",
    "done": r"完成|完毕|结束|跑完|收工|收尾|结案|结清|交付|全部通过|目标达成|搞定|落袋|已清空|已写入|\b(?:done|complet\w*|finish\w*|succeed\w*|success\w*|fulfilled|concluded|wrapped up|all clear|clean exit|exit(?:ed)?\s*(?:code[=: ]*)?0)\b",
    "error": r"失败|异常|错误|出错|故障|超时|未能|无法|崩溃|不成功|未完成|未达成|\b(?:fail\w*|error\w*|unsuccessful|exception|timed? out|timeout|fatal|crash\w*|fault\w*|nonzero|non.zero)\b",
    "terminal": r"终止|异常退出|放弃|彻底|耗尽|用尽|到达上限|达到上限|超出.{0,8}(?:次数|预算|限制)|不再重试|无法继续|未能完成|撤退|结束执行|已判定失败|\b(?:abort\w*|exhaust\w*|give up|giving up|terminated|stopped|closed|discarded|no retries left|no further attempts|cannot continue|without success)\b",
    "recoverable": r"重试|再试|暂时|可恢复|正在恢复|稍后|接着|降级|回退|只影响|不影响|继续|\b(?:retr(?:y|ied|ies|ying)|temporary|transient|recover\w*|fallback|try again|continu\w*|resume\w*|nonfatal)\b",
    "future": r"即将|将于|将会|准备|等待|排队|计划于|预定|预计|打算|需要|若|如果|尚未|还未|未开始|模拟|演练|\b(?:will|would|if|when|until|pending|queued|schedul\w*|prepar\w*|expect\w*|await\w*|dry.run|simulat\w*|preview|eligible)\b",
    "user_cancel": r"手动停止|主动取消|用户.{0,8}(?:取消|停止)|操作者.{0,8}(?:取消|停止)|按下停止|\b(?:user|operator|manual\w*)\b.{0,20}\b(?:cancel\w*|stopp\w*|abort\w*)\b|\bcancell?ed by\b",
    "noise": r"初始化|日志轮转|心跳|缓存|驱动|配置|插件|服务线程|连接池|遥测|版本检查|调试|截图|窗口|识别|OCR|\b(?:debug|trace|telemetry|log rotation|cache|plugins?|heartbeat|socket|probe|renderer|config\w*|window|threads?|handshake|connection|initializ\w*|OCR|bootstrap|driver|UI)\b",
    "past": r"上次|上一轮|此前|历史|上一次|读取.{0,6}记录|\b(?:previous|last run|history|historical|cached result|earlier|prior run)\b",
    "negation": r"尚未|还没|没有|不代表|未完成|未开始|不是|并非|不会|\b(?:not|never|no|false|unconfirmed|didn.t|hasn.t)\b",
    "step": r"第\s*(?:\d+|[一二三四五六七八九十]+)\s*(?:步|段|轮|个|项)|子步骤|子节点|检查点|\b(?:step|phase|subtask|substep|checkpoint|node)\b",
    "success_outcome": r"成功|达标|合格|成果|通过验收|结果已|\b(?:passed|succeeded|successful|verified|accepted|validated|committed|written|exported)\b",
    "failure_outcome": r"未达|未跑完|未结算|未通过|没有完成|无结果|未成功|不再执行|永久拒绝|失败关闭|失败收场|\b(?:incomplete|rejected|unsuccessful|failed|without (?:a |any )?(?:result|output|success)|no result|left outstanding|out of attempts)\b",
    "final_scope": r"本次|整轮|最终|全部|最后一|全数|整个|所有|总计|共计|全程|清零|\b(?:final|overall|all|last|whole|entire|total|end of)\b",
    "unfinished": r"待处理|仍有|剩|尚余|未完成|等待|还需|未结束|\b(?:remaining|outstanding|await\w*|pending|still|unfinished|left to)\b",
    "non_event": r"已连接|系统就绪|仅供参考|连通性|进程启动|登录窗口|启动项|加载模块|\b(?:connected|ready|available|preview|button|setting|status poll|diagnostic|health check)\b",
    "scope_command": r"(?:任务|作业|指令|脚本|操作)\s*[\[：:]|\b(?:task|job|command|run|mission)\s*[\[=:]",
    "transition": r"->|→|=>|进入下一|转至|跳转|\btransition\b",
    "status": r"返回状态|执行结果|最终状态|结果\s*[:=]|状态\s*[:=]|\b(?:status|state|outcome|result)\s*[:=]",
    "informational_update": r"状态更新|进度更新|已处理|已击败|已发现|\b(?:info[_ ]set|update|current|counter|found)\b",
    "dequeued": r"(?:取出|领取|取到|获得).{0,8}(?:任务|作业)|\b(?:get queued|dequeued|claimed|picked up|dispatch accepted|consumed)\b",
    "execution_final": r"执行成功|执行失败|运行失败|运行成功|异常终止|\b(?:stopped with|exception stopped|executed successfully|execution failed|executed task)\b",
    "technical_scope": r"显示设置|实例配置|线程|端口|视图|显示器|\b(?:HDR|viewport|devicestate|driver|monitor|launcher|transport|telemetry)\b",
}.items())
CUE_LIMITS = {"concept": 14, "extended": 19}


def clean(text):
    text = unicodedata.normalize("NFKC", ANSI_ESCAPE.sub("", text)).lstrip()
    text = LOG_HEADER.sub("", text, count=1) or text
    if match := LOGGER_FIELDS.match(text):
        body = text[match.end():].removeprefix(">>> ")
        if body and not EVENT_FIELDS.search(match[0]):
            text = body
    if STACK_FRAME.match(text):
        return "<stack frame>"
    text = EMAIL.sub("<email>", URL.sub("<url>", PATH.sub("<path>", text)))
    return SPACE.sub(" ", text).strip()[:420]


def template(text):
    return NUMBER.sub("#", clean(text).casefold())


def cue_vector(text):
    text = CAMEL_CASE.sub(" ", text).replace("_", " ")
    return np.fromiter((bool(pattern.search(text)) for _, pattern in CUE_PATTERNS), dtype=np.float32)


def dense_cues(row):
    body = cue_vector(row.text)
    prior = cue_vector(row.context[-1] if row.context else "")
    pairs = (body[:, None] * body)[np.triu_indices(len(body), k=1)]
    return np.concatenate((3 * body, 0.75 * prior, 2 * pairs))


@dataclass(frozen=True, slots=True)
class RunContext:
    position: str
    task: str = ""


def read_run_context(raw):
    if raw is None:
        return None
    if (not isinstance(raw, dict) or set(raw) - {"position", "task"}
            or raw.get("position") not in ("opening", "ongoing")
            or not isinstance(raw.get("task", ""), str)):
        raise ValueError("Run context requires an observed position and optional configured task name")
    return RunContext(raw["position"], clean(raw.get("task", ""))[:64])


@dataclass(frozen=True, slots=True)
class Message:
    text: str
    context: tuple[str, ...]
    label: int
    source: str
    family: str
    snapshot: str
    run_context: RunContext | None = None

    @property
    def signature(self):
        return template(self.text), tuple(map(template, self.context))


def model_input(row, separator, history_lines, use_run_context):
    parts = [row.text, *reversed(row.context[-history_lines:])]
    if use_run_context and row.run_context:
        run = row.run_context
        metadata = f"run position: {run.position}"
        if run.task:
            metadata += f" | configured task: {run.task}"
        parts.insert(1, metadata)
    return f" {separator} ".join(parts)


def read_rows(path, kind):
    rows = []
    for line_number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        obj = json.loads(line)
        context = obj["context"]
        if not isinstance(context, list) or len(context) > MAX_HISTORY or not all(isinstance(text, str) for text in context):
            raise ValueError(f"Invalid context in {path.name}:{line_number}")
        text = clean(obj["text"])
        if not text:
            raise ValueError(f"Empty message in {path.name}:{line_number}")
        if kind == "real":
            source, family, snapshot = (obj[name] for name in ("source", "family", "snapshot"))
        elif kind == "blind":
            source, family, snapshot = obj.get("source", path.stem), obj.get("family", kind), obj.get("snapshot", "")
        else:
            source, family, snapshot = path.stem, kind, ""
        rows.append(Message(text, tuple(clean(text) for text in context), LABELS.index(obj["label"]), source, family,
                            snapshot, read_run_context(obj.get("run_context"))))
    if not rows:
        raise ValueError(f"Empty dataset: {path}")
    return rows


def sample_by_template(rows, limit):
    # Cap dominant templates before sampling by source and class. Repeated
    # numbered routes should not crowd out rarer events from other tools.
    rows = list(rows)
    random.Random(19).shuffle(rows)
    samples = defaultdict(list)
    repeats = Counter()
    for row in rows:
        cell = (row.source, row.label)
        key = (*cell, template(row.text))
        if repeats[key] < 3 and len(samples[cell]) < limit:
            samples[cell].append(row)
            repeats[key] += 1
    return [row for values in samples.values() for row in values]


def feature_ids(row, approach="character"):
    features = set()
    for index, text in enumerate((row.text, *reversed(row.context))):
        text = '^' + template(text)[:220 if index == 0 else 96] + '$'
        for length in ((2, 3, 4) if index == 0 else (3,)):
            for offset in range(len(text) - length + 1):
                feature = f"{index}:{text[offset:offset + length]}"
                features.add(crc32(feature.encode("utf-8")) % FEATURES)
    if approach != "character":
        patterns = CUE_PATTERNS[:CUE_LIMITS.get(approach)]
        body = CAMEL_CASE.sub(" ", row.text).replace("_", " ")
        active = [name for name, pattern in patterns if pattern.search(body)]
        cues = ["cue:" + name for name in active]
        cues.extend(f"pair:{name}:{other}" for index, name in enumerate(active) for other in active[index + 1:])
        if row.context:
            prior = CAMEL_CASE.sub(" ", row.context[-1]).replace("_", " ")
            cues.extend("prior:" + name for name, pattern in patterns if pattern.search(prior))
        for cue in cues:
            # Give shared concepts more weight than any individual n-gram.
            for copy in range(12):
                features.add(crc32(f"{cue}:{copy}".encode()) % FEATURES)
    return np.array(sorted(features), dtype=np.int32)


class Encoder:
    def __init__(self, model, tokenizer, merged=False, max_tokens=MAX_TOKENS, separator="[SEP]", history_lines=2,
                 use_run_context=False):
        import onnxruntime as ort
        from tokenizers import Tokenizer

        self.tokenizer = Tokenizer.from_str(tokenizer)
        if type(max_tokens) is not int or not 8 <= max_tokens <= 512:
            raise ValueError("Unsupported log model token limit")
        if not isinstance(separator, str) or self.tokenizer.token_to_id(separator) is None:
            raise ValueError("Unsupported log model context separator")
        if type(history_lines) is not int or not 1 <= history_lines <= MAX_HISTORY:
            raise ValueError("Unsupported log model history length")
        self.tokenizer.enable_truncation(max_length=max_tokens)
        self.tokenizer.no_padding()
        self.separator = separator
        self.history_lines = history_lines
        if type(use_run_context) is not bool:
            raise ValueError("Invalid run context model setting")
        self.use_run_context = use_run_context
        options = ort.SessionOptions()
        options.intra_op_num_threads = 4
        options.inter_op_num_threads = 1
        self.session = ort.InferenceSession(model, options, providers=["CPUExecutionProvider"])
        self.inputs = {entry.name for entry in self.session.get_inputs()}
        self.merged = merged

    def compute(self, rows):
        outputs = []
        # Dynamic activation quantization can otherwise change a message's
        # prediction depending on which unrelated messages share its batch.
        for row in rows:
            token = self.tokenizer.encode(model_input(row, self.separator, self.history_lines, self.use_run_context))
            input_arrays = {
                "input_ids": np.asarray([token.ids], dtype=np.int64),
                "attention_mask": np.asarray([token.attention_mask], dtype=np.int64),
                "token_type_ids": np.asarray([token.type_ids], dtype=np.int64),
            }
            inputs = {name: input_arrays[name] for name in self.inputs if name in input_arrays}
            if self.merged:
                if "semantic_cues" in self.inputs:
                    inputs["semantic_cues"] = dense_cues(row)[None, :]
                outputs.append(self.session.run(["logits"], inputs)[0])
                continue
            cls = self.session.run(["last_hidden_state"], inputs)[0][:, 0, :]
            outputs.append(cls / np.maximum(np.linalg.norm(cls, axis=1, keepdims=True), 1e-12) * 8)
        return np.concatenate(outputs)


def softmax(scores):
    exp = np.exp(scores - scores.max(axis=-1, keepdims=True))
    return exp / exp.sum(axis=-1, keepdims=True)


def fit_sparse(features, labels, index):
    rng = np.random.default_rng(29)
    weights = np.zeros((FEATURES, len(LABELS)), dtype=np.float32)
    bias = np.zeros(len(LABELS), dtype=np.float32)
    counts = np.bincount(labels[index], minlength=len(LABELS))
    balance = np.sqrt(max(counts) / np.maximum(counts, 1)).clip(1, 4)
    for epoch in range(15):
        for i in rng.permutation(index):
            ids = features[i]
            scale = 1 / math.sqrt(len(ids))
            rows = weights[ids]
            gradient = softmax(rows.sum(axis=0) * scale + bias)
            gradient[labels[i]] -= 1
            gradient *= balance[labels[i]] * (0.18 / math.sqrt(1 + epoch))
            weights[ids] = rows * 0.9999 - gradient * scale
            bias -= gradient
    return weights, bias


def score_sparse(features, index, weights, bias):
    return np.stack([weights[features[i]].sum(axis=0) / math.sqrt(len(features[i])) + bias for i in index])


def fit_semantic(features, labels, index):
    x, y = features[index], labels[index]
    weights = np.zeros((x.shape[1], len(LABELS)), dtype=np.float32)
    bias = np.zeros(len(LABELS), dtype=np.float32)
    target = np.eye(len(LABELS), dtype=np.float32)[y]
    counts = np.bincount(y, minlength=len(LABELS))
    balance = np.sqrt(max(counts) / np.maximum(counts, 1)).clip(1, 4)[y]
    for _ in range(380):
        delta = (softmax(x @ weights + bias) - target) * balance[:, None] / len(y)
        weights -= 0.1 * (x.T @ delta + 0.012 * weights)
        bias -= 0.1 * delta.sum(axis=0)
    return weights, bias


def metrics(expected, probabilities, thresholds):
    predicted = probabilities.argmax(axis=1)
    accepted = probabilities.max(axis=1) >= thresholds[predicted]
    per_class = {}
    for index, label in enumerate(LABELS):
        actual = expected == index
        guessed = predicted == index
        n, p, tp = int(actual.sum()), int(guessed.sum()), int((actual & guessed).sum())
        confident = guessed & accepted
        shown = int(confident.sum())
        shown_correct = int((actual & confident).sum())
        per_class[label] = {
            "actual": n, "predicted": p, "correct": tp, "f1": 2 * tp / (n + p) if n + p else None,
            "shown": shown, "shown_correct": shown_correct,
        }
    active = [entry["f1"] for entry in per_class.values() if entry["actual"]]
    return {
        "rows": len(expected),
        "accuracy": float((expected == predicted).mean()),
        "macro_f1": statistics.mean(active),
        "accepted_event_precision": event_precision(per_class),
        "accepted_event_count": sum(entry["shown"] for label, entry in per_class.items() if label != "other"),
        "accepted_event_recall": event_recall(per_class),
        "classes": per_class,
    }


def event_precision(classes):
    entries = [entry for label, entry in classes.items() if label != "other"]
    shown = sum(entry["shown"] for entry in entries)
    return sum(entry["shown_correct"] for entry in entries) / shown if shown else None


def event_recall(classes):
    entries = [entry for label, entry in classes.items() if label != "other"]
    actual = sum(entry["actual"] for entry in entries)
    return sum(entry["shown_correct"] for entry in entries) / actual if actual else None


def calibrate(expected, probabilities):
    prediction = probabilities.argmax(axis=1)
    confidence = probabilities.max(axis=1)
    thresholds = np.full(len(LABELS), 1.1, dtype=np.float32)
    for label in range(1, len(LABELS)):
        for value in (0.50, 0.60, 0.70, 0.75, 0.80, 0.85, 0.90, 0.95, 0.98):
            shown = expected[(prediction == label) & (confidence >= value)]
            if len(shown) >= 5 and np.mean(shown == label) >= 0.90:
                thresholds[label] = value
                break
    return thresholds


def export_semantic(source, weights, bias, hybrid=False):
    import onnx
    from onnx import TensorProto, helper, numpy_helper

    model = onnx.load(source)
    graph = model.graph
    names = ("log_cls_index", "log_score_scale", "log_fc", "log_bias")
    for name, value in zip(names, (np.array(0, np.int64), np.array(8, np.float32), weights, bias), strict=True):
        graph.initializer.append(numpy_helper.from_array(value.astype(value.dtype.newbyteorder('<')), name=name))
    graph.node.extend([
        helper.make_node("Gather", ["last_hidden_state", names[0]], ["log_cls"], axis=1),
        helper.make_node("LpNormalization", ["log_cls"], ["log_unit"], axis=1, p=2),
        helper.make_node("Mul", ["log_unit", names[1]], ["log_features"]),
    ])
    features = "log_features"
    if hybrid:
        graph.input.append(helper.make_tensor_value_info("semantic_cues", TensorProto.FLOAT,
                                                         ["batch", len(dense_cues(Message("", (), 0, "", "", "")))]))
        features = "log_combined"
        graph.node.append(helper.make_node("Concat", ["log_features", "semantic_cues"], [features], axis=1))
    graph.node.extend([
        helper.make_node("MatMul", [features, names[2]], ["log_unbiased"]),
        helper.make_node("Add", ["log_unbiased", names[3]], ["logits"]),
    ])
    del graph.output[:]
    graph.output.append(helper.make_tensor_value_info("logits", TensorProto.FLOAT, ["batch", len(LABELS)]))
    onnx.checker.check_model(model)
    return model.SerializeToString()


def write_model(path, approach, weights, bias, thresholds, encoder):
    staged = path.with_suffix(".tmp")
    with ZipFile(staged, "w", compression=ZIP_STORED) as package:
        package.writestr("manifest.json", json.dumps({
            "version": 1, "approach": approach, "labels": LABELS, "thresholds": thresholds.tolist(),
        }))
        if approach in {"semantic", "hybrid"}:
            package.writestr("classifier.onnx", export_semantic(encoder / "model_quantized.onnx", weights, bias, approach == "hybrid"))
            for name in ("tokenizer.json", "source.json", "upstream-readme.md"):
                package.write(encoder / name, name)
        else:
            with BytesIO() as buffer:
                np.savez(buffer, weights=weights, bias=bias)
                package.writestr("weights.npz", buffer.getvalue())
    staged.replace(path)


class Model:
    def __init__(self, path):
        with ZipFile(path) as package:
            manifest = json.loads(package.read("manifest.json"))
            if manifest["version"] != 1 or tuple(manifest["labels"]) != LABELS:
                raise ValueError("Unsupported log model format")
            self.thresholds = np.array(manifest["thresholds"], dtype=np.float32)
            self.approach = manifest["approach"]
            if self.approach in {"semantic", "hybrid"}:
                self.encoder = Encoder(
                    package.read("classifier.onnx"), package.read("tokenizer.json").decode(),
                    merged=True, max_tokens=manifest.get("max_tokens", MAX_TOKENS),
                    separator=manifest.get("context_separator", "[SEP]"), history_lines=manifest.get("history_lines", 2),
                    use_run_context=manifest.get("run_context", False),
                )
            elif self.approach in {"character", "concept", "extended", "scoped"}:
                with np.load(BytesIO(package.read("weights.npz")), allow_pickle=False) as weights:
                    self.weights, self.bias = weights["weights"], weights["bias"]
            else:
                raise ValueError("Unsupported log classifier")

    def scores(self, rows):
        if self.approach in {"semantic", "hybrid"}:
            return self.encoder.compute(rows)
        return score_sparse([feature_ids(row, self.approach) for row in rows], range(len(rows)), self.weights, self.bias)


def check_disjoint(rows, synthetic, blind):
    fit_signatures = {row.signature for row in (*rows, *synthetic)}
    if any(row.signature in fit_signatures for row in blind):
        raise ValueError("Blind evaluation has normalized duplicates in the training inputs")
    families = defaultdict(set)
    sources = defaultdict(set)
    for row in rows:
        families[row.snapshot].add(row.family)
        sources[row.snapshot].add(row.source)
    if any(len(source_set) > 1 for source_set in sources.values()) or any(len(group) > 1 for group in families.values()):
        raise ValueError("A real log snapshot is shared by multiple sources or families")


def train_and_evaluate(args):
    real_all = [row for path in args.real for row in read_rows(path, "real")]
    synthetic = [row for path in args.synthetic for row in read_rows(path, "synthetic")]
    blind = read_rows(args.blind, "blind")
    check_disjoint(real_all, synthetic, blind)
    families = sorted({row.family for row in real_all})
    if len(families) < 3:
        raise ValueError("Need three distinct real log families for held-out comparison")
    real = sample_by_template(real_all, args.real_cap)
    rows = real + synthetic + blind
    labels = np.asarray([row.label for row in rows])
    fit_end = len(real) + len(synthetic)
    calibration = np.asarray([
        i for i in range(len(real), fit_end)
        if hashlib.blake2s(template(rows[i].text).encode(), digest_size=2).digest()[0] < 64
    ])
    synthetic_fit = sorted(set(range(len(real), fit_end)) - set(calibration))
    calibration_signatures = {rows[i].signature for i in calibration}
    folds = {}
    # Hold out every source in one format family. Exact normalized messages
    # duplicated across families are also removed from that fold's fit set.
    for family in families:
        holdout = [i for i in range(len(real)) if rows[i].family == family]
        holdout_signatures = {rows[i].signature for i in holdout}
        if holdout_signatures & calibration_signatures:
            raise ValueError(f"Calibration overlaps the held-out format: {family}")
        fit = [
            i for i in range(fit_end) if i < len(real) or i in synthetic_fit
            if rows[i].family != family and rows[i].signature not in holdout_signatures | calibration_signatures
        ]
        folds[family] = (np.array(fit), np.array(holdout))

    approaches = {"character": [feature_ids(row) for row in rows]}
    if args.concepts:
        for approach in ("concept", "extended", "scoped"):
            approaches[approach] = [feature_ids(row, approach) for row in rows]
    if args.encoder:
        encoder = Encoder(str(args.encoder / "model_quantized.onnx"), (args.encoder / "tokenizer.json").read_text(encoding="utf-8"))
        # Extract per message, independently of the fit/calibration/test split.
        approaches["semantic"] = encoder.compute(rows)
        del encoder
        if args.concepts:
            concepts = np.stack([dense_cues(row) for row in rows])
            approaches["hybrid"] = np.concatenate((approaches["semantic"], concepts), axis=1)
    final = {}
    comparison = {}
    final_fit = np.array([i for i in range(fit_end) if rows[i].signature not in calibration_signatures])
    blind_index = np.arange(fit_end, len(rows))
    blind_sources = np.asarray([row.source for row in blind])
    for name, features in approaches.items():
        if name not in {"semantic", "hybrid"}:
            fit_model = fit_sparse
            logits = score_sparse
        else:
            fit_model = fit_semantic
            def logits(features, indices, weights, bias):
                return features[indices] @ weights + bias
        results = {}
        audited_labels, audited_scores = [], []
        for family, (fit, holdout) in folds.items():
            model = fit_model(features, labels, fit)
            thresholds = calibrate(labels[calibration], softmax(logits(features, calibration, *model)))
            holdout_probabilities = softmax(logits(features, holdout, *model))
            results[family] = metrics(labels[holdout], holdout_probabilities, thresholds)
            results[family]["held_out_sources"] = sorted({rows[i].source for i in holdout})
            if family in args.audited_family:
                audited_labels.append(labels[holdout])
                audited_scores.append(holdout_probabilities)
        model = fit_model(features, labels, final_fit)
        if audited_labels:
            thresholds = calibrate(np.concatenate(audited_labels), np.concatenate(audited_scores))
        else:
            thresholds = calibrate(labels[calibration], softmax(logits(features, calibration, *model)))
        score = logits(features, blind_index, *model)
        blind_probabilities = softmax(score)
        comparison[name] = {
            "held_out_family_macro_f1": statistics.mean(result["macro_f1"] for result in results.values()),
            "real_weak_label_folds": results,
            "synthetic_blind": metrics(labels[blind_index], blind_probabilities, thresholds),
            "synthetic_blind_by_format": {
                source: metrics(labels[blind_index[blind_sources == source]], blind_probabilities[blind_sources == source], thresholds)
                for source in sorted(set(blind_sources))
            },
            "thresholds": dict(zip(LABELS, thresholds.tolist(), strict=True)),
        }
        if audited_labels:
            comparison[name]["audited_family_macro_f1"] = statistics.mean(results[family]["macro_f1"] for family in args.audited_family)
        final[name] = (*model, thresholds, score)
    # The independent final holdout is supplied only to the evaluate command.
    if args.development:
        selected = max(comparison, key=lambda name: (
            comparison[name].get("audited_family_macro_f1", comparison[name]["held_out_family_macro_f1"])
            + comparison[name]["synthetic_blind"]["macro_f1"]
        ))
    else:
        selected = max(comparison, key=lambda name: comparison[name]["held_out_family_macro_f1"])
    weights, bias, thresholds, score = final[selected]
    args.out.mkdir(parents=True, exist_ok=True)
    artifact = args.out / "universal-log-model.zip"
    candidate = artifact.with_suffix(".candidate")
    try:
        write_model(candidate, selected, weights, bias, thresholds, args.encoder)
        packaged = Model(candidate)
        equivalence = float(np.max(np.abs(packaged.scores(blind) - score)))
        if equivalence > 1e-3:
            raise ValueError(f"Packaged model differs from fitted model: max score delta {equivalence}")
        candidate.replace(artifact)
    finally:
        candidate.unlink(missing_ok=True)
    report = {
        "input_counts": {
            "real_exported": len(real_all), "real_evaluated": len(real),
            "by_source": dict(Counter(row.source for row in real)),
            "synthetic_total": len(synthetic), "synthetic_calibration": len(calibration), "blind": len(blind),
        },
        "datasets": [{"file": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}
                     for path in (*args.real, *args.synthetic, args.blind)],
        "selected": selected,
        "synthetic_set_used_for_selection": args.development,
        "audited_families_for_thresholds": args.audited_family,
        "comparison": comparison,
        "model_bytes": artifact.stat().st_size,
        "model_sha256": hashlib.sha256(artifact.read_bytes()).hexdigest(),
        "packaged_max_score_delta": equivalence,
    }
    (args.out / "evaluation.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"selected": selected, "rows": report["input_counts"], "model_bytes": report["model_bytes"],
                      "fold_f1": {name: value["held_out_family_macro_f1"] for name, value in comparison.items()}}))


def benchmark(args):
    private_bytes()
    baseline = private_bytes()
    model = Model(args.model)
    loaded = private_bytes()
    sample = Message("已完成这一轮路线，结果已经写入报告", ("已行进至最后一个标记点",), 0, "", "", "")
    model.scores([sample])
    start = perf_counter()
    for _ in range(300):
        model.scores([sample])
    elapsed = perf_counter() - start
    result = {
        "approach": model.approach,
        "runtime": "Windows Python process private bytes, NumPy preloaded",
        "weight_package_bytes": args.model.stat().st_size,
        "loaded_delta_bytes": loaded - baseline,
        "warm_delta_bytes": private_bytes() - baseline,
        "mean_ms_per_message": elapsed * 1000 / 300,
    }
    args.out.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(result))


def predict(args):
    text = clean(args.text)
    if not text:
        raise ValueError("Expected a nonempty log message")
    model = Model(args.model)
    history_lines = model.encoder.history_lines if model.approach in {"semantic", "hybrid"} else 2
    context = tuple(clean(message) for message in args.context[-history_lines:])
    run = read_run_context({"position": args.run_position, "task": args.run_task or ""}) if args.run_position else None
    if args.run_task and not run:
        raise ValueError("A configured task requires --run-position")
    message = Message(text, context, 0, "", "", "", run)
    probabilities = softmax(model.scores([message]))[0]
    top = int(probabilities.argmax())
    score = float(probabilities[top])
    result = {
        "event": LABELS[top] if top and score >= model.thresholds[top] else None,
        "prediction": LABELS[top],
        "score": score,
    }
    print(json.dumps(result))


def evaluate(args):
    model = Model(args.model)
    rows = [row for path in args.data for row in read_rows(path, "blind")]
    if args.exclude:
        training = [row for path in args.exclude for row in read_rows(path, "real")]
        sources = {row.source for row in rows} & {row.source for row in training}
        if sources:
            raise ValueError(f"Held-out scripts found in training inputs: {sorted(sources)}")
        held_out_snapshots = {row.snapshot for row in rows if row.snapshot}
        if held_out_snapshots & {row.snapshot for row in training}:
            raise ValueError("Held-out snapshots found in training inputs")
        if {row.signature for row in rows} & {row.signature for row in training}:
            raise ValueError("Held-out records found in training inputs")
    expected = np.array([row.label for row in rows])
    probabilities = softmax(model.scores(rows))
    sources = np.array([row.source for row in rows])
    families = np.array([row.family for row in rows])
    aggregate = metrics(expected, probabilities, model.thresholds)
    report = {
        "model_sha256": hashlib.sha256(args.model.read_bytes()).hexdigest(),
        "datasets": [{"file": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()} for path in args.data],
        "aggregate": aggregate,
        "by_source": {source: metrics(expected[sources == source], probabilities[sources == source], model.thresholds)
                      for source in sorted(set(sources))},
    }
    if set(families) != {"blind"}:
        report["by_family"] = {family: metrics(expected[families == family], probabilities[families == family],
                                               model.thresholds) for family in sorted(set(families))}
    args.out.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({key: val for key, val in aggregate.items() if key != "classes"}))


def main():
    commands = argparse.ArgumentParser(description=__doc__)
    subparsers = commands.add_subparsers(required=True, dest="command")
    fit = subparsers.add_parser("train")
    fit.add_argument("--real", type=Path, nargs="+", required=True)
    fit.add_argument("--synthetic", type=Path, nargs="+", required=True)
    fit.add_argument("--blind", type=Path, required=True)
    fit.add_argument("--encoder", type=Path)
    fit.add_argument("--concepts", action="store_true")
    fit.add_argument("--development", action="store_true", help="Allow the supplied synthetic development set to select the candidate")
    fit.add_argument("--audited-family", nargs="*", default=(), help="Manually labeled development families for threshold calibration")
    fit.add_argument("--real-cap", type=int, default=160)
    fit.add_argument("--out", type=Path, required=True)
    fit.set_defaults(run=train_and_evaluate)
    bench = subparsers.add_parser("benchmark")
    bench.add_argument("--model", type=Path, required=True)
    bench.add_argument("--out", type=Path, required=True)
    bench.set_defaults(run=benchmark)
    classify = subparsers.add_parser("predict")
    classify.add_argument("--model", type=Path, required=True)
    classify.add_argument("--text", required=True)
    classify.add_argument("--context", nargs="*", default=(), help="Preceding messages, oldest first")
    classify.add_argument("--run-position", choices=("opening", "ongoing"))
    classify.add_argument("--run-task", help="Task name known before the process starts")
    classify.set_defaults(run=predict)
    replay = subparsers.add_parser("evaluate")
    replay.add_argument("--model", type=Path, required=True)
    replay.add_argument("--data", type=Path, nargs="+", required=True)
    replay.add_argument("--exclude", type=Path, nargs="+", help="Reject held-out sources and normalized records present in these training datasets")
    replay.add_argument("--out", type=Path, required=True)
    replay.set_defaults(run=evaluate)
    args = commands.parse_args()
    args.run(args)


if __name__ == "__main__":
    main()
