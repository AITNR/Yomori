"""S06. Read source and use invented JSON only. Never open a live workspace or queue."""
import json
from pathlib import Path
import unittest
from xml.etree import ElementTree as ET


SRC = Path(__file__).resolve().parents[2] / 'src'
KEY = 'telemetry_upload_enabled'
OLD = ('telemetry_enabled', 'telemetry_script_logs', 'telemetry_consented')
KEYS = (KEY,) + OLD


def source(path):
    return (SRC / ('Yomori.' + path)).read_text(encoding='utf-8-sig')


def ordered(case, text, *tokens):
    offset = 0
    for token in tokens:
        found = text.find(token, offset)
        case.assertGreaterEqual(found, 0, token)
        offset = found + len(token)


class Wiring(unittest.TestCase):
    def test_legacy_revoke_waits_for_daily_task_and_reenable_is_deferred(self):
        vm = source('App/ViewModels/MainViewModel.cs')
        ordered(self, vm, 'internal bool TrySetTelemetryUpload(', 'TrySaveEdit(', 'return false;',
                'TelemetryService.Start(Config, uploadOnStartup: uploadOnStartup)', 'TelemetryService.Stop()')
        self.assertIn('TrySetTelemetryUpload(command.Value, uploadOnStartup: false',
                      source('App/ViewModels/MainViewModel.SpecialSettings.cs'))
        service = source('App/Services/TelemetryService.cs')
        ordered(self, service, 'CommonApplicationData', 'Stop(suppressToday: false)', '!_stopping.IsCompleted',
                'version == _stopVersion && config.TelemetryUploadEnabled',
                'if (uploadOnStartup) service.StartDailyUpload(config)', 'Stop(suppressToday: true)',
                '_stopVersion++', '_current = null', 'StopTimers(discardPending: true', 'DiscardInactiveUploads(day)',
                'public static void FinalizeSession()', '_current?.FinalizeCore()', '_ = StopTimers();',
                'StopTimers(bool discardPending = false', '_dailyStop.Cancel()', '_dailyTask ?? Task.CompletedTask',
                'using (owner)', 'DiscardPendingUploads(')
        daily = source('App/Services/TelemetryService.Daily.cs')
        ordered(self, daily, 'if (batch.Suppressed)', 'return;', 'TryUploadEventsAsync(',
                'if (saved?.Day == StartupDay) return saved;', 'if (!batch.AttachmentsPrepared)',
                'foreach (var part in batch.Pending.ToArray())', '"owner.lock"', 'FileShare.None',
                '"queue.ndjson"', 'batch.Suppressed = true', 'batch.Pending.Clear()', 'ClearAttachmentFiles()')

    def test_host_ui_reports_scope_without_starting_an_uploader(self):
        settings = ET.fromstring(source('App/Views/SettingsPage.xaml'))
        wizard = ET.fromstring(source('App/Views/InitWizardDialog.xaml'))
        tip, = [n.get('Body') for n in settings.iter() if n.get('Title') == '上报内容']
        note, = [n.get('Text') for n in wizard.iter() if '上报许可' in n.get('Text', '')]
        for part in ('本工作区', '当前后台不上传', '其他副本', '待上传队列'):
            self.assertIn(part, note)
        self.assertTrue(tip.startswith(note))
        for part in ('旧版启用上报后', '安装标识', '页面访问', '崩溃和失败操作统计', '前一天匹配到的原始日志文件'):
            self.assertIn(part, tip)
        self.assertTrue(any(n.get('Toggled') == 'OnTelemetryUploadToggled' for n in settings.iter()))
        page = source('App/ViewModels/HostPageModels.Settings.cs')
        self.assertIn(note, page)
        ordered(self, page, 'Policy?.UploadChoice == true', 'SpecialSettingKey.Telemetry => "telemetry"',
                'enabled: command.Value, generation: command.ExpectedRevision', 'actual.Value == command.Value')
        wiz = source('App/ViewModels/HostPageModels.Wizard.cs')
        ordered(self, wiz, 'WizardCurrent(basis)', 'Target: "telemetry", Enabled: upload',
                'Version: basis.Profile.Version', 'Policy?.UploadChoice == upload')
        host = source('Host/HostState.cs')
        ordered(self, host, '_config.UploadChoice, false,', '"profile"', 'c.Version != _config.Version',
                '_config.Edit(c.Operation, c.Target, c.Name, c.Enabled)')
        for text in (source('App/App.xaml.cs'), page, wiz, host, source('Host/HostMigrationRollback.cs')):
            self.assertNotIn('TelemetryService.', text)

    def test_both_workspace_writes_preserve_explicit_false(self):
        config = source('Infrastructure.Windows/WorkspaceConfiguration.cs')
        ordered(self, config, '_manager.LoadExisting()', 'UploadChoice = data.Any(',
                'current.TelemetryUploadChoice : null', '_manager.SaveWorkspacePreference(Version,',
                'case "revoke-upload" when enabled == false: next.TelemetryUploadChoice = false;',
                'default: EditSettings(', '_saves.TrySaveEdit(', 'if (!result.Succeeded)', 'Reload();')
        settings = source('Infrastructure.Windows/WorkspaceConfiguration.Settings.cs')
        manager = source('App/Services/ConfigManager.cs')
        ordered(self, settings, 'private void EditSettings(', 'source.Digest != Version', 'source.ParseObject()',
                'case "telemetry" when enabled.HasValue:', *OLD, 'root.Remove(old)',
                'root["telemetry_upload_enabled"] = enabled.Value', 'AtomicWrite(', 'source.IsCurrent', 'Reload();')
        ordered(self, manager, 'initializationCompleted ? true : null', 'defaultTelemetryUploadChoice = false',
                'void SaveWorkspacePreference(', 'source.Digest != version', 'case "revoke-upload":', *KEYS,
                'root.Remove(key)', 'root["telemetry_upload_enabled"] = false', 'AtomicWrite(', 'source.IsCurrent',
                'ReadLegacyFlag(legacyStats.Value)', 'ReadLegacyFlag(legacyLogs.Value)', 'ReadLegacyFlag(legacyConsent.Value)')
        ordered(self, source('App/Services/LegacyQueueSource.cs'), 'CheckNames(doc.RootElement)',
                'PropertyNameCaseInsensitive = true', 'StringComparer.OrdinalIgnoreCase', '!seen.Add(child.Name)')
        for text in (config, settings, manager):
            for forbidden in ('TelemetryService.', 'DiscardPendingUploads(', '"queue.ndjson"', '"daily.json"'):
                self.assertNotIn(forbidden, text)

    def test_monolith_projection_checks_raw_and_effective_values_before_publish(self):
        code = source('Host/HostMigrationRollback.cs')
        ordered(self, code, 'RollbackUploadKey = "telemetry_upload_enabled"', 'new(StringComparer.OrdinalIgnoreCase)',
                *OLD, 'VerifyUploadDisabled(JsonObject raw)', 'RollbackUploadKeys.Contains(p.Key)', 'keys.Length != 1',
                'keys[0].Key != RollbackUploadKey', 'is not JsonValue flag', '!flag.TryGetValue<bool>(out var enabled) || enabled',
                'throw new MigrationConflict', 'private static Export Reverse(', 'LegacyQueueSource.Capture(Path.Combine(path, Config))',
                'Where(RollbackUploadKeys.Contains).ToArray()) raw.Remove(key)', 'raw[RollbackUploadKey] = false',
                'VerifyUploadDisabled(raw)', 'ConfigManager.ProjectHistoricalQueue(raw)', 'VerifyDisabled(config.Settings)',
                'SerializeToUtf8Bytes(raw)', 'config.TelemetryUploadChoice != false', 'config.WindowsStartup',
                'package.Monolith ? Reverse(root) : null', '回到单体版后需重新开启', 'if (transfer.Package.Monolith)',
                'Fingerprint(export) != transfer.Projection', 'Write(Path.Combine(stage, Config), export.ConfigBytes',
                'VerifyUploadDisabled(LegacyQueueSource.Capture(Path.Combine(stage, Config)).ParseObject())',
                'VerifyDisabled(new ConfigManager(Path.Combine(stage, Config)).LoadExisting())',
                'Directory.Move(stage, output)', 'Owned(output)', 'VerifyUploadDisabled(outputConfig.ParseObject())',
                'Fingerprint(new Export(', '!= transfer.Projection', '回到单体版后需重新开启')
        reverse = code.split('private static Export Reverse(', 1)[1].split('private static void VerifyDisabled(', 1)[0]
        for forbidden in ('Write(', 'Save(', 'File.Delete(', 'TelemetryDir'):
            self.assertNotIn(forbidden, reverse)


