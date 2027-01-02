"""Offline source checks and a virtual clock. Never open a process or a named object."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET


SRC = Path(__file__).resolve().parents[2] / 'src'
INFRA = SRC / 'Yomori.Infrastructure.Windows'
APP = SRC / 'Yomori.App'
HOST = SRC / 'Yomori.Host'


def source(path):
    return path.read_text(encoding='utf-8-sig')


DEADLINE = source(INFRA / 'GraphicsTrimDeadline.cs')
DELAY = int(re.search(r'const int DelayMs = ([0-9_]+);', DEADLINE)[1])
PERMIT = source(INFRA / 'GraphicsTrimPermit.cs')
SESSION = source(INFRA / 'GraphicsSession.cs')
WORKER = source(INFRA / 'GraphicsWorker.cs')


class Worker:
    """One fake worker per instance. The set models one-use permits, including revocation."""
    def __init__(self, instance, permits, calls, enabled=True):
        self.instance, self.permits, self.calls = instance, permits, calls
        self.started = None
        self.done = False
        if enabled:
            permits.add(instance)

    def pump(self, now, session, *, current=True):
        if self.done:
            return
        if self.started is None:
            if session is not None:
                self.started = now, session
            return
        first, expected = self.started
        if session != expected or now < first:
            self.done = True
        elif now - first >= DELAY:
            self.done = True
            if current and self.instance in self.permits:
                self.permits.remove(self.instance)
                self.calls.append((self.instance, session, now))


class WorkingSetChecks(unittest.TestCase):
    def ordered(self, text, *tokens):
        position = 0
        for token in tokens:
            index = text.find(token, position)
            self.assertNotEqual(index, -1, token)
            position = index + len(token)

    def test_saved_preference_and_both_connection_paths(self):
        config = source(INFRA / 'WorkspaceConfiguration.cs')
        self.assertIn('_trimWorkingSetOnIdle = true;', source(APP / 'Models/AppConfig.cs'))
        self.assertIn('SettingKey.TrimWorkingSetOnIdle => "trim_working_set_on_idle"',
                      source(APP / 'ViewModels/HostPageModels.Settings.cs'))
        settings = source(INFRA / 'WorkspaceConfiguration.Settings.cs').split('private void EditSettings(', 1)[1]
        self.ordered(settings, '"trim_working_set_on_idle"', 'root[key] = enabled.Value', 'AtomicWrite(',
                     'if (key == "trim_working_set_on_idle" && enabled == false) CancelWorkingSetTrim();', 'Reload();')
        self.assertNotIn('CancelWorkingSetTrim()', settings.split('AtomicWrite(', 1)[0])
        self.ordered(config, 'WorkingSetTrimCancellation => _value.TrimWorkingSetOnIdle',
                     '(_workingSetTrim ??= new()).Token : new(canceled: true)', 'private void CancelWorkingSetTrim()',
                     '_workingSetTrim = null;', 'pendingTrim.Cancel();', 'pendingTrim.Dispose();', 'private void Reload()',
                     'if (!current.TrimWorkingSetOnIdle) CancelWorkingSetTrim();')
        for file in ['HostState.Graphics.cs', 'HostState.AgentAdmission.cs']:
            self.assertRegex(source(HOST / file), r'new GraphicsSession[(][^;]+, target, _config.WorkingSetTrimCancellation[)]')
        self.ordered(SESSION, 'PumpAsync(pipe, image, trimCancellation)', 'CreateLinkedTokenSource(_closed.Token)',
                     'LocalPipe.Verify(pipe, image)', 'using var trim = GraphicsTrimPermit.Create(Instance, trimCancellation, stop.Token)',
                     'new GraphicsHello(Instance, Target, trim?.Id ?? Guid.Empty)', 'public void Close()', '_closed.Cancel();')

    def test_worker_owns_one_real_connection_regardless_of_views(self):
        self.assertIn('if (args is ["--graphics-worker", var nonce, var parent]) return GraphicsWorker.Run(nonce, parent);',
                      source(HOST / 'Program.cs'))
        self.assertIn('ArgumentList = { "--graphics-worker", nonce, Environment.ProcessId.ToString() }', SESSION)
        self.ordered(WORKER, 'LocalPipe.Verify(pipe, Environment.ProcessPath!)', 'hello.Instance == Guid.Empty',
                     'hello.TrimPermit == Guid.Empty ? null : new GraphicsTrimDeadline()',
                     '!next.IsFaulted && !next.IsCanceled && pipe.IsConnected', 'WaitForSingleObject(ownerHandle, 0) == 258',
                     'desktop.ConnectedSession == session', 'WorkingSetTrimmer.TryTrim(correlation,',
                     'GraphicsTrimPermit.TryClaim(hello.Instance, hello.TrimPermit, Current)',
                     'desktop.Pump()', 'desktop.Created && trim is { Finished: false }',
                     'trim.Due(Environment.TickCount64, session)', 'TrimIfCurrent(connected)')
        self.ordered(WORKER, 'public int? ConnectedSession', '_embedded.ConnectedSession',
                     '_surface.State == MstscaxSurfaceState.Connected ? 0 : null', 'if (Created) throw')
        self.ordered(source(INFRA / 'EmbeddedDesktop.cs'), 'internal int? ConnectedSession',
                     '_client.State != RdpClientState.Connected', '_client.Session', 'session > 0 ? session : null')
        self.assertEqual(WORKER.count('WorkingSetTrimmer.TryTrim('), 1)
        self.assertNotIn('WorkingSetTrimmer', SESSION)
        self.assertNotIn('Lease', DEADLINE)
        self.assertEqual(DELAY, 18_000)
        self.ordered(DEADLINE, 'if (Finished) return false;', 'if (!_session.HasValue)',
                     'if (session.HasValue)', '(_session, _connectedAt) = (session, now)',
                     'session != _session || now < _connectedAt', 'Finished = true;', 'return false;',
                     'now - _connectedAt < DelayMs', 'Finished = true;', 'return true;')

    def test_cancellation_competes_with_the_last_check_and_does_not_use_the_command_queue(self):
        self.ordered(PERMIT, 'Guid.NewGuid()', '{instance:N}.{id:N}', 'preference.IsCancellationRequested',
                     'connection.IsCancellationRequested', 'new Semaphore(1, 1,', 'if (!created)', 'return null;',
                     'preference.Register(permit.Revoke)', 'connection.Register(permit.Revoke)',
                     'Interlocked.Exchange(ref _permission, null)', 'permission.WaitOne(0)',
                     '_connection.Dispose();', '_preference.Dispose();',
                     'if (!Semaphore.TryOpenExisting(Name(instance, id), out var permission)) return false;',
                     'current() && permission.WaitOne(0)', 'catch (Exception)', 'return false;')
        for token in ('.Release(', '_send', 'ArgumentList', 'GetProcessById', 'GetProcessesByName'):
            self.assertNotIn(token, PERMIT)
        for text in (PERMIT, SESSION, WORKER):
            self.assertNotRegex(text, r'(?:FailureLog[.]Write|Console[.]|ArgumentList)[^;]*(?:TrimPermit|permit[.]Id|Name[(]instance)')

    def test_trimmer_is_shared_and_uses_only_the_current_handle(self):
        trimmer = source(APP / 'Services/WorkingSetTrimmer.cs')
        self.ordered(trimmer, 'GetCurrentProcess()', 'process.WorkingSet64',
                     'if (tryClaim != null && !tryClaim()) return null;', 'EmptyWorkingSet(process.Handle)')
        for token in ('GetProcessById', 'GetProcesses', 'OpenProcess(', 'Kill('):
            self.assertNotIn(token, trimmer)
        for project, attribute in [('Yomori.Shared.Windows', 'Include'), ('Yomori.App', 'Remove')]:
            xml = ET.parse(SRC / project / (project + '.csproj'))
            self.assertEqual(sum(item.get(attribute, '').endswith('Services/WorkingSetTrimmer.cs')
                                 for item in xml.iter('Compile')), 1)
        friends = {node.get('Include') for node in ET.parse(SRC / 'Yomori.Shared.Windows/Yomori.Shared.Windows.csproj')
                   .iter('InternalsVisibleTo')}
        self.assertTrue({'Yomori.Infrastructure.Windows', 'Yomori'} <= friends)
        for page in ('SettingsPage.xaml', 'HomePage.xaml'):
            tips = [e.get('Body') for e in ET.parse(APP / 'Views' / page).iter() if e.get('Title') == '工作集内存整理']
            self.assertEqual(len(tips), 1)
            for phrase in ('18 秒', '图形进程只整理自身', '断开连接或关闭开关'):
                self.assertIn(phrase, tips[0])

    def test_simulated_success_and_view_changes_do_not_repeat_or_postpone(self):
        permits, calls = set(), []
        for mode, native in [('mstscax', 0), ('mstscax_capture', 0), ('embedded', 7), ('direct_gpu', 8)]:
            worker = Worker(mode, permits, calls)
            worker.pump(0, None)
            worker.pump(55_000, None)
            for now in (60_000, 62_000, 77_999):
                worker.pump(now, native)
            self.assertFalse(any(key == mode for key, _, _ in calls))
            for now in (78_000, 78_001, 800_000):
                worker.pump(now, native)
            self.assertEqual([row for row in calls if row[0] == mode], [(mode, native, 78_000)])

    def test_simulated_stale_or_revoked_work_is_final(self):
        for cause in ('disabled', 'disconnect', 'native-replaced', 'clock', 'close', 'missing', 'lost-parent', 'late-disconnect'):
            with self.subTest(cause=cause):
                permits, calls = set(), []
                old = Worker('old', permits, calls, enabled=cause != 'disabled')
                old.pump(5, 7)
                if cause == 'disconnect':
                    old.pump(100, None)
                if cause == 'native-replaced':
                    old.pump(100, 8)
                if cause == 'clock':
                    old.pump(4, 7)
                if cause in ('close', 'missing'):
                    permits.clear()
                old.pump(18_005, 7, current=cause not in ('lost-parent', 'late-disconnect'))
                old.pump(40_000, 7)
                self.assertEqual(calls, [])

    def test_simulated_disable_reenable_and_reconnection_with_same_native_number(self):
        permits, calls = set(), []
        a, b = Worker('A', permits, calls), Worker('B', permits, calls)
        a.pump(0, 1)
        b.pump(6000, 1)
        permits.clear()  # Switching off revokes all pending workers, even with a full command queue.
        new = Worker('A2', permits, calls)
        new.pump(7000, 1)
        for old in (a, b):
            old.pump(24_000, 1)
        new.pump(24_999, 1)
        self.assertEqual(calls, [])
        new.pump(25_000, 1)
        self.assertEqual(calls, [('A2', 1, 25_000)])

    def test_simulated_worker_scope_and_cancellation_at_the_deadline(self):
        permits, calls = set(), []
        a, b, c = [Worker(key, permits, calls) for key in ('A', 'B', 'C')]
        for worker, now in ((a, 0), (b, 2000), (c, 4000)):
            worker.pump(now, 1)
        permits.remove('A')  # A closes. B and C still belong to their original workers.
        a.pump(18_000, 1)
        b.pump(20_000, 1)
        c.pump(22_000, 1)
        self.assertEqual(calls, [('B', 1, 20_000), ('C', 1, 22_000)])
        self.assertFalse(permits)

    def test_simulated_write_failure_and_post_write_reload_failure(self):
        for write_ok, enabled, expected in [(False, False, 1), (True, True, 1), (True, False, 0)]:
            with self.subTest(write_ok=write_ok, enabled=enabled):
                permits, calls = set(), []
                worker = Worker('A', permits, calls)
                worker.pump(1, 0)
                if write_ok and not enabled:
                    permits.clear()
                # No successful reload is needed to revoke an already saved disable.
                worker.pump(18_001, 0)
                self.assertEqual(len(calls), expected)


if __name__ == '__main__':
    unittest.main(verbosity=2)
