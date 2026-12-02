"""Verify that a Windows PE image and its PDB have the same CodeView GUID and age."""

from __future__ import annotations

import argparse
import ctypes
from ctypes import wintypes
from pathlib import Path
import sys
import uuid


class SymbolIndex(ctypes.Structure):
    _fields_ = [
        ("size_of_struct", wintypes.DWORD),
        ("file", wintypes.WCHAR * 261),
        ("stripped", wintypes.BOOL),
        ("timestamp", wintypes.DWORD),
        ("size", wintypes.DWORD),
        ("dbg_file", wintypes.WCHAR * 261),
        ("pdb_file", wintypes.WCHAR * 261),
        ("guid", ctypes.c_ubyte * 16),
        ("signature", wintypes.DWORD),
        ("age", wintypes.DWORD),
    ]


def identity(path: Path) -> tuple[uuid.UUID, int]:
    fn = ctypes.WinDLL("dbghelp.dll", use_last_error=True, winmode=0x800).SymSrvGetFileIndexInfoW
    fn.argtypes = (wintypes.LPCWSTR, ctypes.POINTER(SymbolIndex), wintypes.DWORD)
    fn.restype = wintypes.BOOL
    index = SymbolIndex()
    index.size_of_struct = ctypes.sizeof(index)
    if not fn(str(path.resolve(strict=True)), ctypes.byref(index), 0):
        raise OSError(f"{path.name}: Win32 error {ctypes.get_last_error()}")
    guid = uuid.UUID(bytes_le=bytes(index.guid))
    if guid.int == 0 or index.age == 0:
        raise ValueError(f"{path.name}: missing CodeView GUID/age")
    return guid, index.age


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image", type=Path)
    parser.add_argument("pdb", type=Path)
    args = parser.parse_args()
    try:
        image_id, pdb_id = identity(args.image), identity(args.pdb)
        if image_id != pdb_id:
            raise ValueError(f"{args.image.name} {image_id} does not match {args.pdb.name} {pdb_id}")
        print(f"{args.image.name} + {args.pdb.name}: GUID={image_id[0]}, age={image_id[1]}")
        return 0
    except (OSError, ValueError) as error:
        print(error, file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