# Independent counterexamples for the two readers and the monolith-only export contract.
def choice(raw, missing=None):
    data = {k.lower(): v for k, v in raw.items()}
    if KEY in data:
        return None if data[KEY] is None else data[KEY] is True
    return all(data.get(k) is True for k in OLD) if any(k in data for k in OLD) else missing


def preference(raw, enabled):
    return {**{k: v for k, v in raw.items() if k.lower() not in KEYS}, KEY: enabled}


def checked_copy(pairs, parsed):
    flags = [(k, v) for k, v in pairs if k.lower() in KEYS]
    return (len(flags) == 1 and flags[0][0] == KEY and flags[0][1] is False and parsed is False)


def resumable(raw, batch, initialized=True):
    """Only the same-day legacy startup case, with a prepared batch and available owner lock."""
    if choice(raw, missing=True if initialized else None) is not True or batch['suppressed']:
        return []
    return batch['pending']


class Counterexamples(unittest.TestCase):
    def test_missing_is_not_an_explicit_revocation(self):
        self.assertIsNone(choice({}))
        self.assertIs(choice({}, missing=False), False)  # LoadExisting
        self.assertIs(choice({}, missing=True), True)    # legacy, wizard already completed
        self.assertIsNone(choice({KEY: None}, missing=True))
        self.assertIs(choice(dict.fromkeys(OLD, True)), True)
        self.assertIs(choice({OLD[0]: True, OLD[1]: True}), False)
        self.assertIs(choice({**dict.fromkeys(OLD, True), KEY: False}), False)

    def test_revoke_reopen_and_reenable_leave_other_copies_and_pending_batch_alone(self):
        other = {KEY: True}
        batch = {'suppressed': False, 'pending': [1]}
        workspace = preference(dict.fromkeys(OLD, True), False)
        reopened = json.loads(json.dumps(workspace))
        self.assertIs(choice(reopened), False)
        enabled = preference(reopened, True)
        self.assertIs(choice(enabled), True)
        self.assertEqual(resumable(other, batch), [1])
        self.assertEqual(resumable(enabled, batch), [1])  # old export without revocation
        self.assertEqual(resumable({}, batch), [1])  # initialized and no stored choice
        self.assertEqual(resumable({}, batch, initialized=False), [])
        self.assertEqual(resumable(preference(enabled, False), batch), [])
        self.assertEqual(resumable(other, dict(batch, suppressed=True)), [])

    def test_export_preserves_input_and_denies_regardless_of_wizard_marker(self):
        for raw in ({}, {KEY: True}, {KEY: False}, {KEY: None}, {KEY.upper(): True}, dict.fromkeys(OLD, True),
                    {**dict.fromkeys(map(str.upper, OLD), True), KEY.title(): False}, {OLD[0]: True, OLD[2]: True}):
            payload = {'keep': {'future': True}, **raw}
            original = json.dumps(payload).encode()
            for completed in (False, True):
                with self.subTest(keys=list(raw), completed=completed):
                    source_data = json.loads(original)
                    out = preference(source_data, False)
                    self.assertEqual(out, {'keep': payload['keep'], KEY: False})
                    self.assertTrue(checked_copy(out.items(), choice(out, missing=False)))
                    self.assertIs(choice(out, missing=True if completed else None), False)
                    self.assertEqual(original, json.dumps(source_data).encode())

    def test_reject_mutated_output_even_if_reader_would_default_to_false(self):
        valid = [(KEY, False)]
        for mutated in ([], [(KEY.upper(), False)], valid * 2, valid + [(KEY.upper(), True)],
                        *([(KEY, value)] for value in (None, 0, 'false', True)),
                        *(valid + [(old.upper(), False)] for old in OLD)):
            self.assertFalse(checked_copy(mutated, False))
        for parsed in (None, True):
            self.assertFalse(checked_copy(valid, parsed))


if __name__ == '__main__':
    unittest.main()
