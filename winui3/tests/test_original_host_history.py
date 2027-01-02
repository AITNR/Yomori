"""Offline checks for the original history pages. No workspace data or model required."""
import json
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

SRC = Path(__file__).resolve().parents[1] / 'src'
APP = SRC / 'Yomori.App'
VM = APP / 'ViewModels'
VIEWS = APP / 'Views'
HOST = SRC / 'Yomori.Host'


def read(file):
    return file.read_text(encoding='utf-8-sig')


def projection(previous, current):
    for size in range(min(len(previous), len(current)), 0, -1):
        if previous[-size:] == current[:size]:
            return current[size:]
        if size == len(previous):
            for start in range(1, len(current) - size + 1):
                if current[start:start + size] == previous:
                    return current[start + size:]
    return current


def migrate(summaries, batches):
    """Independent example of the two non-additive views of migrated records."""
    seen, dated = set(), []
    total = sum(summaries.values())
    for origin, key, rows in batches:
        if (origin, key) in seen:
            continue
        seen.add((origin, key))
        if origin not in summaries:
            total += sum(seconds for day, seconds in rows)
        dated.extend(seconds for day, seconds in rows if day is not None and 0 <= day < 60)
    return total, dated


class HistoryChecks(unittest.TestCase):
    def test_original_views_are_bound_without_local_writers_or_workspace_ui(self):
        pages = [*VIEWS.glob('StatsPage*.cs'), VIEWS / 'LogsPage.xaml.cs', VIEWS / 'Controls/NotificationDetailsView.xaml.cs']
        code = '\n'.join(map(read, pages))
        models = '\n'.join(map(read, VM.glob('HostPageModels.History*.cs')))
        for token in ('MainViewModel', 'AppPaths.', 'TaskLogModel.', 'WorkspacePageSource', '_workspaceSource',
                      'StorageFile.GetFileFromPathAsync', 'TaskLogArchiveReplay.', 'File.Write', 'FinishRunPart('):
            self.assertNotIn(token, code + models)
        for contract in ('ILogsPage', 'IStatsPage', 'INotificationDetails'):
            self.assertIn(contract + '.', models)
        self.assertIn('partial void RefreshHistory()', models)
        for path in (VIEWS / 'LogsPage.xaml', VIEWS / 'StatsPage.xaml', VIEWS / 'Controls/NotificationDetailsView.xaml'):
            root = ET.parse(path).getroot()
            for element in root.iter():
                for event in ('Click', 'Loaded', 'Unloaded', 'SelectionChanged', 'DateChanged', 'SizeChanged'):
                    if event in element.attrib:
                        self.assertIn(' ' + element.attrib[event] + '(', code)

    def test_log_tail_keeps_occurrences_and_does_not_resurrect_clear(self):
        reader = read(VM / 'HostPageModels.HistoryReader.cs')
        logs = read(VM / 'HostPageModels.History.cs')
        self.assertIn('previous.AsSpan(previous.Length - count)', reader)
        self.assertIn('current.AsSpan().IndexOf(suffix)', reader)
        self.assertIn('HistoryReader.NewStart(_historyEvents, events)', logs)
        self.assertIn('HistoryReader.NewStart(_historyScripts, scripts)', logs)
        self.assertIn('!ReferenceEquals(lines, saved)', logs)
        self.assertIn('_historyUndo.TryGetTarget', logs)
        for previous, current, added in [('aa', 'aaa', 'a'), ('ab', 'bc', 'c'), ('bc', 'abcd', 'd'),
                                         ('ab', 'ab', ''), ('abc', 'bc', ''), ('ab', 'cc', 'cc')]:
            self.assertEqual(projection(previous, current), added)
        window = 'ab'
        undo, window = window, ''
        window += projection('ab', 'abc')
        self.assertEqual(window, 'c')
        self.assertEqual(undo + window, 'abc')

    def test_epoch_paging_and_superseded_navigation(self):
        reader = read(VM / 'HostPageModels.HistoryReader.cs')
        logs = read(VM / 'HostPageModels.History.cs')
        for check in ('reply.Position.Epoch != epoch', 'reply.ObjectId != command.Target', 'run.Batch != command.Target',
                      'reply.Position != cursor', 'more && rows.Length == 0', 'rows.Length > Protocol.PageSize'):
            self.assertIn(check, reader)
        locate = logs.split('internal async Task LocateRunAsync', 1)[1].split('internal void FollowLatestHistory', 1)[0]
        self.assertIn('lifetime.IsCancellationRequested', locate)
        self.assertIn('if (epoch != _historyDisplayedEpoch)', logs)
        self.assertIn('phase != reply.Findings?.Phase', reader)
        self.assertLess(locate.index('request != _historyLocation'), locate.index('Navigate("logs")'))
        self.assertLess(locate.index('reply.Run?.Batch != batch'), locate.index('HistorySelect(batch)'))
        self.assertIn('_historyLifetime.Cancel()', logs)
        self.assertIn('_historyLogView?.Cancel()', logs)

    def test_bulk_actions_are_bound_to_the_reviewed_set_and_host_epoch(self):
        notifications = read(VM / 'HostPageModels.HistoryNotifications.cs')
        center = read(APP / 'Services/NotificationCenter.cs')
        server = read(HOST / 'HostState.History.cs')
        self.assertIn('NotificationCenter.CreateProjection()', notifications)
        self.assertIn('if (_path.Length == 0) return;', center)
        self.assertIn('if (!_historyWrites.Add(key)) return false', notifications)
        self.assertIn('SendForEpochAsync(new("read-notice"', notifications)
        self.assertIn('HistoryNotices.Version(hosted.Select(item => item.Id))', notifications)
        self.assertLess(server.index('command.Target != Contracts.HistoryNotices.Version'), server.index('center.Clear()'))
        self.assertIn('if (!center.TryFlush())', server)
        ids = ['a', 'b']
        reviewed = json.dumps(sorted(ids))
        self.assertEqual(reviewed, json.dumps(sorted(ids[::-1])))
        ids.append('new')
        if reviewed == json.dumps(sorted(ids)):
            ids.clear()
        self.assertEqual(ids, ['a', 'b', 'new'])

    def test_history_read_boundaries_and_fixed_folder(self):
        dispatch = read(HOST / 'HostState.cs')
        web = dispatch.split('private static bool IsWebReadCommand', 1)[1].split('internal async Task<Reply>', 1)[0]
        read_only = read(VM / 'HostSession.Commands.cs').split('private static bool Journaled', 1)[0]
        for method in ('history-folder', 'legacy-stats'):
            self.assertNotIn(method, web)
            self.assertIn('case "' + method + '"', dispatch)
            self.assertIn('"' + method + '"', read_only)
        history = read(HOST / 'HostState.History.cs')
        self.assertIn('command != new Command("history-folder")', history)
        self.assertIn('Path.Combine(_workspace.Root, "logs")', history)
        self.assertIn('Workspace.CheckPath(dir.FullName)', history)

    def test_migration_summary_is_separate_and_only_host_rows_can_navigate(self):
        archive = read(HOST / 'HostState.HistoryLegacy.cs')
        stats = read(VM / 'HostPageModels.HistoryStats.cs')
        schema = read(SRC / 'Yomori.Contracts/LegacyStatsPage.cs')
        for token in ('HostMigrationHistory.Summaries(root)', 'HostMigrationHistory.Batches(root)',
                      'batches.Add((batch.Origin, batch.BatchKey))', '!summaries.Contains(batch.Origin)',
                      'DateTime.TryParseExact', 'through.AddDays(-59)', 'Take(Protocol.PageSize)'):
            self.assertIn(token, archive)
        for forbidden in ('Origin', 'BatchKey', 'SessionId'):
            self.assertNotIn(forbidden, schema)
        self.assertIn('archive.Rows.Where', stats)
        self.assertIn('SessionId = $"legacy/{r.Batch}"', stats)
        self.assertIn('Guid.TryParseExact(run.Record.SessionId', read(VIEWS / 'StatsPage.Timeline.cs'))
        self.assertNotRegex(archive, r'\b(?:Save|Publish|Start|Execute|WriteAllText)\(')
        one = ('A', 'alpha', [(3, 8), (3, 8)])
        other = ('B', 'alpha', [(12, 5), (None, 7), (60, 1)])
        self.assertEqual(migrate({'A': 100}, [one, one, other]), (113, [8, 8, 5]))
        self.assertEqual(migrate({'A': 100}, []), (100, []))
        self.assertEqual(migrate({}, []), (0, []))


if __name__ == '__main__':
    unittest.main()
