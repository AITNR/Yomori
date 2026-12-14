"""Export weakly labeled local log snapshots as UTF-8 JSONL.

Only text and context are model inputs. Split datasets by snapshot to keep
neighboring messages together. Labels are derived from production log grammar.
"""

import argparse
from collections import Counter, OrderedDict, deque
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import tempfile


LABELS = ("start", "progress", "complete", "failure", "other")
SOURCES = ("bettergi", "march7th", "maaend", "maabbb")
MAX_LINE_BYTES = 64 * 1024
MAX_TEXT = 512
MAX_ENTITIES = 128
DEBUG = {"DBG", "DEBUG", "TRC", "TRACE", "VERBOSE"}
WARN = {"WRN", "WARN", "WARNING", "ERR", "ERROR", "CRITICAL"}
ARCHIVE = re.compile(r"^\[\d{2}:\d{2}:\d{2}\] *(?:\[(?:警告|错误|信息)\] *)?")
DATE_TIME = r"\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}[.,]\d{3}"
BGI_HEADER = re.compile(r"^\[\d{2}:\d{2}:\d{2}\.\d{3}\]\s+\[([A-Z]{3})\]\s+\[([^\]]+)\]\s+\S+$")
MARCH_LINE = re.compile(rf"^{DATE_TIME}\s*\|\s*([A-Z]+)\s*\|\s*(.*)$")
MARCH_BOX = re.compile(r"^\|\s*(.+?)\s*\|$")
MARCH_STEP = re.compile(r"^(?:-{2,}\s*(.+?)\s*-{2,}|={2,}\s*(.+?)\s*={2,})$")
MAA_KERNEL = re.compile(
    rf"^\[{DATE_TIME}\]\[(TRC|DBG|INF|WRN|ERR)\]\[\w+\]\[\w+\]"
    r"\[([^\]]+)\](?:\[L\d+\]\[[^\]]*\])?\s*(.*)$"
)
MAA_GUI = re.compile(rf"^\[{DATE_TIME}\]\[([A-Z]+)\]\[([^\]]+)\]\[L\d+\]\[[^\]]*\]\s*\|\s*(.*)$")
GUI_LEVEL = re.compile(r"^\[(INFO|WARNING|ERROR|DEBUG)\]\s*")
EVENT = re.compile(r"\[msg=([\w.]+)\]")
DETAILS = re.compile(r"\[details=\s*(?=\{)")
JSON = json.JSONDecoder()
TASK_EVENTS = {
    "Tasker.Task.Starting": "start",
    "Tasker.Task.Succeeded": "complete",
    "Tasker.Task.Failed": "failure",
}
SEPARATOR = re.compile(r"^[+\-=_*~\s]+$")
RECOVERABLE = re.compile(
    r"重试|未识别|未找到|识别不到|暂未|retry|not (?:found|recognized|ready)|"
    r"wait_freezes|cache is empty|Node\.Recognition\.Failed", re.IGNORECASE
)

BGI_LABELS = (
    ("start", re.compile(r'^→\s*(?:["“]任务启动[！!]["”]|开始执行(?:JS脚本|地图追踪任务)\s*[:：]\s*.+|["“].+?["”]\s*开始)$|^开始执行原神每日委托识别脚本$')),
    ("failure", re.compile(r'^(?:执行脚本时发生异常\s*[:：].+|此追踪脚本未正常走完[！!]?|委托\s*["“].+?["”]\s*重试\s*\d+\s*次后仍未完成[，,]\s*跳过该委托)$')),
    ("complete", re.compile(r'^→\s*(?:["“]任务结束["”]|脚本执行结束\s*[:：].+|["“].+?["”]\s*结束)$|^(?:配置组\s*["“].+?["”]\s*执行结束|路径追踪脚本执行完成|一条龙和配置组任务结束|脚本执行完成[，,]总耗时\s*[:：].+)$')),
    ("progress", re.compile(r'^(?:配置组任务执行\s*[:：]|一条龙任务执行\s*[:：]|配置组\s*["“].+?["”]\s*加载完成|到达路径点附近|粗略接近途经点)|["”]\s*点按元素战技')),
)
MARCH_PROGRESS = re.compile(r"^(?:当前界面|切换到|识别到副本|开拓力/沉浸器|游戏启动)\s*[:：]|^窗口已切换到前台$")
MARCH_FAILURE = re.compile(r"^(?:(?:脚本|任务|副本)(?:执行|运行)?失败|重试次数已用尽|超过最大重试次数)")
GUI_START = re.compile(r"^执行任务\s*[:：]\s*\S")
GUI_FAILURE = re.compile(r"^任务(?:初始化|执行|运行)?失败")

