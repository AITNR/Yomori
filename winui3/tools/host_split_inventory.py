"""List host migration review sites without reading configuration or logging source text."""
from __future__ import annotations

from pathlib import Path
import re
import sys


APP = Path(__file__).resolve().parents[1] / "src" / "Yomori.App"
# A review index, not a call graph. Keep exact paths and line numbers for manual classification.
PATTERNS = {
    "window": r"\bApp\.(?:MainWindow|ViewModel)\b",
    "dispatch": r"\b(?:DispatcherQueue(?:Timer)?|UiBridge|DispatcherTimer)\b",
    "timers": r"\b(?:PeriodicTimer|CreateTimer|Timer|DispatcherQueueTimer|DispatcherTimer)\b",
    "config": r"\b(?:AppConfig|ConfigManager|CalendarStore|TaskLibrarySession)\b",
    "locks": r"\b(?:FileShare\.None|Mutex|LockSettings|HoldTransactionLock|AcquireLock)\b",
    "files": r"\b(?:File\.(?:Write\w*|Append\w*|Move|Replace|Delete|Create\w*|Copy|OpenWrite)|"
             r"FileAccess\.(?:Write|ReadWrite)|FileMode\.(?:Create\w*|Append|Truncate)|StreamWriter)\b",
    "processes": r"\b(?:Process\.Start|ProcessStartInfo|CreateProcess\w*|ShellExecute\w*)\b",
    "listeners": r"\b(?:TcpListener|HttpListener|NamedPipeServerStream|NamedPipeClientStream)\b",
    "static_state": r"\bstatic\s+(?:readonly\s+)?[\w<>,?.\[\] ]+\s+\w+\s*(?:;|=(?!>)|\{\s*get\s*;)",
}


def inventory(root: Path):
    patterns = {name: re.compile(pattern) for name, pattern in PATTERNS.items()}
    for path in sorted(root.rglob("*.cs")):
        relative = path.relative_to(root)
        if {"bin", "obj"}.intersection(relative.parts):
            continue
        for number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
            if line.lstrip().startswith("//"):
                continue
            for name, pattern in patterns.items():
                if pattern.search(line):
                    yield name, relative.as_posix(), number


if __name__ == "__main__":
    if sys.argv[1:] == ["--summary"]:
        rows = list(inventory(APP))
        for name in PATTERNS:
            paths = [path for category, path, _ in rows if category == name]
            print(f"{name}\t{len(paths)} lines\t{len(set(paths))} files")
    elif len(sys.argv) == 1:
        for category, file, line in inventory(APP):
            print(f"{category}\t{file}:{line}")
    else:
        sys.exit("usage: host_split_inventory.py [--summary]")
