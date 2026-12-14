#!/usr/bin/env python3
"""把 PE 的清单改成 requireAdministrator —— 专用于 Inno 的编译器模板 SetupLdr.e32/e64。

背景：Inno 生成的 setup.exe 外层清单写死 asInvoker，PrivilegesRequired=admin 只是让
它「启动之后再 runas 一次」。想让安装包像主程序一样「双击即弹 UAC / 带盾牌图标」，
只能改引导器清单。改**编好的** setup.exe 做不到（见下），所以改**编译器模板**，
再由 ISCC 拿模板拼出真正带 requireAdministrator 的安装包。

⚠️ 绝对不要拿这个脚本去改编好的 setup.exe：
    Inno 的 setup.exe = PE 引导器 + 追加在文件尾的安装数据。
    mt.exe 与 Win32 的 UpdateResource 都会在写回时**丢掉整段追加数据** ——
    实测 75MB 的安装包被截成 1,000,448 字节，双击只会报「安装数据损坏」。
    本脚本因此先算「镜像结束位置」，只要发现文件尾部有追加数据就直接拒绝。

用法：
    # 改模板（CI 里在复制出来的编译器目录上做，不动 Program Files）
    python patch_setup_manifest.py "<inno 目录>/SetupLdr.e32" "<inno 目录>/SetupLdr.e64"

    # 只校验编好的安装包确实要求管理员（不改文件；CI 用来兜底）
    python patch_setup_manifest.py dist/Yomori-2.1.0-setup.exe --expect-admin

退出码：0 = 成功/符合预期；1 = 有文件失败或不符合预期。
"""

from __future__ import annotations

import argparse
import ctypes
import os
import shutil
import struct
import sys
import tempfile
from ctypes import wintypes

RT_MANIFEST = 24
AS_INVOKER = b'level="asInvoker"'
REQUIRE_ADMIN = b'level="requireAdministrator"'

# ── Win32 ────────────────────────────────────────────────────────────────
k32 = ctypes.WinDLL("kernel32", use_last_error=True)

k32.BeginUpdateResourceW.argtypes = [wintypes.LPCWSTR, wintypes.BOOL]
k32.BeginUpdateResourceW.restype = wintypes.HANDLE
k32.UpdateResourceW.argtypes = [
    # ⚠️ lpType / lpName 必须声明成 LPVOID 而不是 LPCWSTR：它们走的是 MAKEINTRESOURCE
    #    （把整数 ID 塞进指针位），声明成 LPCWSTR 时 ctypes 会拒绝 c_void_p
    #    （报 "argument 3: TypeError" —— 只在真正写盘时才触发，--expect-admin 查不出来）。
    wintypes.HANDLE, wintypes.LPVOID, wintypes.LPVOID, wintypes.WORD,
    wintypes.LPVOID, wintypes.DWORD]
k32.UpdateResourceW.restype = wintypes.BOOL
k32.EndUpdateResourceW.argtypes = [wintypes.HANDLE, wintypes.BOOL]
k32.EndUpdateResourceW.restype = wintypes.BOOL
k32.LoadLibraryExW.argtypes = [wintypes.LPCWSTR, wintypes.HANDLE, wintypes.DWORD]
k32.LoadLibraryExW.restype = wintypes.HMODULE
k32.FreeLibrary.argtypes = [wintypes.HMODULE]
k32.FreeLibrary.restype = wintypes.BOOL
k32.FindResourceExW.argtypes = [wintypes.HMODULE, wintypes.LPVOID, wintypes.LPVOID, wintypes.WORD]
k32.FindResourceExW.restype = wintypes.HANDLE
k32.LoadResource.argtypes = [wintypes.HMODULE, wintypes.HANDLE]
k32.LoadResource.restype = wintypes.HANDLE
k32.LockResource.argtypes = [wintypes.HANDLE]
k32.LockResource.restype = wintypes.LPVOID
k32.SizeofResource.argtypes = [wintypes.HMODULE, wintypes.HANDLE]
k32.SizeofResource.restype = wintypes.DWORD