# Leave ordinary quoted names alone. A quoted absolute path can contain spaces.
# Unquoted paths stop before diagnostic punctuation or a separate reason clause.
PATH_ROOT = r"(?:[A-Za-z]:[\\/]|\\\\[\w.$-]+\\|/(?:home|Users|tmp|var|mnt|opt|data|etc|root)/)"
QUOTED_PATH = re.compile(rf'(["\'“]){PATH_ROOT}[^"\'”\r\n]+["\'”]')
UNQUOTED_PATH = re.compile(
    rf"{PATH_ROOT}(?:[^\s\"'“”<>|,，;；:：()\[\]{{}}]+|"
    r" +(?=[^\s\"'“”<>|,，;；:：()\[\]{}]+[\\/]|[^\s,，;；:：]+\.\w{1,8}\b))*"
)
PRIVATE_KEY = (
    r"(?:user(?:name|_name|_id)?|account(?:_?id)?|uid|device(?:_?id|_?serial)?|"
    r"serial(?:_?number)?|(?:access[_-]?|refresh[_-]?)?token|api[_-]?key|"
    r"password|passwd|secret|cookie|authorization|task_id|node_id|handle|pid|tid|hwnd|"
    r"用户名|用户|账号|账户|设备(?:ID|序列号)|密码|令牌)"
)
PRIVATE_FIELD = re.compile(
    rf'''(?<![\w.-])["']?{PRIVATE_KEY}["']?\s*[:=：]\s*(?:"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|“[^”]*”|[^\s,，;；\]}}]+)''',
    re.IGNORECASE,
)
URL = re.compile(r"\b(?:https?|ftp|wss?)://[^\s<>\"'“”,，;；)\]]+", re.IGNORECASE)
EMAIL = re.compile(r"[\w.%+-]+@[\w.-]+\.[A-Za-z]{2,}")
IPV4 = re.compile(r"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?(?![\w.])")
UUID = re.compile(r"\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b", re.IGNORECASE)
TIMESTAMP = re.compile(rf"\b(?:{DATE_TIME}|\d{{2}}:\d{{2}}:\d{{2}}(?:[.,]\d{{3}})?)\b")
MARKUP = re.compile(r"</?(?:div|span|font|b|strong|p|br)\b[^>]*>", re.IGNORECASE)
NUMBER = re.compile(r"\d+(?:\.\d+)?")


@dataclass(frozen=True, slots=True)
class Message:
    text: str
    family: str
    label: str = "other"
    entity: str = ""
    diagnostic: bool = False
    reset: bool = False


def clean(text):
    text = MARKUP.sub(" ", text)
    text = PRIVATE_FIELD.sub("<private>", text)
    text = QUOTED_PATH.sub("<path>", text)
    text = URL.sub("<url>", text)
    text = UNQUOTED_PATH.sub("<path>", text)
    text = EMAIL.sub("<email>", text)
    text = IPV4.sub("<ip>", text)
    text = UUID.sub("<id>", text)
    text = TIMESTAMP.sub("<time>", text)
    return " ".join(text.split())[:MAX_TEXT]


def bettergi(lines):
    header = None
    for number, raw in lines:
        if match := BGI_HEADER.fullmatch(raw):
            header = match.groups()
            continue
        if not header or not raw:
            continue
        level, entity = header
        header = None
        if level in DEBUG or SEPARATOR.fullmatch(raw) or raw.startswith(("[ONNX]", "[GpuAuto]")):
            continue
        label = next((kind for kind, rule in BGI_LABELS if rule.search(raw)), "other")
        # Async continuations may log from a different thread in the same process.
        entity = re.sub(r":T\d+$", "", entity)
        yield number, Message(raw, "bettergi", label, entity, level in WARN)


def march7th(lines):
    for number, raw in lines:
        level = ""
        if match := MARCH_LINE.fullmatch(raw):
            level, raw = match.groups()
        if (not raw or level in DEBUG or SEPARATOR.fullmatch(raw)
                or re.match(r"^(?:winotify|config-watch|config-save)\b", raw, re.IGNORECASE)):
            continue
        label = "other"
        if match := MARCH_BOX.fullmatch(raw):
            raw = match[1]
            if SEPARATOR.fullmatch(raw):
                continue
            label = "start" if raw != "停止运行" else "other"
        elif match := MARCH_STEP.fullmatch(raw):
            raw = match[1] or match[2]
            label = "complete" if match[1] == "完成" else "progress" if match[1] else "other"
        elif MARCH_FAILURE.match(raw) and not RECOVERABLE.search(raw):
            label = "failure"
        elif MARCH_PROGRESS.search(raw):
            label = "progress"
        elif not level:
            continue
        yield number, Message(raw, "march7th", label, diagnostic=level in WARN, reset=label == "start")


