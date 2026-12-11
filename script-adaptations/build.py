"""Validate individual script adaptations and assemble the client payload."""

import argparse
import base64
import json
import re
import struct
import sys
import zlib
from pathlib import Path
from urllib.parse import urlsplit


ROOT = Path(__file__).resolve().parent
MAX_PACKAGE_BYTES = 1024 * 1024
KEY = re.compile(r"[a-z0-9][a-z0-9_-]{0,63}", re.I | re.ASCII)
REPOSITORY = re.compile(r"[a-z0-9_.-]+/[a-z0-9_.-]+", re.I | re.ASCII)
COMMAND = "id name args summary precondition primary timeoutMinutes volatile verified requiresFile monitor placeholders"
LOG = "dirs pattern encoding followTail recursive keywords enabled summary source checkedOn confidence"
COMMON = "name entries source checkedOn commands manualHint log cleanup"
DISPLAY_KINDS = {"Notice", "Node", "TaskStart", "TaskDone", "TaskFail", "Warn"}


def require(condition, location, message):
    if not condition:
        raise ValueError(f"{location}: {message}")


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, key, "重复字段")
        result[key] = value
    return result


def read(path):
    try:
        return json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique_object)
    except (ValueError, OSError) as error:
        raise ValueError(f"{path}: {error}") from error


def fields(value, names, location):
    require(isinstance(value, dict), location, "需要 JSON 对象")
    for unknown in value.keys() - set(names.split()):
        require(False, f"{location}.{unknown}", "未知字段")


def array(value, location, limit=256):
    require(isinstance(value, list) and len(value) <= limit, location, f"需要数组，最多 {limit} 项")
    return value


def text(value, location, allow_empty=False, limit=2048):
    require(isinstance(value, str) and len(value) <= limit and (allow_empty or value.strip())
            and not any(ord(ch) < 32 for ch in value), location, "需要长度有效的单行文本")
    return value


def identifier(value, location):
    require(KEY.fullmatch(text(value, location)), location, "需要字母、数字、连字符或下划线组成的 ID")
    return value.lower()


def leaf(value, location, glob=False):
    invalid = '<>:"/\\|' if glob else '<>:"/\\|?*'
    value = text(value, location, limit=255)
    require(not any(ch in invalid for ch in value) and not value.endswith((".", " "))
            and not re.fullmatch(r"(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?", value, re.I),
            location, "需要单个文件名，不能包含目录或设备名")
    return value


def relative(value, location):
    for part in re.split(r"[\\/]", text(value, location, limit=512)):
        leaf(part, location)


def strings(value, location, checker=text):
    return [checker(item, f"{location}[{i}]") for i, item in enumerate(array(value, location))]


def optional_text(value, keys, location):
    for key in keys.split():
        if key in value:
            text(value[key], f"{location}.{key}", allow_empty=True)


def optional_bools(value, keys, location):
    for key in keys.split():
        if key in value:
            require(type(value[key]) is bool, f"{location}.{key}", "需要布尔值")


def log(value, location):
    fields(value, LOG, location)
    strings(value.get("dirs", ["debug", "logs", "log"]), f"{location}.dirs", relative)
    for pattern in text(value.get("pattern", "*.log"), f"{location}.pattern").split(";"):
        leaf(pattern.strip(), f"{location}.pattern", glob=True)
    require(value.get("encoding", "auto") in ("auto", "utf8", "gbk"), f"{location}.encoding", "可选 auto、utf8、gbk")
    require(value.get("confidence", "guess") in ("measured", "source", "framework", "guess"),
            f"{location}.confidence", "未知置信度")
    strings(value.get("keywords", []), f"{location}.keywords")
    optional_bools(value, "followTail recursive enabled", location)
    optional_text(value, "summary source checkedOn", location)


