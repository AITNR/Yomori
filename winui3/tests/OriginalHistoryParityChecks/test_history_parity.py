"""L01 offline boundaries. The adjacent C# project exercises the actual projections on CI."""
from pathlib import Path
import re
import unittest
from xml.etree import ElementTree as ET

HERE = Path(__file__).resolve().parent
SRC = HERE.parents[1] / 'src'
VM = SRC / 'Yomori.App' / 'ViewModels'
VIEWS = VM.parent / 'Views'


def read(path):
    return path.read_text(encoding='utf-8-sig')


READER = read(VM / 'HostPageModels.HistoryReader.cs')
STATS = read(VM / 'HostPageModels.HistoryStats.cs')
DIALOG = read(VIEWS / 'StatsPage.ChannelTotals.cs')
PAGE = int(re.search(r'const int PageSize = (\d+)', read(SRC / 'Yomori.Contracts' / 'Protocol.cs'))[1])


def fetch(rows, early=False):
    """Fixture timestamps are seconds from the first included midnight."""
    offsets, selected = [], []
    for offset in range(0, len(rows), PAGE):
        page = rows[offset:offset + PAGE]
        offsets.append(offset)
        selected.extend(item for item in page if not early or item[1] is None or item[1] >= 0)
        if early and all(item[0] < 0 for item in page):
            break
    return offsets, selected


class HistoryParity(unittest.TestCase):
    def test_rollback_between_batches_and_inside_one_batch(self):
        self.assertEqual(PAGE, 50)
        later = [(-i * 60, -i * 60 + 10) for i in range(1, PAGE + 1)]
        for finished in (120, -1, None):
            batches = later + [(-7200, finished)]
            self.assertEqual(fetch(batches, early=True), ([0], []))
            self.assertEqual(fetch(batches), ([0, 50], batches))
        history = READER.split('internal Task<RunInfo[]> HistoryAsync', 1)[1].split('internal async Task<LegacyStatsPage>', 1)[0]
        self.assertNotRegex(history, r'\.(Started|Finished|LocalDateTime)\b|\bsince\b|\.All\(')
        self.assertIn('if (!reply.More) return rows.ToArray();', history)
        self.assertIn('Offset: rows.Count', history)
        self.assertIn('row.At.LocalDateTime', STATS)
        self.assertIn('r.CompletedAt >= start && r.CompletedAt.Date <= through', STATS)
        self.assertIn('reader.HistoryAsync(null, view.Token)', STATS)

    def test_101_task_seconds_and_transport_offsets(self):
        offsets, rows = fetch([(i, i) for i in range(1, 102)])
        self.assertEqual(offsets, [0, 50, 100])
        self.assertEqual(sum(seconds for _, seconds in rows), 5151)
        self.assertIn('command with { Offset = rows.Count }', READER)
        self.assertIn('DistinctBy(row => (row.Channel, row.Index))', STATS)
        self.assertIn('row.Child == null && row.DurationMs.HasValue', STATS)
        self.assertIn('if (batch.Finished.HasValue) _historyCompleted[batch.Batch] = data;', STATS)
        self.assertIn('if (_historyCacheDay != through)', STATS)
        self.assertIn('_historyStatsView?.Cancel()', STATS)
        self.assertIn('_historyCompleted.Clear()', read(VM / 'HostPageModels.History.cs'))

    def test_invalid_pages_never_publish_partial_totals(self):
        stable = READER.split('private async Task<T[]> StablePagesAsync', 1)[1].split('internal async Task<LegacyStatsPage>', 1)[0]
        for marker in ('cursor ??= reply.Position', 'reply.Position != cursor', '!seen.Add(id)',
                       'Page(select(reply), reply.More)', 'if (!reply.More) return rows.ToArray();'):
            self.assertIn(marker, stable)
        for marker in ('reply.Position.Epoch != epoch', 'more && rows.Length == 0', 'rows.Length > Protocol.PageSize',
                       't.Completed < 0', 't.Failed < 0', 't.Stopped < 0', 't.Uncertain < 0', 't.DurationMs < 0'):
            self.assertIn(marker, READER)
        self.assertIn('StablePagesAsync<ChannelTotals>("totals", null, r => r.Totals', READER)
        self.assertIn('ct.ThrowIfCancellationRequested();', READER.split('await query(command, ct);', 1)[1].split('return reply;', 1)[0])
        self.assertNotIn('TotalsAsync', STATS.split('private async void HistoryRefreshStats()', 1)[1])
        self.assertNotIn('ReadChannelTotalsAsync', read(VM / 'PageContracts.cs'))

    def test_capability_lifetime_and_dialog_pages(self):
        root = ET.parse(VIEWS / 'StatsPage.xaml').getroot()
        button, = [item for item in root.iter() if item.get('Click') == 'OnShowChannelTotals']
        self.assertEqual(button.get('Visibility'), '{x:Bind ChannelTotalsVisibility}')
        for marker in ('VM is IChannelTotalsPage', 'VM is not IChannelTotalsPage source',
                       '_statsLifetime.Token, source.HistoryConnection', 'token.Register(', 'dialog.Hide()',
                       'view.Cancel()', 'Display(index - 1)', 'Display(index + 1)', 'rows.Skip(page * pageSize).Take(pageSize)'):
            self.assertIn(marker, DIALOG)
        result = DIALOG.split('await source.ReadChannelTotalsAsync(token);', 1)[1]
        self.assertLess(result.index('if (token.IsCancellationRequested) return;'), result.index('Display(0);'))
        size = int(re.search(r'const int pageSize = (\d+)', DIALOG)[1])
        for count in (0, 1, size, size + 1, 50, 51, 101):
            rows = list(range(count))
            pages = [rows[i:i + size] for i in range(0, count, size)]
            self.assertEqual([x for page in pages for x in page], rows)
            self.assertEqual(len(pages), (count + size - 1) // size)

    def test_project_links_production_sources_and_pins_adversarial_cases(self):
        project = ET.parse(HERE / 'OriginalHistoryParityChecks.csproj')
        linked = {(HERE / item.get('Include')).resolve(strict=True) for item in project.findall('.//Compile')}
        for file in ('HostPageModels.HistoryReader.cs', 'HostPageModels.HistoryStats.cs'):
            self.assertIn((VM / file).resolve(), linked)
        self.assertIn((VM.parent / 'Services' / 'RuntimeStatsTrend.cs').resolve(), linked)
        for marker in ('"51 batches"', '"101 steps"', '"All totals pages"', '"History drift"',
                       '"Wrong epoch"', '"Warm cache"', '"Release cache"', '"Running batch never cached"',
                       '"Disconnect invalidates the open totals view"', '"Release while loading suppresses late results and further batches"'):
            self.assertIn(marker, read(HERE / 'Program.cs'))


if __name__ == '__main__':
    unittest.main()
