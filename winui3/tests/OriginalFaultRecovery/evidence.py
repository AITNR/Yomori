"""Offline evidence contract shared by the hosted driver and candidate checks."""
import json
import re

JOB = 'original-fault-recovery'
EXPECTED = {
    'locked_terminal_check': dict(launches=2, epochs=2, admissionRejected=True,
                                  journalPreserved=True, unresolvedAfterRestart=True, falseNotices=0),
    'disconnect_during_dispatch': dict(beforeAck=1, atTerminal=1, commands=2, historyRows=2,
                                       duplicateStarts=0, localLaunches=0),
    'concurrent_control_checks': dict(clients=4, samplesPerClient=1000, snapshots=4000,
                                      writes=8, readersSawChange=4, finalStateRestored=True),
    'input_recovery': dict(records=6, invalidConfirmations=4, boots=4, cleanExits=4,
                           requests=86, noReplayObservations=4, workspaceRemoved=True),
    'ack_recovery': dict(epochs=4, launches=1, holdPersisted=True, replacementRejected=True,
                         ancestorAcknowledged=True, duplicateIdempotent=True, falseNotices=0),
}
SCENARIOS = tuple(EXPECTED)


def require(ok, code):
    if not ok:
        raise ValueError(code)


def positive(value):
    return type(value) is int and value > 0


def hex_string(value, length):
    return type(value) is str and len(value) == length and re.fullmatch('[a-f0-9]+', value) and int(value, 16) != 0


def validate_ancestor(item, head_sha, run_id):
    require(type(item) is dict and set(item) == {'runId', 'attempt', 'headSha', 'artifactId', 'size', 'sha256'},
            'ancestor-fields')
    require(all(positive(item[k]) for k in ('runId', 'attempt', 'artifactId', 'size')) and
            item['runId'] != run_id and hex_string(item['headSha'], 40) and item['headSha'] != head_sha and
            hex_string(item['sha256'], 64), 'ancestor-identity')


def validate_report(record, *, scenario, head_sha, run_id, attempt):
    """Return one passing report only. Blocked is an archive state, never acceptance."""
    require(type(scenario) is str and scenario in EXPECTED and hex_string(head_sha, 40) and
            positive(run_id) and positive(attempt), 'expected-source')
    header = dict(schema=1, scenario=scenario, job=JOB, headSha=head_sha, checkout=head_sha,
                  runId=run_id, attempt=attempt, mode='hosted-isolated', status='passed', reason='')
    require(type(record) is dict and set(record) == set(header) | {'observations', 'ancestor'}, 'report-fields')
    require(all(type(record[k]) is type(v) and record[k] == v for k, v in header.items()), 'report-source-or-status')
    if scenario == 'ack_recovery':
        validate_ancestor(record['ancestor'], head_sha, run_id)
    else:
        require(record['ancestor'] is None, 'unexpected-ancestor')
    actual = record['observations']
    expected = EXPECTED[scenario]
    require(type(actual) is dict and actual.keys() == expected.keys() and
            all(type(actual[k]) is type(v) and actual[k] == v for k, v in expected.items()), 'observations')
    return record


def _unique(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, 'duplicate-key')
        result[key] = value
    return result


def _reject_number(_):
    raise ValueError('non-integer')


def read_report(data, *, scenario, head_sha, run_id, attempt):
    require(type(data) in (str, bytes) and 0 < len(data) <= 16384, 'report-size')
    try:
        record = json.loads(data, object_pairs_hook=_unique, parse_constant=_reject_number, parse_float=_reject_number)
    except RecursionError:
        raise ValueError('report-depth') from None
    return validate_report(record, scenario=scenario, head_sha=head_sha, run_id=run_id, attempt=attempt)