def commands(value, location):
    ids = set()
    for index, command in enumerate(array(value, location, 64)):
        item = f"{location}[{index}]"
        fields(command, COMMAND, item)
        key = identifier(command.get("id"), f"{item}.id")
        require(key not in ids, f"{item}.id", "重复 ID")
        ids.add(key)
        text(command.get("name"), f"{item}.name")
        args = text(command.get("args", ""), f"{item}.args", allow_empty=True)
        first = args.strip().split(maxsplit=1)[0].lower() if args.strip() else ""
        require(not any(ch in args for ch in "&|<>^%!") and not re.search(r"[\\/:]|\.(exe|bat|cmd|py)\b", first),
                f"{item}.args", "只填写已选脚本的参数")
        optional_bools(command, "primary volatile verified", item)
        timeout = command.get("timeoutMinutes", 0)
        require(type(timeout) is int and 0 <= timeout <= 1440, f"{item}.timeoutMinutes", "需要 0 到 1440 的整数")
        optional_text(command, "summary precondition", item)
        if command.get("requiresFile"):
            relative(command["requiresFile"], f"{item}.requiresFile")
        if "monitor" in command:
            monitor = command["monitor"]
            fields(monitor, "kind keywords windowProcessKeyword", f"{item}.monitor")
            require(monitor.get("kind") in {"process", "window", "direct"}, f"{item}.monitor.kind", "未知监控类型")
            strings(monitor.get("keywords", []), f"{item}.monitor.keywords")
            if "windowProcessKeyword" in monitor:
                require(monitor["kind"] == "window" and monitor["windowProcessKeyword"] == "ok"
                        and not monitor.get("keywords"), f"{item}.monitor.windowProcessKeyword",
                        "OK 脚本主窗口监控使用独立的进程关键词")
        for placeholder in array(command.get("placeholders", []), f"{item}.placeholders", 16):
            fields(placeholder, "key label required", f"{item}.placeholders")
            text(placeholder.get("key"), f"{item}.placeholders.key")
            optional_text(placeholder, "label", f"{item}.placeholders")
            optional_bools(placeholder, "required", f"{item}.placeholders")


def common(value, location):
    text(value.get("name"), f"{location}.name", limit=120)
    strings(value.get("entries", []), f"{location}.entries", leaf)
    commands(value.get("commands", []), f"{location}.commands")
    optional_text(value, "source checkedOn manualHint", location)
    if "log" in value:
        log(value["log"], f"{location}.log")
    if "cleanup" in value:
        cleanup = value["cleanup"]
        fields(cleanup, "launcher main game summary source checkedOn confidence", f"{location}.cleanup")
        for key in ("launcher", "main", "game"):
            strings(cleanup.get(key, []), f"{location}.cleanup.{key}", leaf)
        optional_text(cleanup, "summary source checkedOn confidence", f"{location}.cleanup")


def rules(project, location):
    for index, rule in enumerate(array(project.get("logRules", []), f"{location}.logRules", 24)):
        item = f"{location}.logRules[{index}]"
        fields(rule, "file contains regex text kind", item)
        leaf(rule.get("file"), f"{item}.file", glob=True)
        require(("contains" in rule) != ("regex" in rule), item, "请填写 contains 或 regex 中的一项")
        output = text(rule.get("text"), f"{item}.text", limit=240)
        require(rule.get("kind", "Notice") in DISPLAY_KINDS, f"{item}.kind", "未知面板展示类型")
        if "contains" in rule:
            text(rule["contains"], f"{item}.contains", limit=240)
        else:
            pattern = text(rule["regex"], f"{item}.regex", limit=400)
            try:
                compiled = re.compile(re.sub(r"\(\?<([a-zA-Z]\w*)>", r"(?P<\1>", pattern))
            except re.error as error:
                raise ValueError(f"{item}.regex: {error}") from error
            require(set(re.findall(r"\$\{(\w+)\}", output)) <= compiled.groupindex.keys(),
                    f"{item}.text", "引用了未定义的命名捕获")


