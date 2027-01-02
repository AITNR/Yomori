"""Only the candidate identity and measured counts can leave the hosted runner."""
import json
import os
from pathlib import Path
import sys

if __name__ == '__main__':
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from check_original_delivery import read_manifest, require
from check_workspace_ui import hosted_scratch
from OriginalPlanUiChecks.evidence import identity


EXPECTED = dict(moves=11, childReorders=10, undoSteps=20, checkedRevisions=41,
                exhausted=True, unexpectedStarts=0)


def validate(report, package):
    expected = dict(package, counts=EXPECTED)
    require(type(report) is dict and report == expected and
            all(type(report[k]) is type(v) for k, v in expected.items()) and
            all(type(report['counts'][k]) is type(v) for k, v in EXPECTED.items()), 'undo receipt')


def fresh(scratch):
    for path in (scratch / 'undo-counts.json', scratch.parent / 'original-undo.json'):
        require(not os.path.lexists(path), 'stale undo receipt')


def record(scratch, package, counts):
    report = dict(package, counts=counts)
    validate(report, package)
    fresh(scratch)
    with (scratch / 'undo-counts.json').open('x', encoding='ascii') as output:
        json.dump(report, output, sort_keys=True)


def export():
    scratch = hosted_scratch()
    path = scratch / 'undo-counts.json'
    require(path.resolve(strict=True) == path and path.is_file() and path.stat().st_nlink == 1 and
            0 < path.stat().st_size <= 2048, 'missing undo receipt')
    report = read_manifest(path)
    validate(report, identity(scratch))
    with (scratch.parent / 'original-undo.json').open('x', encoding='ascii') as output:
        json.dump(report, output, sort_keys=True)


if __name__ == '__main__':
    try:
        export()
    except Exception:
        raise SystemExit('Original undo evidence unavailable or inconsistent') from None
