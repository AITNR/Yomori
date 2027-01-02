"""Windows 安装版冷回退助手，需 Python 3.11+。不启动安装器，不修改用户数据。

先退出同套件的全部程序，备份最新配置和工作区。从可信发布记录核对同构建的
安装器和绿色 ZIP，两个 SHA256 参数须来自可信记录。--candidate 是已装版，
--previous 是目标版。先运行 diff 查看已装版独有文件和同路径内容有变化的专项媒体。
若清单为空则无需隔离。否则在原目录运行目标安装器前执行 quarantine，保留打印的
同级备份目录（安装目录名.rollback-随机编号）。直接覆盖可能混包。若取消覆盖或
隔离中断，使用同一对包和备份执行 restore，禁止手工合并。
目标安装器若已开始替换文件，先用核验过的完整安装包恢复，勿混用两版程序。
程序目录和同级备份目录均需写权限，返回非零时请停止换包。缺少可信原包、
无法核验残留文件时保留原目录，在新的空目录安装，勿手动删除或合并。
"""
import argparse
from contextlib import ExitStack, contextmanager
import ctypes as ct
from ctypes import wintypes as wt
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import struct
import sys
import uuid
import zipfile


CORE = {Path(p) for p in ('Yomori.exe', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe')}
# Match package_release._stage_workspace_media exactly. In particular, the SDK
# and WinRT DLLs at the root are shared desktop files, never isolation targets.
MEDIA = {'server/Yomori.WebCapture.Windows.dll',
         *(f'server/webcapture/{name}.dll' for name in (
             'WinRT.Runtime', 'Microsoft.Windows.SDK.NET', 'SharpGen.Runtime', 'SharpGen.Runtime.COM',
             'Vortice.Mathematics', 'Vortice.DirectX', 'Vortice.DXGI', 'Vortice.Direct3D11')),
         'webbridge/Yomori.WebMedia.Pion.exe', 'webbridge/Yomori.WebMedia.NOTICES.txt'}
MEDIA_PATHS = {Path(name) for name in MEDIA}
WEB_SITE = {'webbridge/Yomori.WebBridge.exe', 'web/Yomori.Web.exe', 'web/wwwroot/index.html'}
WEB = {'QRCoder.dll', 'Yomori.Lan.dll', 'Yomori.Lan.deps.json', *WEB_SITE, *MEDIA}
ASSET = re.compile(r'web/wwwroot/assets/[A-Za-z0-9_-]+\.(?:js|css)')


def check_part(part):
    if (not part or part.endswith((' ', '.')) or re.search(r'[<>:"/\\|?*\x00-\x1f]', part) or
            re.fullmatch(r'(?i)(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])',
                         part.split('.')[0].rstrip())):
        raise ValueError('不安全的路径分量')


def local_path(path):
    if (not path.is_absolute() or not path.name or not re.fullmatch('[A-Za-z]:', path.drive) or
            any(p.casefold() in ('hostworkspaces', 'workspace', 'workspaces') for p in path.parts)):
        raise ValueError('只接受本地盘的绝对路径，禁止指定工作区')
    for part in path.parts[1:]:
        check_part(part)


def _open_handle(path, *, directory=False, movable=False):
    kernel = ct.WinDLL('kernel32', use_last_error=True)
    create = kernel.CreateFileW
    create.argtypes = wt.LPCWSTR, wt.DWORD, wt.DWORD, wt.LPVOID, wt.DWORD, wt.DWORD, wt.HANDLE
    create.restype = wt.HANDLE
    # OPEN_REPARSE_POINT. Pin directory names against replacement. Hold files
    # exclusively, adding DELETE access only for the reviewed isolation list.
    # FILE_LIST_DIRECTORY is necessary for share checks. An attributes-only
    # handle would still allow the directory to be renamed underneath us.
    access = 0x81 if directory else 0x80000000 | (0x10000 if movable else 0)
    # Rename needs write sharing on the destination directory, never delete sharing.
    handle = create(str(path), access, 3 if directory else 0, None, 3,
                    0x00200000 | (0x02000000 if directory else 0), None)
    if handle == wt.HANDLE(-1).value:
        raise ct.WinError(ct.get_last_error())
    return handle


def _rename(stream, destination):
    import msvcrt
    rename = ct.WinDLL('kernel32', use_last_error=True).SetFileInformationByHandle
    rename.argtypes = wt.HANDLE, wt.DWORD, wt.LPVOID, wt.DWORD
    name = str(destination).encode('utf-16-le')
    # FILE_RENAME_INFO with ReplaceIfExists=FALSE, RootDirectory=NULL. Rename
    # the exact handle we hashed, without a close / reopen race or a copy fallback.
    info = struct.pack('@IPI', 0, 0, len(name)) + name + b'\0\0'
    if not rename(msvcrt.get_osfhandle(stream.fileno()), 3, info, len(info)):
        raise ct.WinError(ct.get_last_error())


class LockedTree(ExitStack):
    def __init__(self):
        super().__init__()
        self.directories = set()

    def pin(self, path, *, create=False):
        import _winapi
        if path == path.parent or path in self.directories:
            return
        self.pin(path.parent, create=create)
        if create:
            path.mkdir(exist_ok=True)
        handle = _open_handle(path, directory=True)
        self.callback(_winapi.CloseHandle, handle)
        meta = path.lstat()
        if (not stat.S_ISDIR(meta.st_mode) or meta.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT or
                path.resolve(strict=True) != path):
            raise ValueError('拒绝目录链接或路径别名')
        self.directories.add(path)

    def open(self, path, *, movable=False):
        import _winapi
        import msvcrt
        self.pin(path.parent)
        handle = _open_handle(path, movable=movable)
        try:
            fd = msvcrt.open_osfhandle(handle, os.O_RDONLY | os.O_BINARY)
        except BaseException:
            _winapi.CloseHandle(handle)
            raise
        stream = self.enter_context(os.fdopen(fd, 'rb'))
        meta = os.fstat(fd)
        if (not stat.S_ISREG(meta.st_mode) or meta.st_nlink != 1 or
                meta.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT):
            raise ValueError('拒绝文件链接、硬链接或非常规文件')
        return stream

    def contains(self, path):
        # Check parents before inspecting the leaf, even for a dangling link.
        # Only a genuinely missing path counts as absent. lexists hides I/O errors.
        try:
            self.pin(path.parent)
            path.lstat()
        except FileNotFoundError:
            return False
        return True


def members(archive):
    """Validate package_release.py's single-root ZIP before using any name."""
    root, files = None, {}
    for entry in archive.infolist():
        parts = entry.orig_filename.split('/')
        for part in parts:
            check_part(part)
        if (len(parts) < 2 or entry.orig_filename != entry.filename or
                root not in (None, parts[0]) or entry.external_attr & stat.FILE_ATTRIBUTE_REPARSE_POINT or
                stat.S_IFMT(entry.external_attr >> 16) not in (0, stat.S_IFREG)):
            raise ValueError('绿色包目录结构或文件类型无效')
        root = parts[0]
        relative = Path(*parts[1:])
        first = parts[1].casefold()
        if (relative in files or first in {'logs', 'runtime_stats', 'init-wizard.json', 'scripts', 'workspace',
                                           'hostworkspaces', 'workspaces'} or first.startswith('config.')):
            raise ValueError('包内存在重复路径或用户数据')
        files[relative] = entry
    if not CORE.issubset(files) or any(parent in files for p in files for parent in p.parents):
        raise ValueError('绿色包缺少配套程序或存在路径冲突')
    media = {p.as_posix() for p in files if p in MEDIA_PATHS}
    if media:
        if media != MEDIA or any(not files[Path(p)].file_size for p in media):
            raise ValueError('专项绿色包必须包含完整、非空的 11 个媒体文件，请重新核验原包')
        site = {p.as_posix() for p, entry in files.items() if entry.file_size}
        assets = {p.suffix for p in files if ASSET.fullmatch(p.as_posix()) and files[p].file_size}
        if not WEB_SITE <= site or assets != {'.js', '.css'}:
            raise ValueError('专项绿色包缺少配套 Web 程序或网页资源')
    return files


@contextmanager
def verified_zip(path, sha256):
    path = path.absolute()
    local_path(path)
    with LockedTree() as tree:
        stream = tree.open(path)
        if hashlib.file_digest(stream, 'sha256').hexdigest() != sha256.lower():
            raise ValueError('绿色包 SHA256 校验失败')
        stream.seek(0)
        with zipfile.ZipFile(stream) as archive:
            yield archive, members(archive)


def package(path, sha256):
    files = {}
    with verified_zip(path, sha256) as (archive, entries):
        for relative, entry in entries.items():
            with archive.open(entry) as stream:
                files[relative] = (entry.file_size, hashlib.file_digest(stream, 'sha256').hexdigest())
    return files


def additions(previous, candidate):
    """Include changed, shared media pins. Other shared files upgrade in place."""
    paths = candidate.keys() - previous.keys()
    paths.update(p for p in MEDIA_PATHS.intersection(previous, candidate) if candidate[p] != previous[p])
    return {p: candidate[p] for p in sorted(paths, key=Path.as_posix)}


def manifest(added):
    return json.dumps([dict(path=p.as_posix(), size=size, sha256=sha)
                       for p, (size, sha) in added.items()], ensure_ascii=False, indent=2) + '\n'


def relocate(installed, previous, candidate, backup=None):
    """Isolate verified files, or resume restoring a partially completed move."""
    local_path(installed)
    added = additions(previous, candidate)
    if not added:
        raise ValueError('两包之间没有需要隔离的文件')
    for path in added:
        if path.as_posix() not in WEB and not ASSET.fullmatch(path.as_posix()):
            raise ValueError(f'未经审核的新增文件，已停止隔离：{path.as_posix()}')
    restoring = backup is not None
    prefix = installed.name + '.rollback-'
    if restoring:
        local_path(backup)
        if backup.parent != installed.parent or not re.fullmatch(re.escape(prefix) + '[0-9a-f]{32}', backup.name):
            raise ValueError('备份与安装目录不匹配')
    else:
        backup = installed.with_name(prefix + uuid.uuid4().hex)
    record = backup / 'manifest.json'
    expected = manifest(added).encode('utf-8')
    with LockedTree() as tree:
        tree.pin(installed)
        for relative in sorted(MEDIA_PATHS - candidate.keys()):
            if tree.contains(installed / relative):
                raise FileExistsError(f'已装包清单外存在同名专项文件，保留原目录并改用空目录安装：{relative}')
        if restoring and tree.open(record).read(len(expected) + 1) != expected:
            raise ValueError('备份清单不匹配')
        moves = []
        # Verify the complete candidate before moving anything. For recovery,
        # each isolated file must be in exactly one of the two locations.
        for relative, (size, sha) in candidate.items():
            source, dest = installed / relative, backup / relative
            moving = relative in added
            if restoring and moving:
                if tree.contains(dest):
                    if tree.contains(source):
                        raise FileExistsError(f'恢复目标已存在：{relative}')
                    tree.pin(source.parent)
                    source, dest = dest, source
                else:
                    moving = False
            try:
                stream = tree.open(source, movable=moving)
            except OSError as error:
                raise OSError(f'文件缺失、被占用或无法访问：{relative}。请退出全部程序，核对已装版本和备份。{error}') from error
            if (os.fstat(stream.fileno()).st_size != size or
                    hashlib.file_digest(stream, 'sha256').hexdigest() != sha):
                raise ValueError(f'文件与已装版绿色包不匹配：{relative}。请保留原文件，核对原包或改用空目录安装。')
            if moving:
                moves.append((stream, source, dest))
            elif relative not in CORE and relative.as_posix() not in WEB and not ASSET.fullmatch(relative.as_posix()):
                stream.close()
        if not restoring:
            backup.mkdir()
            tree.pin(backup)
            for _, _, dest in moves:
                tree.pin(dest.parent, create=True)
            with record.open('xb') as output:
                output.write(expected)
                output.flush()
                os.fsync(output.fileno())
            if tree.open(record).read(len(expected) + 1) != expected:
                raise ValueError('备份清单写入后校验失败')
        done = []
        try:
            for stream, source, dest in moves:
                _rename(stream, dest)
                done.append((stream, source))
        except BaseException as error:
            failed = False
            for stream, source in reversed(done):
                try:
                    _rename(stream, source)
                except OSError:
                    failed = True
            if failed:
                raise RuntimeError(f'部分文件未还原，请保留备份并执行 restore：{backup}') from error
            raise
    return backup


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('command', choices=('diff', 'quarantine', 'restore'))
    for name in ('previous', 'candidate'):
        parser.add_argument('--' + name, type=Path, required=True, metavar='ZIP')
        parser.add_argument('--' + name + '-sha256', required=True, metavar='SHA256')
    parser.add_argument('--installed', type=Path, help='安装目录绝对路径')
    parser.add_argument('--backup', type=Path, help='仅供 restore 使用的备份目录绝对路径')
    args = parser.parse_args()
    if os.name != 'nt' or sys.version_info < (3, 11):
        parser.error('需要 Windows 和 Python 3.11 或更高版本')
    if (args.command != 'diff') != bool(args.installed) or (args.command == 'restore') != bool(args.backup):
        parser.error('quarantine 需 --installed，restore 还需 --backup，diff 仅接受两包和摘要')
    previous = package(args.previous, args.previous_sha256)
    candidate = package(args.candidate, args.candidate_sha256)
    if args.command == 'diff':
        print(manifest(additions(previous, candidate)), end='')
    else:
        print(relocate(args.installed, previous, candidate, args.backup))


if __name__ == '__main__':
    try:
        main()
    except (OSError, ValueError, RuntimeError, zipfile.BadZipFile) as error:
        raise SystemExit(f'回退助手已停止：{error}') from None