def collect(rev, min_app_version):
    frontend_file = ROOT / "frontends.json"
    frontends = array(read(frontend_file), frontend_file)
    frontend_ids = {}
    for index, frontend in enumerate(frontends):
        item = f"{frontend_file}[{index}]"
        fields(frontend, f"id {COMMON}", item)
        key = identifier(frontend.get("id"), f"{item}.id")
        require(key not in frontend_ids, f"{item}.id", "重复前端 ID")
        frontend_ids[key] = frontend
        common(frontend, item)

    fallback_file = ROOT / "logs-by-entry.json"
    fallback = array(read(fallback_file), fallback_file)
    for index, entry in enumerate(fallback):
        item = f"{fallback_file}[{index}]"
        fields(entry, "entries log", item)
        strings(entry.get("entries"), f"{item}.entries", leaf)
        log(entry.get("log"), f"{item}.log")

    projects = {}
    paths = sorted((ROOT / "projects").rglob("*.json"))
    require(0 < len(paths) <= 512, ROOT, "需要 1 到 512 个脚本配置")
    for path in paths:
        item = str(path)
        require(path.parent == ROOT / "projects", item, "项目 JSON 直接放在 projects 目录")
        key = identifier(path.stem, item)
        require(key == path.stem and key not in projects, item, "项目文件名使用唯一的小写 ID")
        project = read(path)
        fields(project, f"{COMMON} game frontend mirrorChyanRid download installer logRules", item)
        common(project, item)
        text(project.get("game"), f"{item}.game", limit=120)
        require(bool(project.get("entries")), f"{item}.entries", "至少填写一个入口文件名")
        url = urlsplit(text(project.get("source"), f"{item}.source"))
        require(url.scheme == "https" and url.hostname and not url.username and not url.password,
                f"{item}.source", "需要 HTTPS 项目页")
        if "frontend" in project:
            frontend = identifier(project["frontend"], f"{item}.frontend")
            require(frontend in frontend_ids, f"{item}.frontend", "找不到公共前端")
        if project.get("mirrorChyanRid"):
            identifier(project["mirrorChyanRid"], f"{item}.mirrorChyanRid")
        if "download" in project:
            download = project["download"]
            fields(download, "repository assetPatterns", f"{item}.download")
            repository = text(download.get("repository"), f"{item}.download.repository")
            require(REPOSITORY.fullmatch(repository) and not {".", ".."}.intersection(repository.split("/")),
                    f"{item}.download.repository", "填写 GitHub 的 owner/repo")
            for pattern in array(download.get("assetPatterns", []), f"{item}.download.assetPatterns", 16):
                leaf(pattern, f"{item}.download.assetPatterns", glob=True)
                require(pattern.lower().endswith((".zip", ".7z", ".exe")), f"{item}.download.assetPatterns",
                        "请选择 .zip、.7z 或 .exe 资产")
        if "installer" in project:
            installer = project["installer"]
            location = f"{item}.installer"
            fields(installer, "engine mirror", location)
            require(installer.get("engine") in ("nsis", "inno"), f"{location}.engine", "填写 nsis 或 inno")
            optional_bools(installer, "mirror", location)
            mirror = installer.get("mirror", False)
            require(not mirror or bool(project.get("mirrorChyanRid")), location, "镜像安装器需要 Mirror 酱资源 ID")
            patterns = project.get("download", {}).get("assetPatterns", [])
            require(mirror or any(pattern.lower().endswith(".exe") for pattern in patterns), location,
                    "需要已登记的 EXE 下载来源")
            require(any(entry.lower().endswith(".exe") for entry in project["entries"]), location,
                    "需要登记安装完成后的 EXE 入口")
        rules(project, item)
        projects[key] = {"id": key, **project}

    return {"schema": 1, "rev": rev, "minAppVersion": min_app_version,
            "frontends": frontends, "projects": list(projects.values()), "logsByEntry": fallback}, frontend_ids


