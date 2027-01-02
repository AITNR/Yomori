"""Offline source contracts and negative mutations. Never start Yomori or inspect a workspace."""
from pathlib import Path
import unittest

SRC = Path(__file__).resolve().parents[2] / 'src'
HOST = SRC / 'Yomori.Host'
APP = SRC / 'Yomori.App'


def read(path):
    return path.read_text(encoding='utf-8-sig')


SETTINGS = read(HOST / 'HostState.Settings.cs')
USAGE = read(HOST / 'HostState.LogUsage.cs')
ADMIT, SCAN = USAGE.split('private sealed class LogUsageScan(', 1)


def ordered(text, *items):
    offset = 0
    for item in items:
        start = text.find(item, offset)
        if start < 0:
            raise AssertionError('missing or out of order: ' + item)
        offset = start + len(item)


def check_lock_scope(text):
    ordered(text, '_logUsageWorker is not { IsCompleted: true }', 'return Failure(id, "busy"',
            'var basis = Position', 'var batch = _active', 'var root = _workspace.Root',
            'CreateLinkedTokenSource(wait, deadline.Token)', '_config.CheckCurrent()',
            'token.ThrowIfCancellationRequested()', '_logUsageWorker = null;', '_gate.Release();',
            'try', 'worker = Task.Run(() => LogUsageScan.Read(root, token), token)',
            'result = await worker.WaitAsync(token)', 'finally', 'await _gate.WaitAsync(CancellationToken.None)',
            '_logUsageWorker = worker ?? Task.CompletedTask', 'token.ThrowIfCancellationRequested()',
            'result.OverLimit', 'result.Summary == null', 'using var pin = _config.PinCurrent()',
            'token.ThrowIfCancellationRequested()', 'ObjectId: result.Summary')
    if (text.count('_gate.Release()') != 1 or text.count('_gate.WaitAsync(') != 1 or
            '_config.PinCurrent()' in text.split('await _gate.WaitAsync', 1)[0] or
            text.count('ObjectId:') != 1):
        raise AssertionError('lock or publication scope changed')


def check_revalidation(text):
    ordered(text, 'await _gate.WaitAsync(CancellationToken.None)', 'Process.GetProcessById(peer)',
            'request.Epoch != Epoch', 'basis != Position', 'batch != _active',
            'request.Command.Version != _config.Version', 'request.Command.Revision != _calendar.Revision',
            'ShuttingDown', '_maintenance', '_blocked', '_repairOperation.HasValue', '_inputOperation.HasValue',
            'current.StartTime.ToFileTimeUtc() != started', 'current.MainModule?.FileName, paired',
            'StringComparison.OrdinalIgnoreCase', 'current.HasExited', 'return Failure(id, "stale"',
            '_config.CheckCurrent()', '_config.PinCurrent()', 'token.ThrowIfCancellationRequested()',
            'current.HasExited', 'ObjectId: result.Summary')