ENUM_LANG_PROC = ctypes.WINFUNCTYPE(
    wintypes.BOOL, wintypes.HMODULE, wintypes.LPVOID, wintypes.LPVOID,
    wintypes.WORD, wintypes.LPARAM)
k32.EnumResourceLanguagesW.argtypes = [
    wintypes.HMODULE, wintypes.LPVOID, wintypes.LPVOID, ENUM_LANG_PROC, wintypes.LPARAM]
k32.EnumResourceLanguagesW.restype = wintypes.BOOL

LOAD_LIBRARY_AS_DATAFILE = 0x00000002
LOAD_LIBRARY_AS_IMAGE_RESOURCE = 0x00000020


class ManifestError(RuntimeError):
    """A failed validation or Win32 resource operation."""


def resource_error(operation: str) -> ManifestError:
    code = ctypes.get_last_error()
    return ManifestError(f"{operation} 失败（Win32 {code}）")


def make_int_resource(ident: int):
    """MAKEINTRESOURCE：把整数 ID 塞进指针参数（ctypes 的通用写法）。"""
    return ctypes.cast(ctypes.c_void_p(ident), wintypes.LPVOID)


def pe_overlay_offset(path: str) -> int:
    """返回 PE 镜像结束位置（= Inno 追加数据起点）的字节偏移。"""
    with open(path, "rb") as f:
        file_size = os.fstat(f.fileno()).st_size
        mz = f.read(0x40)
        if mz[:2] != b"MZ":
            raise ManifestError("读取 DOS 头：缺少 MZ 签名")
        if len(mz) < 0x40:
            raise ManifestError(f"读取 DOS 头：只读到 {len(mz)} / 64 字节")
        e_lfanew = struct.unpack_from("<I", mz, 0x3C)[0]
        if e_lfanew < 0x40 or e_lfanew + 24 > file_size:
            raise ManifestError(f"读取 COFF 头：偏移 {e_lfanew} 超出文件边界（{file_size} 字节）")
        f.seek(e_lfanew)
        pe = f.read(24)
        if len(pe) != 24 or pe[:4] != b"PE\0\0":
            raise ManifestError("读取 COFF 头：头部不完整或缺少 PE 签名")
        n_sections = struct.unpack_from("<H", pe, 6)[0]
        opt_size = struct.unpack_from("<H", pe, 20)[0]
        optional_offset = e_lfanew + 24
        section_table_end = optional_offset + opt_size + n_sections * 40
        if opt_size < 64 or n_sections == 0 or section_table_end > file_size:
            raise ManifestError(f"读取 PE 节表：可选头长 {opt_size}，节数 {n_sections}，表尾 {section_table_end}，文件长 {file_size}")
        optional = f.read(opt_size)
        if len(optional) != opt_size or struct.unpack_from("<H", optional)[0] not in (0x10B, 0x20B):
            raise ManifestError("读取 PE 可选头：头部不完整或 Magic 无效")
        headers_size = struct.unpack_from("<I", optional, 60)[0]
        if not section_table_end <= headers_size <= file_size:
            raise ManifestError(f"校验 PE 头大小：SizeOfHeaders 为 {headers_size}，表尾 {section_table_end}，文件长 {file_size}")
        end = headers_size
        for index in range(1, n_sections + 1):
            s = f.read(40)
            if len(s) != 40:
                raise ManifestError(f"读取 PE 第 {index} 节：节表条目截断")
            raw_size, raw_ptr = struct.unpack_from("<II", s, 16)
            if raw_size:
                if raw_ptr < headers_size or raw_ptr + raw_size > file_size:
                    raise ManifestError(f"校验 PE 第 {index} 节：数据偏移 {raw_ptr}、长度 {raw_size} 超出镜像边界")
                end = max(end, raw_ptr + raw_size)
        return end


