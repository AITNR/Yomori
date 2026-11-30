#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""生成接近 12 MB 上限的 shot 消息，用于验证协议边界。

大样本**不入库**：生成到临时目录，测试时现做现删。
用法：
  python tools/agent-fixtures/gen_large_shot.py <输出文件> [目标总字节数，默认 11.5MB]
"""

import base64
import json
import struct
import sys
import zlib
from pathlib import Path

PNG_HEADER = b"\x89PNG\r\n\x1a\n"


def chunk(kind, data):
    body = kind + data
    return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)


def make_png(target_size):
    """构造一个合法但体积很大的 RGB PNG（IDAT 里塞随机数据）。"""
    import os

    width = height = 512
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    raw = b"\x00" + os.urandom(width * 3)  # 一行 filter=0 + RGB 像素
    # 反复写多行直到 IDAT 接近目标；PNG 解 marshalling 时不校验压缩率
    idat = zlib.compress(raw * ((target_size // len(raw)) + 1), 1)
    return PNG_HEADER + chunk(b"IHDR", ihdr) + chunk(b"IDAT", idat) + chunk(b"IEND", b"")


def main():
    out = Path(sys.argv[1]).resolve()
    target = int(sys.argv[2]) if len(sys.argv) > 2 else int(11.5 * 1024 * 1024)
    png = make_png(target)
    msg = {
        "type": "shot",
        "id": "a1b2c3d4e5f6",
        "taskName": "边界测试",
        "mime": "image/png",
        "width": 512,
        "height": 512,
        "data": base64.b64encode(png).decode("ascii"),
    }
    line = json.dumps(msg, ensure_ascii=False, separators=(",", ":")) + "\n"
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_bytes(line.encode("utf-8"))
    print(f"已生成 {out}（{len(line.encode('utf-8'))} 字节）")


if __name__ == "__main__":
    sys.exit(main())
