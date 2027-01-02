"""Isolated L01 contract checks and in-memory replay. No app startup or real data paths."""
from __future__ import annotations

import hashlib
import json
import re
import unittest
from datetime import date, timedelta
from pathlib import Path

TESTS = Path(__file__).resolve().parents[1]
HOST = TESTS.parent / 'src' / 'Yomori.Host'


def read_csharp(path):
    return re.sub(r'(?m)^\s*//[^\n]*', '', path.read_text(encoding='utf-8-sig'))


def host(part):
    return read_csharp(HOST / f'HostMigration{part}.cs')


def ordered(test, text, *items):
    pos = 0
    for token in items:
        at = text.find(token, pos)
        test.assertGreaterEqual(at, 0, token)
        pos = at + len(token)


class ProductionContracts(unittest.TestCase):
    def test_no_scope_from_client_or_manual_import(self):
        discovery = host('Discovery')
        self.assertIn('_historyRoot = checkCredentials ? SharedHistoryRoot() : syntheticHistoryRoot', discovery)
        ordered(self, discovery, 'registered.Add(app)', 'if (folder != null)', 'roots.TryAdd(manual',
                'Registered = registered.Contains(pair.Key)')
        code = host('HistorySources')
        ordered(self, code, 'if (!source.Registered', 'owners[c.Slug].Count() != 1',
                '!Same.Equals(c.Bridge.Trim(), bridge)', 'dirs.Add((origin, bridge, true))',
                'if (!LocalHistoryTarget(c.Host)) continue;', '"agent", "agent_b"', 'scope.DirectoryExists(folder)')
        self.assertIn('source.View.Choice, c.Id, c.Host, c.User', code)
        self.assertIn('Environment.MachineName, Array.Empty<string>()', code)
        self.assertIn('IPAddress.IsLoopback(ip)', code)
        for blocked in ('Directory.EnumerateDirectories', 'Dns.', 'RdpBridge.For(', 'StatsSourcePlanner.Plan(',
                        'RdpSessionService.', 'Directory.CreateDirectory', 'File.Write', 'File.Delete', 'Ensure('):
            self.assertNotIn(blocked, code)

    def test_narrow_path_and_handle_checks(self):
        code = host('HistorySources')
        ordered(self, code, 'scope.DirectoryExists(folder)', 'Owned(folder)', '"stats.json" : "runtime_history.json"',
                '"runtime_runs"', '"run-*.json" : "session_*.json"', 'SearchOption.TopDirectoryOnly',
                'name.Length != 73', 'char.IsAsciiHexDigit', 'scope.FileExists(file)', 'Stamp(path)')
        self.assertNotIn('runtime_summary.json', code)
        scope = host('HistoryScope')
        ordered(self, scope, 'openReparsePoint = 0x00200000', 'CreateFileW(path', 'leases.Add(handle)',
                'Exists(path, directory)', 'DriveType.Fixed', '!DirectoryExists(parent)', '!Hold(path, true, leases)')
        ordered(self, host('Storage'), 'info.Links == 1', 'string Stamp(', 'using var input = Open(path)',
                'SHA256.HashData(input)')

    def test_source_binding_and_old_digest(self):
        self.check_binding(host('Discovery'), host('Transaction'), host('HistorySources'))
        ordered(self, host('Storage'), 'void Seal<T>(', 'Protect(JsonSerializer.SerializeToUtf8Bytes(value))',
                'Write(path, protectedBytes, replace)', 'Read<T>(string path)', 'JsonSerializer.Deserialize<T>(Protect(bytes, true))')

    def check_binding(self, d, tx, history):
        self.assertIn('JsonIgnoreCondition.WhenWritingNull)] string? HistoryDigest = null', d)
        self.assertIn('Select(s => new { s.View.Choice, s.Digest })', d)
        self.assertNotIn('HistoryDigest', d.split('internal string Other(', 1)[1].split('private static string Location', 1)[0])
        ordered(self, d, 'private Inventory Discover(',
                'var today = fixedDay ?? DailyCalendar.Today(_clock.GetUtcNow(), _clock.LocalTimeZone);',
                'LegacySources(folder, today)', 'Fingerprint(new { _key, bound, today, choices =',
                'return new(bound, sources.ToArray(), preview, today);')
        ordered(self, history, 'private Inventory WithHistory(', 'HistorySnapshot(source, sources, leases)',
                'HistoryDigest = snapshot.Digest', 'Fingerprint(new { inventory.Preview, histories =',
                's.HistoryDigest, s.View.Selectable', 'return inventory with { Sources = sources, Preview = preview };')

        # Re-read the clock under the locks. A fixed-day second scan would hide a rollover.
        handle = tx.split('internal MigrationResult Handle(', 1)[1].split('private void Save(', 1)[0]
        ordered(self, handle, 'owner.Others == found.Other(owner.Target)', 'return Ready(active.Id!.Value)',
                'found = WithHistory(found)', 'using var legacy = Freeze();', 'request.Preview != Fingerprint(pending)',
                'scan = Discover(manual);', 'scan = WithHistory(scan);', 'if (request.Preview != scan.Preview) throw Changed();',
                'if (selected.View.NeedsMapping != (request.Queue != null)) throw Changed();',
                'using var gate = Open(Path.Combine(_state, "transaction.lock"), FileShare.None',
                'using var bindingLock = Open(Path.Combine(_launch, _key + ".lock"), FileShare.None',
                'using var locks = new MigrationLease();',
                'locks.Add(Open(hostLock, FileShare.None))', 'return Revert(pending', 'Pin(original, locks)',
                'RecheckHistory(pending, locks)', 'VerifyHistoryBackup(pending, history)', 'return Accept(',
                'if (pending == null)', 'var current = WithHistory(Discover(manual));',
                'if (current.Preview != request.Preview || current.Day != scan!.Day || current.BoundId != bound) throw Changed();',
                'var approved = ConfirmQueue(request, current, selected);', 'selected, manual, scan.Other(id), scan.Day,',
                'Queue = approved', 'verifyClient?.Invoke();', 'Digest(selected.Path, selected.Id.HasValue) != selected.Digest',
                'if (selected?.HistoryDigest != null) RecheckHistory(pending, locks);',
                'if (approved != null && DailyCalendar.Today(_clock.GetUtcNow(), _clock.LocalTimeZone) != pending.Day) throw Changed();',
                'Save(pending, first: true);', 'return Publish(pending, locks, verifyClient);')
        self.assertEqual(handle.count('Save('), 1)
        ordered(self, tx, 'private void Save(', 'Seal(Pending, job, replace: !first);',
                'if (Fingerprint(Read<Transfer>(Pending)) != Fingerprint(job)) throw Changed();')
        self.assertIn('JsonIgnoreCondition.WhenWritingNull)] string? HistoryIndex = null', tx)
        self.assertIn('JsonIgnoreCondition.WhenWritingNull)] public ApprovedQueue? Queue', tx)
        self.assertIn('[JsonIgnore] internal LegacyStatsSnapshot? History', tx)
        ordered(self, history.split('private LegacyStatsSnapshot? RecheckHistory(', 1)[1],
                'LegacySources(job.Manual, job.Day)', 'current.Digest != source.Digest',
                'source.HistoryDigest == null && current.Claims.Any(c => c.Enabled)', 'throw new MigrationConflict(',
                'HistorySnapshot(current, sources, leases)', 'if (snapshot?.Digest != source.HistoryDigest) throw Changed();')

    def test_mapping_and_frozen_replay(self):
        self.check_mapping(host('Queue'), host('Conversion'))
        contract = read_csharp(HOST.parent / 'Yomori.Contracts' / 'HostMigration.cs')
        self.assertIn('JsonIgnoreCondition.WhenWritingDefault)] bool NeedsMapping = false', contract)

    def check_mapping(self, queue, conversion):
        # A previously captured queue can have a conversion day distinct from the approval day.
        ordered(self, queue, 'private static QueueInput ReadQueue(', 'if (!UnmappedCapture(root, source, marker)) throw Changed();',
                'DateOnly.TryParseExact(journal["Day"]', 'out day)) throw Changed();', 'daily, identities, day);',
                'private static QueueProjection ProjectQueue(', 'plan.Revision != ids.Revision || plan.Day != day ||',
                'input.ConversionDay, retireLegacyQueues: true', 'return new(decisions, expected, Fingerprint(expected));',
                'Fingerprint(new { inventory.Preview, origin.View.Choice, origin.Digest, inventory.Day, plan, Result = result.Digest })',
                'var inventory = WithHistory(Discover(manual));', 'inventory.Preview != request.Preview',
                'ProjectQueue(input, plan, inventory.Day)', 'QueueProof(inventory, origin, plan, projection)',
                'private static ApprovedQueue? ConfirmQueue(', 'origin.Digest != selected.Digest',
                'ProjectQueue(ReadQueue(origin.Path, current.Day), plan, current.Day)',
                'var proof = QueueProof(current, origin, plan, result);', 'if (request.QueueProof != proof) throw Changed();',
                'return new(plan, result.Digest, proof);')
        ordered(self, conversion, 'HostMigrationHistory.Capture(origin.Path, candidate, job.History, job.Day)',
                'origin.View.NeedsMapping != (job.Queue != null)', 'job.Queue.Plan.Source != origin.View.Choice',
                'ProjectQueue(ReadQueue(candidate, job.Day), job.Queue.Plan, job.Day)',
                'if (projection?.Digest != job.Queue?.ResultDigest) throw Changed();',
                'LegacyQueueRetirement.Upgrade(config, job.Day)', 'LegacyQueueRetirement.Upgrade(config, job.Day, choices:',
                'if (projection != null && Fingerprint(after) != projection.Digest) throw Changed();')

    def test_binding_mutations(self):
        sources = {name: host(name) for name in ('Discovery', 'Transaction', 'HistorySources', 'Queue', 'Conversion')}

        def check(parts):
            self.check_binding(parts['Discovery'], parts['Transaction'], parts['HistorySources'])
            self.check_mapping(parts['Queue'], parts['Conversion'])

        check(sources)
        for part, old, new in (
            ('Discovery', 'bound, today, choices =', 'bound, choices ='),
            ('Transaction', 'var current = WithHistory(Discover(manual));', 'var current = Discover(manual);'),
            ('Transaction', 'WithHistory(Discover(manual))', 'WithHistory(Discover(manual, scan!.Day))'),
            ('Transaction', 'current.Preview != request.Preview || ', ''),
            ('Transaction', 'current.Day != scan!.Day || ', ''),
            ('Transaction', ' || current.BoundId != bound', ''),
            ('Transaction', 'ConfirmQueue(request, current, selected)', 'ConfirmQueue(request, scan, selected)'),
            ('Transaction', 'scan.Other(id), scan.Day', 'scan.Other(id), default'),
            ('Transaction', 'Queue = approved', 'Queue = null'),
            ('Transaction', 'if (selected?.HistoryDigest != null) RecheckHistory(pending, locks);', ''),
            ('Transaction', 'if (approved != null && DailyCalendar.Today(_clock.GetUtcNow(), _clock.LocalTimeZone) != pending.Day) throw Changed();', ''),
            ('Transaction', '[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ApprovedQueue?', 'public ApprovedQueue?'),
            ('Transaction', 'if (Fingerprint(Read<Transfer>(Pending)) != Fingerprint(job)) throw Changed();', ''),
            ('HistorySources', 's.HistoryDigest, s.View.Selectable', 's.View.Selectable'),
            ('HistorySources', 'LegacySources(job.Manual, job.Day)', 'LegacySources(job.Manual, default)'),
            ('HistorySources', 'current.Claims.Any(c => c.Enabled)', 'false'),
            ('HistorySources', 'if (snapshot?.Digest != source.HistoryDigest) throw Changed();', ''),
            ('Queue', 'plan.Day != day ||', ''),
            ('Queue', 'input.ConversionDay, retireLegacyQueues:', 'day, retireLegacyQueues:'),
            ('Queue', 'origin.Digest, inventory.Day, plan', 'origin.Digest, plan'),
            ('Queue', ', Result = result.Digest', ''),
            ('Queue', 'if (request.QueueProof != proof) throw Changed();', ''),
            ('Conversion', 'job.History, job.Day', 'job.History, default'),
            ('Conversion', 'if (projection?.Digest != job.Queue?.ResultDigest) throw Changed();', ''),
            ('Conversion', 'if (projection != null && Fingerprint(after) != projection.Digest) throw Changed();', ''),
        ):
            with self.subTest(mutation=f'{part}: {old}'):
                self.assertEqual(sources[part].count(old), 1)
                changed = sources[part].replace(old, new)
                with self.assertRaises(AssertionError):
                    check({**sources, part: changed})

    def test_resume_and_backup_integrity(self):
        tx = host('Transaction')
        ordered(self, tx, 'Pin(job.Source, leases)', 'RecheckHistory(job, leases)', 'VerifyHistoryBackup(job, history)',
                'Archive(history.Root, history.Files, backup)', 'HistoryIndex = Stamp(', 'History = history',
                'Prepare(job, candidate)', 'Stage = "prepared"', 'CheckHistory(job)', 'Directory.Move(candidate, target)',
                'CheckPublished(job)', 'Seal(Owner, authority)', 'CheckHistory(job)', 'Write(Binding,',
                'CheckHistory(job)', 'Stage = "bound"')
        ordered(self, tx.split('private MigrationResult Accept(', 1)[1], 'CheckPublished(job)', 'verifyClient?.Invoke()',
                'CheckPublished(job)', 'VerifyHistoryBackup(job, job.History)', 'completed.bin', 'File.Delete(Pending)')
        self.assertNotIn('CheckHistory(', tx.split('private MigrationResult Revert(', 1)[1])
        ordered(self, host('HistorySources'), 'Stamp(Path.Combine(backup, "index.bin")) != job.HistoryIndex',
                'VerifyArchive(backup)', 'LegacySources(job.Manual, job.Day)', 'snapshot?.Digest != source.HistoryDigest')
        ordered(self, host('Storage'), 'void Archive(', 'Open(path)', 'Protect(chunk)', 'Seal(index, manifest, false)',
                'VerifyArchive(destination, saved)')

    def test_conversion_and_reader_agree(self):
        self.assertIn('HostMigrationHistory.Capture(origin.Path, candidate, job.History, job.Day)', host('Conversion'))
        code = host('History')
        ordered(self, code, 'Capture(string source, string destination, LegacyStatsSnapshot? history, DateOnly day)',
                'feeds.AddRange(history.Feeds)', 'history.LocalAccounts.TryGetValue', 'GroupBy(feed => feed.Origin',
                'if (totals.Count == 0 || totals.Values.All(', 'new Summary(group.Key, totals)', 'break;',
                'ReadBatches(feed, known, commands)', 'InWindow(row.Time, day)', 'recent ?? first')
        ordered(self, code, '!feed.Bridge && string.IsNullOrWhiteSpace(row.SessionId)', 'if (feed.Bridge)',
                '!Completion(row.Time, out _)', 'Path.GetFileNameWithoutExtension(file)[4..]',
                'other != origin', 'Fingerprint(new { origin, archive })',
                'rows.GroupBy(row => row.SessionId', 'previous != digest', 'seen.Add(key)')
        self.assertNotIn('new RuntimeRecord', code)
        self.assertIn('!summaries.Contains(batch.Origin)', read_csharp(HOST / 'HostState.HistoryLegacy.cs'))