def event_details(body, number, report):
    if match := DETAILS.search(body):
        try:
            details, _ = JSON.raw_decode(body, match.end())
            return details
        except (ValueError, RecursionError) as error:
            report(number, "event-details", type(error).__name__)
    return {}


def string_field(fields, key):
    value = fields.get(key)
    return value if isinstance(value, str) else ""


def maa_kernel(level, file, body, active, number, report):
    if level in DEBUG or "[message=" in body:
        return None
    if match := EVENT.search(body):
        event = match[1]
        fields = event_details(body, number, report)
        entry = string_field(fields, "entry")
        task_id = fields.get("task_id")
        entity = str(task_id) if type(task_id) in (int, str) and task_id else entry
        if entry and entity == entry:
            matching = [key for key, name in active.items() if name == entry]
            if len(matching) == 1:
                entity = matching[0]
        if not entity and len(active) == 1:
            entity = next(iter(active))
        focus = fields.get("focus")
        if isinstance(focus, dict):
            focus = focus.get(event) or (next(iter(focus.values())) if len(focus) == 1 else "")
        focus = focus if isinstance(focus, str) else ""
        label = TASK_EVENTS.get(event, "other")
        if label == "start" and entity:
            active[entity] = entry
            if len(active) > MAX_ENTITIES:
                active.popitem(last=False)
        elif label in {"complete", "failure"}:
            entry = entry or active.get(entity, "")
            active.pop(entity, None)
        name = string_field(fields, "name")
        reason = string_field(fields, "reason")
        if event == "Node.PipelineNode.Starting":
            label = "progress"
        recoverable = event in {"Node.Recognition.Failed", "Node.PipelineNode.Failed"}
        if label == "other" and not (focus or recoverable):
            return None
        # The original event key is message content. Removing it would leave
        # identical task names on start and completion records.
        values = dict.fromkeys(value for value in (entry, name, focus, reason) if value)
        text = " · ".join((f"[msg={event}]", *values))
        return Message(text, "maafw", label, entity, recoverable or level in WARN)

    if (not body or body.startswith(("| enter", "| leave", "reco [result=", "Skip ensure_window_on_screen"))
            or file.rsplit("/", 1)[-1] in {"GpuOptionWin32.cpp", "PseudoMinimizeHelper.cpp", "SeizeInput.cpp"}):
        return None
    entity = next(iter(active)) if len(active) == 1 else ""
    return Message(body, "maafw", entity=entity, diagnostic=level in WARN)


def maa(lines, source, report):
    active = OrderedDict()
    for number, raw in lines:
        if match := MAA_KERNEL.fullmatch(raw):
            if message := maa_kernel(*match.groups(), active, number, report):
                yield number, message
        elif source == "maabbb" and (match := MAA_GUI.fullmatch(raw)):
            level, file, body = match.groups()
            file = re.split(r"[/\\]", file)[-1]
            if file == "notice.py" or body.startswith("[LogImage]"):
                continue
            business = file == "logoutput_widget.py"
            if business and (prefix := GUI_LEVEL.match(body)):
                level, body = prefix[1], body[prefix.end():]
            if level in DEBUG or (not business and level not in WARN):
                continue
            label = "other"
            if business and GUI_START.match(body):
                label = "start"
            elif business and body.startswith("所有任务都已完成"):
                label = "complete"
            elif GUI_FAILURE.match(body) and not RECOVERABLE.search(body):
                label = "failure"
            yield number, Message(body, "mfw", label, diagnostic=level in WARN, reset=label == "start")


def read_lines(log, size, digest, report):
    """Read the initial byte extent, ignoring any later appends."""
    number = 0
    while size:
        raw = log.readline(min(size, MAX_LINE_BYTES + 1))
        if not raw:
            raise ValueError("Input truncated during export")
        size -= len(raw)
        digest.update(raw)
        number += 1
        if len(raw) <= MAX_LINE_BYTES:
            encoding = "utf-8-sig" if number == 1 else "utf-8"
            try:
                text = raw.decode(encoding)
            except UnicodeDecodeError as error:
                report(number, "decode-utf8", f"invalid_byte_offset={error.start}")
                text = raw.decode(encoding, errors="replace")
            yield number, ARCHIVE.sub("", text.strip(), count=1)
        else:
            # An oversized physical line must also break pending parser state.
            report(number, "line-too-long", f"limit_bytes={MAX_LINE_BYTES}")
            while size and not raw.endswith(b"\n"):
                raw = log.readline(min(size, MAX_LINE_BYTES))
                if not raw:
                    raise ValueError("Input truncated during export")
                size -= len(raw)
                digest.update(raw)
            yield number, "\0"


