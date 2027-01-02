"""Export only package identity and counts. Each mode follows ONE batch across its barriers."""
from datetime import datetime
import json
from pathlib import Path
import sys
import uuid

if __name__ == '__main__':
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import check_original_delivery as delivery
import check_workspace_ui as ui
from OriginalPlanUiChecks.evidence import identity


MODES = ('normal', 'crash')
PHASES = ('preflightConfirmation', 'dispatchedWait', 'workerRunning', 'workerExitedBeforeSettlement')
FINAL = dict(claims=1, starts=1, channelSettlements=1, batchSettlements=1, taskStats=1,
             notices=3, workerExit=0, hostExit=0, lockReleased=1, bindingReleased=1)


def expect_counts(actual, expected):
    delivery.require(actual == expected and all(type(v) is int for v in actual.values()), 'phase counts')


def validate(receipt, package):
    delivery.require(receipt.keys() == {'package', 'cases'} and receipt['package'] == package and
                     all(type(receipt['package'][key]) is int for key in ('runId', 'attempt', 'artifactId')),
                     'phase package')
    cases = receipt['cases']
    delivery.require(cases.keys() == set(MODES), 'exit modes')
    report = {}
    ids = set()
    for mode in MODES:
        case = cases[mode]
        delivery.require(case.keys() == {'host', 'started', 'epoch', 'operation', 'batch', 'claim',
                                         'worker', 'workerStarted', 'points', 'final', 'elapsedMs'}, 'local case')
        delivery.require(type(case['elapsedMs']) is int and case['elapsedMs'] > 0, 'case duration')
        for key in ('epoch', 'operation', 'batch', 'claim'):
            value = uuid.UUID(case[key])
            delivery.require(value.int and value not in ids, 'distinct run identities')
            ids.add(value)
        delivery.require(datetime.fromisoformat(case['started']).tzinfo is not None and
                         all(type(case[k]) is int and case[k] > 0 for k in ('host', 'worker', 'workerStarted')) and
                         case['host'] != case['worker'], 'process identity')
        points = case['points']
        delivery.require(points.keys() == set(PHASES), 'phase matrix')
        counts = {}
        last = None
        for index, phase in enumerate(PHASES):
            point = points[phase]
            delivery.require(point.keys() == {'closed', 'opened', 'counts'} and
                             all(type(point[k]) is int and point[k] > 0 and point[k] != case['host']
                                 for k in ('closed', 'opened')) and point['closed'] != point['opened'] and
                             (last is None or last == point['closed']), 'frontend continuity')
            last = point['opened']
            expected = dict(claims=int(index > 0), starts=int(index >= 2), settlements=0,
                            workerExited=int(index == 3), paused=int(index in (1, 3)),
                            frontendExit=int(mode == 'crash'), reconnected=1, viewers=0)
            expect_counts(point['counts'], expected)
            counts[phase] = expected
        expect_counts(case['final'], FINAL)
        report[mode] = dict(points=counts, final=FINAL, elapsedMs=case['elapsedMs'])
    # Zero means untested here. Do not upgrade a modal check to an in-flight RPC,
    # or an isolated local worker to a real agent, graphics or input-release test.
    return dict(package, localUi=report, coverage=dict(batches=len(cases), preflightInFlight=0,
                                                       twoChannels=0, mediaAndInputRelease=0))


def export():
    scratch = ui.hosted_scratch()
    path = scratch / 'phase-counts.json'
    delivery.require(path.resolve(strict=True) == path and path.is_file() and path.stat().st_size <= 16384,
                     'phase receipt')
    report = validate(delivery.read_manifest(path), identity(scratch))
    with (scratch.parent / 'original-phases.json').open('x', encoding='ascii') as output:
        json.dump(report, output, sort_keys=True)


if __name__ == '__main__':
    try:
        export()
    except Exception:
        raise SystemExit('Original phase evidence unavailable or inconsistent') from None
