"""Launch only the selected copies of the published CI worker in a disposable workspace."""
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import hashlib
import os
import stat
import subprocess
import uuid


_APPROVAL = "YOMORI_PROGRAM_APPROVAL"
_WORKERS = frozenset({"HostWorker.exe", "FirstStep.exe", "SecondStep.exe",
                      "CleanupLauncher.exe", "CleanupGame.exe", "WireGame.exe"})
_MISSING = "Missing HostProgramFixture. Run the GitHub Actions verify-host-split backend job."


def _child_environment(env=None):
    return {k: v for k, v in (os.environ if env is None else env).items() if k.upper() != _APPROVAL}


def _ordinary(path):
    info = path.lstat()
    if (not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or
            getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT):
        raise ValueError("Expected an isolated regular worker file")
    return path


def _selection(command, client, workspace_root, worker, programs):
    names = tuple(programs)
    if not names or not set(names) <= _WORKERS or len(names) != len(set(names)):
        raise ValueError("Select distinct HostWorker fixture names explicitly")
    if len(command) < 4 or command[1] != "--workspace" or command.count("--workspace") != 1:
        raise ValueError("Expected a single test workspace")
    ident = uuid.UUID(command[2])
    root = Path(workspace_root)
    expected = Path(os.environ["LOCALAPPDATA"]) / "Yomori" / "HostWorkspaces" / ident.hex
    if not ident.int or ident.hex != command[2] or root != expected or root.resolve(strict=True) != expected:
        raise ValueError("Workspace does not match the test command")
    server = Path(command[0])
    suite = server.parent.parent
    if (server != suite / "server" / "Yomori.Host.exe" or Path(client) != suite / "client" / "Yomori.Control.exe"
            or not server.is_file() or not Path(client).is_file() or (suite / "Yomori.exe").exists()):
        raise ValueError("Requires the isolated backend-only package")
    scope = "-".join(mode for mode in ("local", "agent") if "--allow-" + mode in command[3:])
    if not scope:
        raise ValueError("No program execution scope requested")
    scripts = root / "scripts"
    if scripts.resolve(strict=True) != scripts or _ordinary(scripts / "fixture.flag").stat().st_size:
        raise ValueError("Expected an empty worker fixture marker")
    worker = Path(worker)
    fixture = worker.parent / "program-fixture" / "HostProgramFixture.exe"
    if not fixture.is_file():
        raise RuntimeError(_MISSING)
    expected_image = hashlib.sha256(_ordinary(worker / "HostWorker.exe").read_bytes()).digest()
    for name in names:
        if hashlib.sha256(_ordinary(scripts / name).read_bytes()).digest() != expected_image:
            raise ValueError("Selected image differs from the published HostWorker")
    return [str(_ordinary(fixture)), ident.hex, scope, *names]


def _launch(command, env):
    try:
        process = subprocess.Popen(command, stdout=subprocess.PIPE, encoding="utf-8", env=env)
    finally:
        env.pop(_APPROVAL, None)
    with ThreadPoolExecutor(max_workers=1) as reader:
        try:
            line = reader.submit(process.stdout.readline).result(timeout=20)
            if not line.startswith(f"ready pid={process.pid} workspace={command[2]} epoch="):
                raise RuntimeError("Isolated Host failed its ready check")
        except BaseException:
            if process.poll() is None:
                process.kill()
            process.wait(10)
            process.stdout.close()
            raise
    return process


def start_unapproved_host(command, *, env=None):
    """Read-only, negative, and recovery cases must not receive a launch approval."""
    return _launch(command, _child_environment(env))


def start_approved_host(command, *, client, workspace_root, worker, programs, env=None):
    """Return the ready Popen. The scoped approval never enters arguments or the parent environment."""
    review = _selection(command, client, workspace_root, worker, programs)
    child = _child_environment(env)
    try:
        result = subprocess.run(review, env=_child_environment(), stdin=subprocess.DEVNULL,
                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=20)
    except subprocess.TimeoutExpired:
        raise RuntimeError("Timed out reviewing isolated HostWorker selection") from None
    if result.returncode or len(result.stdout) != 16 or not any(result.stdout):
        raise RuntimeError("HostProgramFixture refused the isolated worker selection")
    child[_APPROVAL] = uuid.UUID(bytes_le=result.stdout).hex
    del result
    return _launch(command, child)
