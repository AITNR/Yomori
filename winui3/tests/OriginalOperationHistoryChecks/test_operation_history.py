"""Offline checks for the original settings page and its desktop-only diagnostic route."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


HERE = Path(__file__).resolve().parent
SRC = HERE.parents[1] / 'src'
APP = SRC / 'Yomori.App'
VIEWS = APP / 'Views'
VM = APP / 'ViewModels'


def read(path):
    return path.read_text(encoding='utf-8-sig')


UI = read(VIEWS / 'SettingsPage.OperationHistory.cs')
MODEL = read(VM / 'HostPageModels.Settings.OperationHistory.cs')
READER = read(VM / 'HostPageModels.OperationHistoryReader.cs')
HOST = read(SRC / 'Yomori.Host/HostState.cs')
COMMANDS = read(VM / 'HostSession.Commands.cs')
PROTOCOL = read(SRC / 'Yomori.Contracts/Protocol.cs')


class OperationHistoryChecks(unittest.TestCase):
    def test_visible_developer_action_is_wired_to_original_settings(self):
        root = ET.parse(VIEWS / 'SettingsPage.xaml').getroot()
        section = root.find(".//{*}StackPanel[@Tag='developer']")
        self.assertIsNotNone(root.find(".//{*}ListViewItem[@Tag='developer']"))
        self.assertIsNotNone(section)
        buttons = section.findall(".//{*}Button[@Click='OnOperationHistory']")
        self.assertEqual(len(buttons), 1)
        button = buttons[0]
        self.assertEqual(button.get('Content'), '查看操作记录')
        parents = {child: parent for parent in section.iter() for child in parent}
        row = list(parents[button])
        self.assertEqual(row[row.index(button) - 1].get('Click'), 'OnHostPermissions')
        node = button
        while node is not section:
            self.assertEqual(node.get('Visibility', 'Visible'), 'Visible')
            self.assertEqual(node.get('IsEnabled', 'True'), 'True')
            node = parents[node]
        self.assertTrue('void OnOperationHistory(' in UI and 'VM.OpenOperationHistory()' in UI)
        self.assertTrue('OperationHistoryReader OpenOperationHistory();' in read(VM / 'SettingsPageContracts.cs'))
        self.assertTrue('ISettingsPage.OpenOperationHistory()' in MODEL)

    def test_only_desktop_read_with_pending_or_maintenance(self):
        self.assertEqual(re.findall(r'new\("([\w.-]+)"', MODEL), ['diagnostics'])
        self.assertTrue('SendForEpochAsync(new("diagnostics", Offset: offset), epoch)' in MODEL)
        self.assertTrue('"diagnostics"' in COMMANDS.split('bool ReadOnly(', 1)[1].split(';', 1)[0])
        self.assertTrue('HasPending && !ReadOnly(c.Method)' in COMMANDS)
        self.assertFalse('"diagnostics"' in HOST.split('bool IsWebReadCommand(', 1)[1].split('Task<Reply> DispatchAsync', 1)[0])
        for name in ('SettingsRequestAsync', 'SettingsOnline', 'HasPending', 'QueryPendingAsync', 'QueryOperationAsync',
                     'ClearPending', 'acknowledge-interruption', '"resume"', '"operation"', 'RequestHostPermissionsAsync',
                     'SettingsSame(', 'ShowMessageAsync(', 'Journal.', 'File.', 'Directory.'):
            self.assertFalse(name in UI + MODEL + READER, name)

    def require_history_diagnostics(self, ui, model, reader):
        # Match each authorized write at its handler, including the lifetime guard. A cancelled
        # read may trace a fixed route but must never be recorded as a failed read.
        opening, separator, loading = ' '.join(ui.split()).partition(
            'private async Task ShowOperationHistoryAsync(long generation)')
        self.assertTrue(separator)
        self.assertIn('bool Current() => !token.IsCancellationRequested && IsCurrentLoad(generation) && '
                      'IsLoaded && reader.Connected;', loading)
        open_handler = (
            'var generation = _loadGeneration; try { await ShowOperationHistoryAsync(generation); } '
            'catch (Exception error) { '
            'if (IsCurrentLoad(generation)) { '
            'FailureLog.Write("settings.history-open", code: error.HResult, localOnly: true, coalesce: true); '
            'ShowSettingsStatus(')
        read_handler = (
            'dialog.IsPrimaryButtonEnabled = page.More; } '
            'catch (OperationCanceledException) when (token.IsCancellationRequested) { '
            'if (FailureLog.HandledRouteTraceEnabled) '
            'FailureLog.Write("catch-route.normal.settings-history.cancel.1f6a34fb", handledRoute: true); } '
            'catch (Exception error) { if (Current()) { '
            'FailureLog.Write("settings.history-read", code: error.HResult, localOnly: true, coalesce: true); '
            'status.Text = error is InvalidDataException ')
        self.assertTrue(open_handler in opening, 'unexpected open failure handler')
        self.assertTrue(read_handler in loading, 'unexpected cancellation or read failure handler')
        # Remove only one exact occurrence per handler. Duplicate calls and all model/reader
        # logging remain forbidden, including alternative spellings with spaces before the dot.
        rest = opening.replace(open_handler, '', 1) + ' ' + loading.replace(read_handler, '', 1)
        self.assertFalse(re.search(r'\b(?:error|row|reply)\b', rest), 'unexpected raw data in history UI')
        sources = '\n'.join((rest, model, reader))
        forbidden = (r'\b(?:\w*Log(?:ger)?|Log[A-Z]\w*|JsonSerializer|Report|Trace|Debug|Console|WriteLine)\b')
        self.assertFalse(re.search(forbidden, sources), 'unexpected history logging or serialization')
        self.assertFalse(re.search(r'\berror\s*\??\s*\.\s*(?:Message|ToString)\b', sources), 'raw exception')
        # Only the presence of a transport error may be inspected. Never render the fault itself.
        self.assertIn('if (reply.Error != null ||', reader)
        self.assertFalse(re.search(r'\breply\s*\??\s*\.\s*Error\b', sources.replace('if (reply.Error != null ||', '', 1)),
                         'unexpected fault access')

    def test_only_five_diagnostic_fields_reach_the_view(self):
        fields = re.search(r'record OperationInfo\(([^)]*)\)', PROTOCOL).group(1)
        self.assertEqual([field.split()[-1] for field in fields.split(',')], ['Id', 'Method', 'State', 'Batch', 'Error'])
        projection = HOST.split('case "diagnostics":', 1)[1].split('case ', 1)[0]
        self.assertTrue('e.Error?.Code' in projection and 'e.Run?.Batch' in projection)
        self.assertEqual(set(re.findall(r'\brow\.(\w+)', READER)), {'Id', 'Method', 'State', 'Batch', 'Error'})
        self.assertEqual(set(re.findall(r'\breply\.(\w+)', READER)), {'Position', 'Error', 'Operations', 'More'})
        self.assertTrue('Guid.TryParseExact(row.Batch, "N"' in READER and 'row.Method switch' in READER)
        self.assertTrue('row.Error switch' in READER and 'HostShellProjection.Label(row.State)' in READER)
        self.require_history_diagnostics(UI, MODEL, READER)
        self.assertTrue('records.Text = page.Text' in UI and '结果未知' in READER)
        for old, new in (
            ('if (IsCurrentLoad(generation))', 'if (true)'),
            ('if (Current())', 'if (true)'),
            ('settings.history-open', 'settings.history-read'),
            ('settings.history-read', 'settings.history-open'),
            ('code: error.HResult', 'error'),
            ('code: error.HResult', 'code: error.HResult + 1'),
            ('localOnly: true', 'localOnly: false'),
            ('coalesce: true', 'coalesce: false'),
            ('when (token.IsCancellationRequested)', ''),
            ('if (FailureLog.HandledRouteTraceEnabled)', ''),
            ('settings-history.cancel.1f6a34fb', 'settings-history.other.1f6a34fb'),
            ('handledRoute: true', 'handledRoute: false'),
            ('handledRoute: true', 'correlation: records.Text, handledRoute: true'),
            ('handledRoute: true);', 'handledRoute: true); FailureLog.Write("settings.history-read");'),
            ('records.Text = page.Text;', 'records.Text = page.Text; FailureLog.Write("extra");'),
            ('records.Text = page.Text;', 'records.Text = page.Text; AppendLog(page.Text);'),
            ('"暂时无法读取操作记录，请点击首页重试。"', 'error.Message'),
            ('"无法查看操作记录，请检查后台连接后重试。"', 'error.ToString()'),
        ):
            with self.subTest(change=old, replacement=new):
                self.assertIn(old, UI)
                with self.assertRaises(AssertionError):
                    self.require_history_diagnostics(UI.replace(old, new, 1), MODEL, READER)
        for target, anchor, extra in (
            ('model', 'return new(epoch,', 'FailureLog.Write("settings.history-read");'),
            ('reader', 'var state = row.State switch', 'FailureLog .Write(row.Method);'),
            ('reader', 'var state = row.State switch', 'AppendLog(row.Error);'),
            ('reader', 'if (reply.Error != null', 'return new(1, false, reply.Error.Message);'),
            ('reader', 'var state = row.State switch', 'return JsonSerializer.Serialize(row);'),
        ):
            with self.subTest(target=target, extra=extra):
                sources = {'model': MODEL, 'reader': READER}
                self.assertEqual(sources[target].count(anchor), 1)
                sources[target] = sources[target].replace(anchor, extra + ' ' + anchor, 1)
                with self.assertRaises(AssertionError):
                    self.require_history_diagnostics(UI, **sources)

    def test_display_names_cover_journal_methods_and_hide_unknown_strings(self):
        journal = COMMANDS.split('bool Journaled(', 1)[1].split('_ => false', 1)[0]
        journal = re.sub(r'=> c\.Gesture\?.Kind.*', '', journal)
        known = set(re.findall(r'"([a-z.-]+)"', journal)) | {'sky-probe', 'sky-navigation'}
        display = READER.split('row.Method switch', 1)[1].split('=> row.Method', 1)[0]
        self.assertEqual(set(re.findall(r'"([a-z.-]+)"', display)), known)
        self.assertTrue('_ => "未知操作"' in READER and '_ => " · 其他故障"' in READER)

    def test_paging_matches_host_order_and_discards_changed_pages(self):
        self.assertTrue('const int PageSize = 50;' in PROTOCOL)
        projection = HOST.split('case "diagnostics":', 1)[1].split('case ', 1)[0]
        self.assertTrue('OrderByDescending(Unresolved).ThenBy(e => e.Intent.Operation)' in projection)
        self.assertTrue('.Skip(c.Offset).Take(Protocol.PageSize + 1)' in projection)
        for guard in ('reply.Position != _position', 'live.Sequence > reply.Position.Sequence',
                      'reply.Position.Epoch != epoch', 'rows.Length > Protocol.PageSize',
                      'reply.More && rows.Length != Protocol.PageSize', '!first && rows.Length == 0',
                      '!_seen.Add(row.Id)', '!Follows(_last, row)', 'checked(offset + rows.Length)', '_seen.Clear()'):
            self.assertTrue(guard in READER, guard)
        self.assertTrue('dialog.IsPrimaryButtonEnabled = page.More' in UI)
        self.assertTrue('await LoadAsync(false)' in UI and 'await LoadAsync(true)' in UI)

    def test_close_unload_and_reconnect_invalidate_delayed_results(self):
        self.assertTrue('DialogHelper.ShowAsync(dialog)' in UI)
        self.assertTrue('dialog.Closing +=' in UI and 'lifetime.Cancel()' in UI)
        for owner in ('Unloaded', 'session.Changed'):
            self.assertTrue(f'{owner} +=' in UI and f'{owner} -=' in UI)
        self.assertTrue('IsCurrentLoad(generation)' in UI and 'generation == _session.InteractionGeneration' in MODEL)
        self.assertTrue('if (loading || !Current())' in UI)
        self.assertTrue(UI.index('await reader.ReadAsync(') < UI.index('if (!Current()) return;') < UI.index('records.Text = page.Text'))
        self.assertTrue(READER.index('ct.ThrowIfCancellationRequested()') < READER.index('await read(offset)') <
                        READER.rindex('ct.ThrowIfCancellationRequested()') < READER.index('rows.Select(Describe)'))

    def test_behavior_harness_links_production_reader(self):
        project = ET.parse(HERE / 'OriginalOperationHistoryChecks.csproj')
        linked = {(HERE / item.get('Include')).resolve() for item in project.findall('.//Compile')}
        self.assertEqual(linked, {VM / 'HostPageModels.OperationHistoryReader.cs', VM / 'HostPageModels.ShellProjection.cs'})
        self.assertTrue(all(path.is_file() for path in linked))


if __name__ == '__main__':
    unittest.main()
