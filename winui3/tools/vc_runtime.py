"""Stage the pinned Microsoft x64 redistributable for the final Yomori package."""
from __future__ import annotations

import hashlib
import io
import json
import time
import urllib.request
import zipfile
from pathlib import Path

from verify_native_runtime import PEImage

LOCK = Path(__file__).resolve().parents[1] / "native-deps" / "vc-runtime.lock.json"
REQUIRED = {"msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll"}


def _download(url: str) -> bytes:
    for attempt in range(3):
        try:
            with urllib.request.urlopen(url, timeout=60) as response:
                return response.read()
        except OSError as exc:
            if attempt == 2:
                raise SystemExit(f"下载微软 VC++ 再分发包失败：{url} ({exc})") from exc
            time.sleep(2 ** attempt)


def _members(bundle: bytes, lock: dict) -> dict[str, bytes]:
    if hashlib.sha256(bundle).hexdigest() != lock["sha256"]:
        raise SystemExit("VC++ 再分发包 SHA-256 与发布锁不符")
    if set(lock["files"]) != REQUIRED:
        raise SystemExit("VC++ 再分发文件清单与预期不符")
    files = {}
    with zipfile.ZipFile(io.BytesIO(bundle)) as archive:
        for name, expected in lock["files"].items():
            entry = lock["directory"] + name
            if archive.namelist().count(entry) != 1:
                raise SystemExit(f"VC++ 再分发包成员缺失或重复：{entry}")
            data = archive.read(entry)
            if hashlib.sha256(data).hexdigest() != expected:
                raise SystemExit(f"VC++ 运行库 SHA-256 与发布锁不符：{name}")
            files[name] = data
    return files


def stage(app: Path, archive: Path | None = None) -> str:
    lock = json.loads(LOCK.read_text(encoding="utf-8"))
    minimum = (14, 52)  # The locked shared RDP runtime, including the VS 17.10 mutex change.
    bridge = PEImage(app / "ycn_rdp.dll")
    version = tuple(map(int, lock["version"].split(".")[:2]))
    if version < max(minimum, bridge.linker_version):
        raise SystemExit(f"VC++ {lock['version']} 低于桥接要求，链接器 {bridge.linker_version}，请更新 {LOCK.name}")

    bundle = archive.read_bytes() if archive else _download(lock["url"])
    files = _members(bundle, lock)
    for name, data in files.items():
        target = app / name
        target.write_bytes(data)
        image = PEImage(target)
        if image.machine != 0x8664 or not image.pe32_plus:
            raise SystemExit(f"VC++ 运行库不是 Windows x64：{name}")
    print(f"已随包部署 VC++ x64 {lock['version']}：{', '.join(files)}")
    return lock["version"]