DAY = date(2027, 1, 2)
COMMAND = hashlib.sha256(b'synthetic-command').hexdigest().upper()


def row(seconds=8, *, age=0, session=''):
    return {'Time': (DAY - timedelta(days=age)).isoformat(), 'ElapsedSeconds': seconds, 'SessionId': session}


def summary(count=2, seconds=17):
    return {'example': {'Count': count, 'TotalSeconds': seconds}}


def replay(feeds, *, day=DAY):
    """Independent reference for a single logical origin, highest priority first."""
    cumulative, first, current, known = None, None, None, {}
    for kind, totals, records in feeds:
        if totals and any(v['Count'] or v['TotalSeconds'] for v in totals.values()) and cumulative is None:
            cumulative = (sum(v['Count'] for v in totals.values()), sum(v['TotalSeconds'] for v in totals.values()))
        rows = {}
        for name, items in records:
            groups = {}
            if kind == 'bridge' and not re.fullmatch('[0-9a-fA-F]{64}', name):
                raise ValueError('archive')
            for item in items:
                key = name.upper() if kind == 'bridge' else item['SessionId']
                if not key or item['ElapsedSeconds'] < 0:
                    raise ValueError('record')
                groups.setdefault((kind, key), []).append(item)
            for key, batch in groups.items():
                if known.setdefault(key, batch) != batch:
                    raise ValueError('conflict')
                rows[key] = batch
        if rows:
            first = first or rows
            if any(0 <= (day - date.fromisoformat(r['Time'])).days < 60 for batch in rows.values() for r in batch):
                current = current or rows
    details = [r for batch in (current or first or {}).values() for r in batch]
    return cumulative or (len(details), sum(r['ElapsedSeconds'] for r in details)), details