def read_manifest(path: str) -> tuple[int, bytes]:
    """读出第一个 RT_MANIFEST 资源的 (语言 ID, 内容)。"""
    mod = k32.LoadLibraryExW(os.path.abspath(path), None, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE)
    if not mod:
        raise resource_error("LoadLibraryExW 打开资源")
    try:
        langs: list[int] = []

        def _cb(_h, _t, _n, lang, _p):
            langs.append(int(lang) & 0xFFFF)
            return True

        cb = ENUM_LANG_PROC(_cb)  # 必须留引用，别让回调被回收
        if not k32.EnumResourceLanguagesW(mod, make_int_resource(RT_MANIFEST), make_int_resource(1), cb, 0):
            raise resource_error("EnumResourceLanguagesW 枚举 RT_MANIFEST #1")
        if not langs:
            raise ManifestError("枚举 RT_MANIFEST #1：没有找到资源语言")

        # ⚠️ 必须用 FindResourceExW：Inno 的清单资源挂在 1033 下，
        #    语言中立的 FindResourceW 会因为「当前语言没有该资源」直接 1813 失败
        res = k32.FindResourceExW(mod, make_int_resource(RT_MANIFEST),
                                  make_int_resource(1), langs[0])
        if not res:
            raise resource_error(f"FindResourceExW 查找清单语言 0x{langs[0]:04x}")
        size = k32.SizeofResource(mod, res)
        if not size:
            raise resource_error("SizeofResource 读取清单长度")
        loaded = k32.LoadResource(mod, res)
        if not loaded:
            raise resource_error("LoadResource 加载清单")
        ptr = k32.LockResource(loaded)
        if not ptr:
            raise ManifestError("LockResource 未返回清单数据")
        return langs[0], ctypes.string_at(ptr, size)
    finally:
        if not k32.FreeLibrary(mod):
            error = resource_error("FreeLibrary 释放清单资源")
            print(f"[warn] {path}: {error}", file=sys.stderr)


def check_admin(path: str) -> bool:
    """只校验：清单里必须是 requireAdministrator，且不能还有 asInvoker。"""
    lang, data = read_manifest(path)
    if REQUIRE_ADMIN in data and AS_INVOKER not in data:
        print(f"[ok] {path}: 清单要求管理员（语言 0x{lang:04x}）")
        return True
    print(f"[!] {path}: 清单不是 requireAdministrator（语言 0x{lang:04x}）", file=sys.stderr)
    return False