def validate_icon(png, location):
    require(45 <= len(png) <= 32 * 1024 and png[:16] == b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR",
            location, "需要 32 KiB 以内的 PNG")
    width, height, depth, channels, compression, filtering, interlace = struct.unpack_from(">IIBBBBB", png, 16)
    require(32 <= width <= 128 and height == width and depth == 8 and channels in (2, 6)
            and (compression, filtering, interlace) == (0, 0, 0), location,
            "需要边长 32 至 128 的 8 位 RGB/RGBA 正方形 PNG，关闭隔行扫描")
    compressed = bytearray()
    offset = 8
    while len(png) - offset >= 12:
        length, kind = struct.unpack_from(">I4s", png, offset)
        end = offset + 8 + length
        require(end + 4 <= len(png), location, "PNG 数据截断")
        checksum = struct.unpack_from(">I", png, end)[0]
        require(zlib.crc32(png[offset + 4:end]) == checksum, location, "PNG 校验和无效")
        if kind == b"IDAT":
            compressed.extend(png[offset + 8:end])
        offset = end + 4
        if kind == b"IEND":
            require(offset == len(png) and length == 0, location, "PNG 结束块无效")
            stride = 1 + width * (4 if channels == 6 else 3)
            decoder = zlib.decompressobj()
            try:
                pixels = decoder.decompress(compressed, stride * height + 1)
            except zlib.error as error:
                raise ValueError(f"{location}: PNG 像素无法解码") from error
            require(decoder.eof and not decoder.unused_data and len(pixels) == stride * height
                    and all(value <= 4 for value in pixels[::stride]), location, "PNG 像素数据无效")
            return
    raise ValueError(f"{location}: PNG 缺少结束块")


def collect_icons(payload):
    directory = ROOT / "icons"
    index = directory / "SOURCES.md"
    sources = index.read_text(encoding="utf-8")
    expected = {project["id"] for project in payload["projects"]}
    icons = {}
    for path in sorted(directory.glob("*.png")):
        require(path.stem in expected, path, "图标需要对应项目 JSON")
        require(f"| `{path.stem}` |" in sources, path, "请在 icons/SOURCES.md 登记图标出处")
        png = path.read_bytes()
        validate_icon(png, path)
        icons[path.stem] = base64.b64encode(png).decode("ascii")
    return {"schema": 1, "rev": payload["rev"], "icons": icons}


def serialize(payload):
    data = (json.dumps(payload, indent=2, ensure_ascii=False) + "\n").encode("utf-8")
    require(len(data) < MAX_PACKAGE_BYTES - 1024, "payload", "适配包超过 1 MiB")
    return data


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--icons-output", type=Path)
    parser.add_argument("--rev", type=int, default=3)
    parser.add_argument("--min-app-version", default="0.0.0")
    parser.add_argument("--show", nargs="*", default=[])
    args = parser.parse_args()
    require(0 < args.rev <= 2147483647, "rev", "超出版本号范围")
    require(re.fullmatch(r"\d+\.\d+\.\d+", args.min_app_version), "minAppVersion", "需要三段版本号")
    payload, frontends = collect(args.rev, args.min_app_version)
    data = serialize(payload)
    icon_payload = collect_icons(payload)
    icons = serialize(icon_payload)
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_bytes(data)
    if args.icons_output:
        args.icons_output.parent.mkdir(parents=True, exist_ok=True)
        args.icons_output.write_bytes(icons)
    for project in payload["projects"]:
        if project["id"] not in args.show and "*" not in args.show:
            continue
        inherited = frontends.get(project.get("frontend", "").lower(), {})
        modes = [command.get("args", "") or "（无参数）" for command in
                 project.get("commands", []) + inherited.get("commands", [])]
        effective = project.get("log", inherited.get("log", {}))
        print(f"- {project['id']} · {project['name']}")
        print(f"  - 启动预设 {' / '.join(dict.fromkeys(modes)) or '手填'}")
        print(f"  - 日志 {' / '.join(effective.get('dirs', []))} · {effective.get('pattern', '—')}")
    print(f"校验通过 · {len(payload['projects'])} 个项目 · {len(payload['frontends'])} 个公共前端")
    print(f"图标校验通过 · {len(icon_payload['icons'])} 张")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    try:
        main()
    except (ValueError, OSError, TypeError) as e:
        sys.exit(str(e))