class LogUsageContracts(unittest.TestCase):
    def test_active_session_route_and_exact_envelope(self):
        ordered(read(APP / 'Views/SettingsPage.xaml.cs'), 'RefreshExternalLogUsageAsync(', 'VM.MaintenanceAsync("logs")')
        ordered(read(APP / 'ViewModels/HostPageModels.Settings.Network.cs'), 'ISettingsPage.MaintenanceAsync(',
                'if (action == "logs")', 'SettingsRequestAsync(now, new("settings-usage", Target: "logs"))')
        ordered(read(HOST / 'HostState.cs'), 'webReadOnly && !IsWebReadCommand', 'IsSettingsRequest(request.Command)',
                'SettingsRequestAsync(request, peer, wait)', 'await _gate.WaitAsync(wait)', 'case "stop-script":',
                'case "stop":', '_owner.Stop(')
        before, after = SETTINGS.split('return await ReadSettingsLogUsageAsync(request, peer, started, paired, wait);')
        ordered(before, 'await _gate.WaitAsync(wait)', 'id == Guid.Empty', 'peer <= 0', 'c.Version != _config.Version',
                'c.Revision != _calendar.Revision', 'request.Epoch != Epoch', 'ShuttingDown', 'Process.GetProcessById(peer)',
                'frontend.MainModule?.FileName, paired', 'frontend.HasExited', 'frontend.StartTime.ToFileTimeUtc()',
                'var expected = new Command(', '_maintenance || _blocked || _repairOperation.HasValue || _inputOperation.HasValue',
                'if (c == expected && c.Method == "settings-usage" && c.Target == "logs")')
        for marker in ('_active.HasValue', '_config.PinCurrent()', 'SettingsLogUsage()'):
            self.assertNotIn(marker, before)
        self.assertNotIn('SettingsLogUsage()', after)
        ordered(after, '"mirror" => SettingsCredentialStatus(', '"github" => SettingsCredentialStatus(',
                'if (_active.HasValue || _packages.Busy)', 'approval.Peer != peer', 'approval.Started != started',
                'c.Target == "prune" && save', 'keep == _config.Preferences.ExternalLogKeepFiles',
                'using var pin = _config.PinCurrent()', 'applying = true', 'SettingsLogUsage(keep)',
                'finally { _gate.Release(); }')

    def test_hung_worker_keeps_its_slot_after_timeout(self):
        check_lock_scope(ADMIT)
        ordered(ADMIT, 'Reply TimedOut() => Failure(id, "log-usage-timeout"', 'worker.WaitAsync(token)',
                'catch (OperationCanceledException)', 'deadline.IsCancellationRequested && !wait.IsCancellationRequested',
                'return TimedOut()')
        for old, bad in [('worker ?? Task.CompletedTask', 'Task.CompletedTask'), ('worker.WaitAsync(token)', 'worker'),
                         ('WaitAsync(CancellationToken.None)', 'WaitAsync(wait)'),
                         ('_gate.Release();', 'using var pin = _config.PinCurrent();'),
                         ('_logUsageWorker = null;', ''), ('result.Summary == null', 'false')]:
            with self.subTest(missing=old), self.assertRaises(AssertionError):
                check_lock_scope(ADMIT.replace(old, bad))

    def test_read_does_not_accept_extra_command_fields_or_consume_a_prompt(self):
        before = SETTINGS.split('return await ReadSettingsLogUsageAsync(', 1)[0]
        self.assertIn('var expected = new Command(c.Method, Revision: c.Revision, Target: c.Target, Version: c.Version);',
                      before)
        self.assertTrue(before.rstrip().endswith('if (c == expected && c.Method == "settings-usage" && c.Target == "logs")'))
        for field in ('_settingsPrompt', 'request.Command.Name', 'request.Command.Instance', 'request.Command.Enabled',
                      'request.Command.Target', 'Changed(', 'SettingsLogUsage(keep)'):
            self.assertNotIn(field, USAGE)
        ordered(read(HOST / 'HostState.cs'), 'webReadOnly && !IsWebReadCommand', 'IsMirrorRequest(request.Command)',
                'IsSettingsRequest(request.Command)')

    def test_delayed_timer_cannot_publish_an_overdue_result(self):
        timeout = 'if (_clock.GetElapsedTime(began) >= budget) return TimedOut();'
        ordered(ADMIT, 'began = _clock.GetTimestamp()', 'budget = TimeSpan.FromSeconds(2)',
                'new CancellationTokenSource(budget, _clock)', '_config.CheckCurrent()', timeout,
                '_gate.Release()', 'await _gate.WaitAsync(CancellationToken.None)', timeout,
                '_config.PinCurrent()', 'current.HasExited', timeout, 'ObjectId: result.Summary')

    def test_stale_results_are_not_published(self):
        check_revalidation(ADMIT)
        for lost in ('basis != Position', 'batch != _active', 'request.Epoch != Epoch', 'request.Command.Version',
                     'request.Command.Revision', 'current.StartTime.ToFileTimeUtc()', 'current.MainModule',
                     'current.HasExited', 'ShuttingDown', '_maintenance', '_blocked', '_inputOperation', '_repairOperation'):
            with self.subTest(lost=lost), self.assertRaises(AssertionError):
                check_revalidation(ADMIT.replace(lost, 'false'))

    def test_no_contents_writes_or_sorting(self):
        for forbidden in ('_gate', '_config', '_workspace', '_settingsPrompt', 'File.Read', 'File.Open', 'FileStream',
                          'Directory.Exists(', 'File.Exists(', 'EnumerateFiles(', 'OrderBy', 'ToArray(', 'ToList(',
                          '.Delete(', '.Write(', 'CreateDirectory(', 'TaskLogModel', 'SettingsLogUsage('):
            self.assertNotIn(forbidden, SCAN)
        ordered(SCAN, 'catch (OperationCanceledException)', 'throw;', 'catch (InvalidDataException)',
                'OverLimit: true', 'catch (Exception) { return default; }')
        self.assertIn('"log-usage-unavailable"', ADMIT)
        self.assertIn('"log-usage-limit"', ADMIT)

    def test_identity_and_bounds_cover_unmanaged_entries(self):
        ordered(SCAN, 'Capture(logs, verify: false)', 'Capture(logs, verify: true)',
                'if (_entries.Count != 0) throw', '原始日志共', 'Match("", before, verify)',
                'Children(logs)', 'name != "local"', 'name.StartsWith("agent-"', 'int.TryParse(name.AsSpan(6)',
                'Match(name, stamp, verify)', 'Children(channel)', 'RawLogArchive.IsManagedName(file.Name)',
                'Inspect(handle, directory: false)', 'Match(name + "/" + file.Name, info, verify)',
                '++_count > RawLogArchive.MaxRootArchives', 'info.Size > RawLogArchive.MaxArchiveBytes',
                'info.Size > RawLogArchive.MaxRootBytes - _bytes', '_bytes += info.Size',
                'Inspect(folder, directory: true) != stamp', 'Inspect(root, directory: true) != before',
                '_entries.Remove(name, out var prior) || prior != stamp', 'AttributesToSkip = 0',
                'IgnoreInaccessible = false', 'EnumerateFileSystemInfos("*", options)', 'token.ThrowIfCancellationRequested()',
                'entries.MoveNext()', '++_visited > MaxEntries', 'item.Attributes & Unsafe', 'yield return item')
        self.assertEqual(1, SCAN.count('_visited = 0;'))
        self.assertIn('const int MaxEntries = 8192;', SCAN)

    def test_only_validated_directory_handles_can_lead_to_child_lookup(self):
        ordered(SCAN, 'FileAttributes.ReparsePoint', 'FileAttributes.Device', 'FileAttributes.Offline',
                'Path.IsPathFullyQualified(root)', 'DriveType.Fixed', 'parents.Count >= 32', 'parents.Push(dir)',
                'foreach (var dir in parents)', 'Open(dir.FullName, directory: true)', 'pins.Push(pin)',
                'Inspect(pin, directory: true)', 'Path.Combine(root, "logs")', 'finally', 'pin.Dispose()',
                'Open(logs.FullName, directory: true, allowMissing: true)', 'root.IsInvalid',
                'Inspect(root, directory: true)', 'Children(logs)', 'Open(channel.FullName, directory: true)',
                'Inspect(folder, directory: true)', 'Children(channel)', 'Open(file.FullName, directory: false)',
                'OpenReparsePoint = 0x00200000', 'directory ? ListDirectory | ReadAttributes : ReadAttributes',
                'directory ? FileShare.Read :', 'OpenExisting, OpenReparsePoint | BackupSemantics',
                'allowMissing && Marshal.GetLastWin32Error() == FileNotFound', 'throw new IOException()',
                'GetFileInformationByHandle(', 'data.Attributes & Unsafe', 'FileAttributes.Directory) != directory',
                'data.Links != 1', 'throw new UnauthorizedAccessException()', 'data.Volume', 'data.IndexHigh',
                'data.CreatedHigh', 'data.WriteHigh', 'data.SizeHigh')
        self.assertEqual(1, SCAN.count('allowMissing: true'))

    def test_only_missing_leaf_can_be_empty_and_all_other_open_errors_fail(self):
        ordered(SCAN, 'private SafeFileHandle Open(', 'bool allowMissing = false', 'token.ThrowIfCancellationRequested()',
                'CreateFileW(', 'if (!handle.IsInvalid) return handle;', 'const int FileNotFound = 2;',
                'if (allowMissing && Marshal.GetLastWin32Error() == FileNotFound) return handle;',
                'handle.Dispose();', 'throw new IOException();')
        self.assertNotIn('catch (IOException)', SCAN)
        self.assertNotIn('catch (UnauthorizedAccessException)', SCAN)


if __name__ == '__main__':
    unittest.main()