def patch(path: str, dry_run: bool) -> bool:
    original = os.stat(path)
    before_size = original.st_size
    overlay_off = pe_overlay_offset(path)

    # ⚠️ 有追加数据就先拒绝：UpdateResource / mt.exe 写回时会把整段追加数据丢掉。
    #    Inno 编好的 setup.exe 就是这样（尾部是安装数据），只有编译器模板
    #    SetupLdr.e32/e64 是干净的 PE。
    if overlay_off != before_size:
        print(f"[!] {path}: 文件尾部有 {before_size - overlay_off} 字节追加数据，"
              f"改它会丢数据 —— 请改 Inno 的 SetupLdr 模板，别改编好的安装包", file=sys.stderr)
        return False

    lang, data = read_manifest(path)
    if REQUIRE_ADMIN in data and AS_INVOKER not in data:
        print(f"[ok] {path}: 清单已经是 requireAdministrator（语言 0x{lang:04x}），跳过")
        return True
    if REQUIRE_ADMIN in data or data.count(AS_INVOKER) != 1:
        print(f"[!] {path}: 清单执行级别不唯一（asInvoker {data.count(AS_INVOKER)}，"
              f"requireAdministrator {data.count(REQUIRE_ADMIN)}）", file=sys.stderr)
        return False

    new_data = data.replace(AS_INVOKER, REQUIRE_ADMIN)
    print(f"[..] {path}: 清单 {len(data)} → {len(new_data)} 字节（语言 0x{lang:04x}）")
    if dry_run:
        print(f"[dry] {path}: 不写盘")
        return True

    stage = "创建模板暂存文件"
    temporary = None
    try:
        fd, temporary = tempfile.mkstemp(prefix=".setup-manifest-", suffix=".tmp", dir=os.path.dirname(os.path.abspath(path)))
        os.close(fd)
        stage = "复制模板"
        shutil.copy2(path, temporary)

        stage = "校验暂存模板"
        if (os.path.getsize(temporary) != before_size or pe_overlay_offset(temporary) != before_size
                or read_manifest(temporary) != (lang, data)):
            raise ManifestError("暂存模板的结构或清单与首次读取不一致")

        stage = "写入模板清单"
        write_manifest(temporary, lang, new_data, path)

        stage = "回读模板清单与 PE 边界"
        after_size = os.path.getsize(temporary)
        after_off = pe_overlay_offset(temporary)
        if after_size < before_size or after_off != after_size:
            raise ManifestError(f"写回后 PE 大小异常（写入前 {before_size}，写入后 {after_size}，镜像结束于 {after_off}）")
        lang2, data2 = read_manifest(temporary)
        if lang2 != lang or data2 != new_data:
            raise ManifestError(f"写回后清单与目标内容不同（原语言 0x{lang:04x}，回读语言 0x{lang2:04x}）")

        stage = "替换模板"
        current = os.stat(path)
        if (current.st_dev, current.st_ino, current.st_size, current.st_mtime_ns) != (
                original.st_dev, original.st_ino, original.st_size, original.st_mtime_ns):
            raise ManifestError("原模板已被其他操作修改")
        os.replace(temporary, path)
        temporary = None
    except (ManifestError, OSError) as error:
        raise ManifestError(f"{stage}：{error}") from error
    finally:
        if temporary is not None:
            try:
                os.unlink(temporary)
            except FileNotFoundError:
                pass
            except OSError as error:
                print(f"[warn] {path}: 清理模板暂存文件失败：{error}", file=sys.stderr)

    print(f"[ok] {path}: requireAdministrator 写入成功（{before_size} → {after_size} 字节，"
          f"无追加数据）")
    return True


def write_manifest(path: str, lang: int, data: bytes, source: str) -> None:
    handle = k32.BeginUpdateResourceW(path, False)
    if not handle:
        raise resource_error("BeginUpdateResourceW 打开暂存模板")
    try:
        if not k32.UpdateResourceW(handle, make_int_resource(RT_MANIFEST), make_int_resource(1), lang, data, len(data)):
            raise resource_error("UpdateResourceW 更新清单")
    except BaseException:
        if not k32.EndUpdateResourceW(handle, True):
            error = resource_error("EndUpdateResourceW 放弃更新")
            print(f"[warn] {source}: {error}", file=sys.stderr)
        raise
    if not k32.EndUpdateResourceW(handle, False):
        raise resource_error("EndUpdateResourceW 提交暂存模板")


def main() -> int:
    ap = argparse.ArgumentParser(description="把 PE 清单改成 requireAdministrator（用于 Inno 的 SetupLdr 模板）")
    ap.add_argument("files", nargs="+", help="PE 文件路径（可多个）")
    ap.add_argument("--dry-run", action="store_true", help="只检查并打印，不写盘")
    ap.add_argument("--expect-admin", action="store_true",
                    help="不改文件，只断言清单要求管理员（校验编好的安装包用）")
    args = ap.parse_args()

    failed = []
    for path in args.files:
        try:
            ok = check_admin(path) if args.expect_admin else patch(path, args.dry_run)
        except (ManifestError, OSError) as error:
            operation = "校验安装包清单" if args.expect_admin else "处理引导模板"
            print(f"[!] {path}: {operation}失败：{error}", file=sys.stderr)
            ok = False
        if not ok:
            failed.append(path)

    if failed:
        print(f"\n失败 {len(failed)} 个：{', '.join(failed)}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
