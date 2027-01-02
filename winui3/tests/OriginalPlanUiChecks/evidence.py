"""Validate the original package again and export one runner-local plan report."""
import json
import os
from pathlib import Path
import sys

if __name__ == '__main__':
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import check_original_delivery as delivery
import check_workspace_ui as ui


EXPECTED = dict(unselectedClaims=0, selectedClaims=1, starts=1, settlements=1,
                taskStats=1, epochs=3, revokedRestartClaims=0)


def identity(scratch):
    manifest = delivery.read_manifest(scratch.parent / 'original-delivery.json')
    package = delivery.verify(scratch / 'candidate', manifest, os.environ)
    return {key: package[key] for key in ('runId', 'attempt', 'headSha', 'artifactId', 'artifactSha256', 'version')}


def export():
    scratch = ui.hosted_scratch()
    path = scratch / 'plan-counts.json'
    delivery.require(path.resolve(strict=True) == path and path.is_file() and path.stat().st_size <= 2048,
                     'missing plan counts')
    report = delivery.read_manifest(path)
    expected = dict(identity(scratch), counts=EXPECTED)
    # Equality alone would also accept True for 1 and 0.0 for 0.
    delivery.require(report == expected and all(type(report[k]) is int for k in ('runId', 'attempt', 'artifactId'))
                     and all(type(v) is int for v in report['counts'].values()), 'plan evidence mismatch')
    with (scratch.parent / 'original-plan.json').open('x', encoding='ascii') as output:
        json.dump(expected, output, sort_keys=True)


if __name__ == '__main__':
    try:
        export()
    except Exception:
        raise SystemExit('Original plan evidence unavailable or inconsistent') from None