def export_file(path, source, output, other_cap, totals, input_index):
    histories = OrderedDict()
    # Fixed-size counters bound template bookkeeping even on very varied logs.
    templates = bytearray(65_536)
    generic_other = other_count = 0
    with path.open("rb") as log:
        size = log.seek(0, os.SEEK_END)
        log.seek(0)
        digest = hashlib.sha256()
        remaining = size
        while remaining:
            chunk = log.read(min(remaining, 1024 * 1024))
            if not chunk:
                raise ValueError("Input truncated during snapshot")
            digest.update(chunk)
            remaining -= len(chunk)
        snapshot = digest.hexdigest()

        def report(number, stage, detail):
            print(f"[log-extract] source={source} input={input_index} snapshot={snapshot} line={number} stage={stage} {detail}",
                  file=sys.stderr)

        log.seek(0)
        digest = hashlib.sha256()
        lines = read_lines(log, size, digest, report)
        if source == "bettergi":
            messages = bettergi(lines)
        elif source == "march7th":
            messages = march7th(lines)
        else:
            messages = maa(lines, source, report)
        for number, message in messages:
            text = clean(message.text)
            if not text or "\0" in text or SEPARATOR.fullmatch(text):
                continue
            key = (message.family, message.entity)
            if message.reset or key not in histories:
                histories[key] = deque(maxlen=2)
            histories.move_to_end(key)
            if len(histories) > MAX_ENTITIES:
                histories.popitem(last=False)
            history = histories[key]
            context = list(history)
            if not history or history[-1] != text:
                history.append(text)
            if message.label == "other":
                diagnostic = message.diagnostic or RECOVERABLE.search(text)
                # Reserve part of the budget for warnings and recoverable negatives.
                if other_count >= other_cap or (not diagnostic and generic_other >= (other_cap + 1) // 2):
                    continue
            template = NUMBER.sub("#", text.casefold())
            bucket = hashlib.blake2s(f"{message.family}\0{message.label}\0{template}".encode(), digest_size=2).digest()
            index = int.from_bytes(bucket)
            limit = 3 if message.label == "other" else 8
            if templates[index] >= limit:
                continue
            templates[index] += 1
            if message.label == "other":
                other_count += 1
                generic_other += not diagnostic
            row = dict(text=text, context=context, label=message.label, source=source,
                       family=message.family, snapshot=snapshot, line=number)
            output.write(json.dumps(row, ensure_ascii=False) + "\n")
            totals[message.label] += 1
        if digest.hexdigest() != snapshot:
            raise ValueError("Input changed during export")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", required=True, choices=SOURCES)
    parser.add_argument("--logs", required=True, nargs="+", type=Path, metavar="FILE")
    parser.add_argument("--out", required=True, type=Path, metavar="JSONL")
    parser.add_argument("--other-per-file", type=int, default=200, help="upper bound for other rows per file")
    args = parser.parse_args()
    if args.other_per_file < 0:
        parser.error("--other-per-file must be nonnegative")

    totals = Counter(dict.fromkeys(LABELS, 0))
    temp_path = None
    input_index = 0
    stage = "check-inputs"
    try:
        for input_index, path in enumerate(args.logs, 1):
            if path.resolve() == args.out.resolve() or (args.out.exists() and path.samefile(args.out)):
                raise ValueError("Output must differ from all inputs")
        stage, input_index = "open-staging", 0
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n", delete=False,
                                         dir=args.out.parent) as output:
            temp_path = Path(output.name)
            stage = "export-input"
            for input_index, path in enumerate(args.logs, 1):
                export_file(path, args.source, output, args.other_per_file, totals, input_index)
            stage, input_index = "flush-staging", 0
        stage = "publish-output"
        temp_path.replace(args.out)
        temp_path = None
    except (OSError, ValueError) as error:
        # OS errors can embed private local filenames.
        reason = error.strerror if isinstance(error, OSError) else error
        parser.exit(1, f"[log-extract] stage={stage} input={input_index} {error_identity(error)} reason={reason}\n")
    finally:
        if temp_path is not None:
            try:
                temp_path.unlink(missing_ok=True)
            except OSError as error:
                print(f"[log-extract] stage=cleanup-staging {error_identity(error)}", file=sys.stderr)
    print(json.dumps({"files": len(args.logs), "rows": totals.total(), "labels": totals}))


def error_identity(error):
    return f"error={type(error).__name__} errno={getattr(error, 'errno', None)} winerror={getattr(error, 'winerror', None)}"


if __name__ == "__main__":
    main()