class SyntheticHistory(unittest.TestCase):
    def test_bridge_only_without_session_id(self):
        rows = [row(), row(9)]
        self.assertEqual(replay([('bridge', {}, [(COMMAND, rows)])]), ((2, 17), rows))

    def test_summary_only_does_not_generate_rows(self):
        self.assertEqual(replay([('bridge', summary(), [])]), ((2, 17), []))

    def test_zero_snapshot_does_not_hide_independent_details(self):
        self.assertEqual(replay([('bridge', summary(0, 0), [(COMMAND, [row()])])]), ((1, 8), [row()]))

    def test_legacy_transaction_and_revert(self):
        def resume(state, action, current_source, history, backup, *, enabled=False):
            if action == 'revert':
                return state['prior']
            if enabled and state.get('history') is None:
                return 'blocked'
            if current_source != state['source'] or history != state.get('history') or backup != state.get('backup'):
                return 'blocked'
            return 'ready'

        legacy = {'source': 'old', 'prior': 'before'}
        self.assertEqual(resume(legacy, 'continue', 'old', None, None), 'ready')
        self.assertEqual(resume(legacy, 'continue', 'old', 'new', None), 'blocked')
        for action in ('continue', 'accept'):
            self.assertEqual(resume(legacy, action, 'old', None, None, enabled=True), 'blocked')
        self.assertEqual(resume(legacy, 'revert', 'old', None, None, enabled=True), 'before')
        state = dict(legacy, history='approved', backup='archive')
        restarted = json.loads(json.dumps(state))
        for changed in [('new', 'approved', 'archive'), ('old', 'new', 'archive'), ('old', 'approved', None)]:
            self.assertEqual(resume(restarted, 'accept', *changed), 'blocked')
            self.assertEqual(resume(restarted, 'revert', *changed), 'before')
        self.assertEqual(resume(restarted, 'accept', 'old', 'approved', 'archive'), 'ready')

    def test_mixed_priority_and_no_double_count(self):
        slot = [row(session='s')]
        b = ('bridge', summary(), [])
        a = ('slot', summary(1, 8), [('session_one', slot)])
        self.assertEqual(replay([b, a, a]), ((2, 17), slot))
        self.assertEqual(replay([('bridge', {}, [(COMMAND, [row()])]), a]), ((1, 8), [row()]))

    def test_date_boundary_and_archive_retention(self):
        slot = [row(session='s')]
        for days, preferred in ((59, True), (60, False), (-1, False)):
            bridge = [row(age=days), row(age=80)]
            b = ('bridge', None, [(COMMAND, bridge)])
            a = ('slot', None, [('session_one', slot)])
            self.assertEqual(replay([b, a])[1], bridge if preferred else slot)
            self.assertEqual(replay([b])[1], bridge)

    def test_frozen_history_survives_midnight(self):
        bridge, local = [row(age=59)], [row(session='s')]
        feeds = [('bridge', None, [(COMMAND, bridge)]), ('slot', None, [('session_one', local)])]
        frozen = json.loads(json.dumps({'Day': DAY.isoformat()}))
        self.assertEqual(replay(feeds, day=DAY + timedelta(days=1))[1], local)
        self.assertEqual(replay(feeds, day=date.fromisoformat(frozen['Day']))[1], bridge)

    def test_conflicting_and_duplicate_sessions(self):
        a = ('slot', None, [('one', [row(session='s')]), ('two', [row(session='s')])])
        self.assertEqual(replay([a, a])[0], (1, 8))
        with self.assertRaisesRegex(ValueError, 'conflict'):
            replay([a, ('slot', None, [('new', [row(9, session='s')])])])

    def test_missing_identity_never_fabricated(self):
        for kind, name in [('bridge', 'short'), ('bridge', 'x' * 64), ('slot', 'ok')]:
            with self.assertRaises(ValueError):
                replay([(kind, None, [(name, [row()])])])

    def test_stale_previews_and_restarts(self):
        # Name, file identity and bytes all matter, even for an unselected copy.
        def stamp(inputs):
            return hashlib.sha256(json.dumps(inputs, sort_keys=True).encode()).hexdigest()
        original = {'slot': [1, 'a'], 'spare': [2, 'b']}
        approved = json.loads(json.dumps({'history': stamp(original), 'prior': 'before'}))
        for changed in ({'slot': [1, 'a']}, dict(original, bridge=[3, 'c']),
                        dict(original, spare=[2, 'changed']), dict(original, slot=[4, 'a'])):
            self.assertNotEqual(approved['history'], stamp(changed))
        self.assertEqual(approved['history'], stamp(dict(reversed(list(original.items())))))
        self.assertEqual(approved['prior'], 'before')


if __name__ == '__main__':
    unittest.main()
