"""A18 offline checks. Read source and explore scheduling, never start a host."""
import re
import unittest
from pathlib import Path


SRC = Path(__file__).resolve().parents[2] / 'src'
HOST = SRC / 'Yomori.Host'


def source(name, root=HOST):
    return (root / name).read_text(encoding='utf-8-sig')


def between(text, first, last):
    start = text.index(first)
    return text[start:text.index(last, start + len(first))]


def ordered(text, *markers):
    offset = 0
    for marker in markers:
        index = text.find(marker, offset)
        if index < 0:
            raise AssertionError(f'missing or out of order: {marker}')
        offset = index + len(marker)


STATE = source('HostState.cs')
DISPATCH = between(STATE, 'async Task<Reply> DispatchAsync(', 'finally { _gate.Release(); }')
SETTINGS = source('HostState.Settings.cs')
MODEL = between(SETTINGS, 'if (c.Target == "model" && save', 'catch (OperationCanceledException)')
PACKAGE = source('Yomori.App/Services/TaskLogModelPackage.cs', SRC)


class AdmissionChecks(unittest.TestCase):
    def test_desktop_and_http_have_separate_slots_but_share_state(self):
        program = source('Program.cs')
        http = source('WorkspaceMcp.cs')
        ordered(program, 'Enumerable.Range(0, 8)', 'async Task ListenAsync()', 'LocalPipe.Listen(',
                'WaitForConnectionAsync(', 'CancelAfter(TimeSpan.FromSeconds(10))', 'LocalPipe.Verify(',
                'ReadAsync<Hello>', 'ReadAsync<Request>', 'await state.DispatchAsync(', 'WriteAsync(pipe, reply')
        ordered(http, 'Enumerable.Range(0, 4)', 'GetContextAsync()', '_access.Authorized(',
                'ReadExactlyAsync(', '_state.McpMode', 'await RpcAsync(', 'await _state.SkyTargetsAsync(',
                'await _state.McpAsync(')
        for name in ('HostState.Mcp.cs', 'HostState.Sky.cs'):
            ordered(source(name), 'await _gate.WaitAsync(ct)', 'McpMode', 'finally { _gate.Release(); }')
        ordered(DISPATCH, 'webReadOnly && !IsWebReadCommand', 'IsSettingsRequest(',
                'await _gate.WaitAsync(wait)', 'request.Epoch != Epoch', 'if (ShuttingDown)',
                'case "revoke-mcp":', 'c.Enabled != false', 'RevokeDelegation()', 'StopMcp?.Invoke()',
                'case "stop-script":', 'c.Enabled != true', '_owner.StopScript(', 'endpoint.CanStopScript',
                'case "stop":', '_owner.Stop(')

    def test_run_executes_outside_dispatch_and_pause_yields_for_stop(self):
        owner = source('Yomori.Application/RunOwner.cs', SRC)
        ordered(owner, 'bool StopScript(', 'session.Work.Command != command', 'supports(generation)',
                'session.Stop.Cancel()', 'bool Stop(', 'active.Id != batch', 'session.Stop.Cancel()',
                'beforeLaunch(plans)', 'calendar.Bind(work)', '_current = active', '_ = Task.Run(',
                'await executor.ExecuteAsync(', 'returnToOwner(')
        ordered(source('HostState.RunControl.cs'), 'Task.WhenAll(', '!receipts.IsCompleted',
                'if (release) _gate.Release()', 'await receipts', 'finally',
                'if (release) await _gate.WaitAsync(CancellationToken.None)', 'ProjectActiveRun()')
        ordered(STATE, 'async Task FinishAsync(', 'await _gate.WaitAsync()', '_owner.Settle(',
                'finally { _gate.Release(); }')

    def test_repair_excludes_active_batch_and_revoke_remains_available(self):
        repair = source('HostState.AgentRepair.cs')
        ordered(repair, '!_active.HasValue', '_owner.ActiveBatch == null', '!CanRepair(',
                '_repairOperation = c.Operation', '_gate.Release()', 'await Task.Run(',
                'finally', 'await _gate.WaitAsync(')
        self.assertIn('"revoke-mcp"', between(DISPATCH, 'if (_repairOperation.HasValue', 'return Busy(id)'))
        ordered(SETTINGS, 'if (_active.HasValue || _packages.Busy)', 'approval.Peer != peer',
                '_settingsPrompt = null', 'RdpUnlockService.RestoreRegistryAsync(', 'c.Target == "model"')

    def test_model_preparation_and_worker_wait_leave_gate_and_revalidate(self):
        self.assertFalse('await TaskLogModelPackage.ImportAsync(value)' in MODEL)
        self.assertEqual(MODEL.count('prepared.Commit('), 1)
        ordered(MODEL, 'Workspace.CheckPath(value)', '_modelImport = approval.Id', '_gate.Release()',
                'await TaskLogModelPackage.PrepareImportAsync(value, wait)', 'finally',
                'await _gate.WaitAsync(CancellationToken.None)', 'if (!CurrentImport())',
                'prepared.SuspendAsync()', '_gate.Release()', 'await stopping;',
                'finally', 'await _gate.WaitAsync(CancellationToken.None)', '_config.PinCurrent()',
                'if (!CurrentImport())', 'wait.ThrowIfCancellationRequested()', 'applying = true',
                'prepared.Commit(', 'Changed("settings", null)', 'finally', 'prepared?.Dispose()',
                '_modelImport = null')
        current = between(MODEL, 'bool CurrentImport()', '_modelImport = approval.Id')
        for guard in ('_modelImport', '_sequence', 'Epoch', '_config.Version', '_calendar.Revision',
                      'approval.Created', 'TimeSpan.FromSeconds(60)', 'frontend.HasExited',
                      '_active', '_owner.ActiveBatch', '_packages.Busy', '_repairOperation',
                      '_inputOperation', '_blocked', '_maintenance', 'ShuttingDown', 'ShutdownPending'):
            self.assertIn(guard, current)

    def test_preparation_blocks_every_exit_path(self):
        shutdown = source('HostState.Shutdown.cs')
        ordered(shutdown, 'bool ExitWorkInProgress =>', '_modelImport.HasValue',
                'bool ExitProtectionActive => ExitWorkInProgress', 'bool ExitBusy =>', 'ExitProtectionActive',
                'bool CanRequestExit(', 'ExitWorkInProgress) return false', 'bool PowerBlocked => ExitBusy',
                'void CheckShutdown()', 'if (PowerBlocked', 'CancelPostRunActions()', 'RequestPowerOff(')
        ordered(STATE, 'void CheckAutoExit()', 'ExitProtectionActive', 'CancelAutoExit()',
                'ShuttingDown = true', 'bool TryExitWhenIdle()', '!CanRequestExit(', 'ShuttingDown = true')
        ordered(DISPATCH, '!CanRequestExit(peer)', 'ShuttingDown = c.Method')


class ImportScheduleTests(unittest.TestCase):
    """Replay the actual gate transitions. Synthetic delays are not measurements."""

    @staticmethod
    def trace(body):
        gate = True  # SettingsRequestAsync enters the model branch with the gate held.
        states = {}
        events = ('_gate.Release()', '_gate.WaitAsync(CancellationToken.None)',
                  'await TaskLogModelPackage.PrepareImportAsync', 'await TaskLogModelPackage.ImportAsync',
                  'prepared.SuspendAsync()', 'await stopping;', 'prepared.Commit(', 'prepared?.Dispose()',
                  '_modelImport = null')
        for event in re.findall('|'.join(map(re.escape, events)), body):
            if event.startswith('_gate.'):
                acquire = 'WaitAsync' in event
                if gate == acquire:
                    raise AssertionError('double acquire or double release')
                gate = acquire
            else:
                states[event] = gate
        if not gate:
            raise AssertionError('outer finally releases without ownership')
        return states

    def test_slow_archive_counterexample_and_atomic_cutover(self):
        # A valid peer arrives with a free desktop listener and a finite dispatch budget.
        timeout = int(re.search(r'wait\.CancelAfter\(TimeSpan\.FromSeconds\((\d+)\)', source('Program.cs'))[1])
        self.assertIn('await _gate.WaitAsync(wait)', DISPATCH)
        self.assertIn('await _gate.WaitAsync(wait)', SETTINGS)
        self.assertIn('SemaphoreSlim _gate = new(1, 1)', STATE)
        old = self.trace('await TaskLogModelPackage.ImportAsync(value);')
        actual = self.trace(MODEL)
        for delay in (timeout + 1, timeout * 3):
            def times_out(locked):
                return (delay if locked else 0) >= timeout
            self.assertTrue(times_out(old['await TaskLogModelPackage.ImportAsync']))
            for event in ('await TaskLogModelPackage.PrepareImportAsync', 'await stopping;',
                          'prepared?.Dispose()'):
                self.assertFalse(times_out(actual[event]), event)
        for event in ('prepared.SuspendAsync()', 'prepared.Commit(', '_modelImport = null'):
            self.assertTrue(actual[event], event)
        with self.assertRaises(AssertionError):
            self.trace(MODEL.replace('_gate.Release()', '', 1))
        with self.assertRaises(AssertionError):
            self.trace(MODEL.replace('_gate.WaitAsync(CancellationToken.None)', '_gate.WaitAsync(wait)'))

    def test_late_worker_failure_is_joined_before_resume_and_exit(self):
        worker = source('Yomori.App/Services/TaskLogModel.cs', SRC)
        ordered(worker, 'Task SuspendForImportAsync()', 'StopSession();', 'return _stopping;',
                'void StopSession()', '_stopping = session.StopAsync()', 'Task StopAsync()',
                'await worker', 'process?.Dispose()')
        ordered(MODEL, '_modelImport = approval.Id', 'var stopping = prepared.SuspendAsync()',
                '_gate.Release()', 'try { await stopping; }', 'finally',
                'await _gate.WaitAsync(CancellationToken.None)', 'if (!CurrentImport()) return Refuse()',
                'prepared.Commit(wait)', 'finally', 'prepared?.Dispose()',
                'await _gate.WaitAsync(CancellationToken.None)', 'if (_modelImport == approval.Id) _modelImport = null')
        self.assertNotIn('stopping.WaitAsync', MODEL)
        self.assertNotIn('Task.WhenAny', MODEL)
        ordered(PACKAGE, 'Task SuspendAsync()', '_stopping = TaskLogModel.SuspendForImportAsync()',
                'await _stopping.ConfigureAwait(false)', 'catch (Exception ex)', 'throw;',
                '_stopping?.IsCompletedSuccessfully != true', 'public void Dispose()',
                'if (_suspended) TaskLogModel.ResumeAfterImport()', 'finally { Imports.Release(); }')

    def test_stale_approval_or_another_import_cannot_publish(self):
        ordered(SETTINGS, 'c.Target == "model" && (_modelImport.HasValue || ShutdownPending',
                'return Busy(id)', 'approval.Id != c.Instance', 'approval.Peer != peer',
                'approval.Started != started', '_settingsPrompt = null', '_modelImport = approval.Id')
        current = between(MODEL, 'bool CurrentImport()', '_modelImport = approval.Id')
        for condition in ('_modelImport == approval.Id', '_sequence == sequence', '_settingsPrompt == null',
                          'request.Epoch == Epoch', 'approval.Version == _config.Version',
                          'approval.Revision == _calendar.Revision', '!wait.IsCancellationRequested',
                          '!frontend.HasExited', '!_active.HasValue', '_owner.ActiveBatch == null',
                          '_clock.GetElapsedTime(approval.Created) < TimeSpan.FromSeconds(60)'):
            self.assertIn(condition, current)
        ordered(MODEL, 'var sequence = _sequence', 'PrepareImportAsync(', 'if (!CurrentImport()) return Refuse()',
                'prepared.SuspendAsync()', 'await stopping;', 'using var pin = _config.PinCurrent()',
                'if (!CurrentImport()) return Refuse()', 'wait.ThrowIfCancellationRequested()', 'prepared.Commit(wait)')
        ordered(DISPATCH, 'case "revoke-mcp":', 'McpMode = "off"', 'Changed(',
                'McpMode = "read"', 'Changed(')

    def test_cancel_during_stop_and_failed_rollback_counterexamples(self):
        # Replay cancellation while a worker still owns the old model. A cancellable wait
        # would leave the late fault unobserved and free the importer and exit guard early.
        def released_before_stop(body):
            pause = between(body, 'var stopping = prepared.SuspendAsync()', 'prepared.Commit(')
            ordered(body, 'prepared?.Dispose()', 'if (_modelImport == approval.Id) _modelImport = null')
            if 'await stopping.WaitAsync(wait)' in pause:
                return True
            if 'await stopping;' not in pause:
                raise AssertionError('unknown shutdown wait')
            return False

        self.assertFalse(released_before_stop(MODEL))
        self.assertTrue(released_before_stop(MODEL.replace('await stopping;', 'await stopping.WaitAsync(wait);')))

        # If replacing the directory AND restoring it fail, previous is the sole recovery copy.
        def surviving_paths(package, published):
            dispose = between(package, 'public void Dispose()', 'internal static void ReplaceDirectory(')
            paths = {'temporary', 'previous', 'another-request'}
            choices = re.search(r'if \(_published\) DeleteTemporary\((\w+),.*?else DeleteTemporary\((\w+),',
                                dispose, re.S)
            paths.remove(choices[1 if published else 2])
            return paths

        self.assertEqual(surviving_paths(PACKAGE, False), {'previous', 'another-request'})
        self.assertNotIn('previous', surviving_paths(PACKAGE, True))
        broken = PACKAGE.replace('else DeleteTemporary(temporary,', 'else DeleteTemporary(previous,')
        self.assertNotIn('previous', surviving_paths(broken, False))

    def test_verification_cancellation_commit_and_failure_cleanup(self):
        prepare = between(PACKAGE, 'async Task<PreparedImport> PrepareImportAsync(', 'sealed class PreparedImport')
        ordered(prepare, 'Guid.NewGuid()', 'await Imports.WaitAsync(cancellationToken)', 'try',
                'await Task.Run(() => ExtractVerified(archivePath, temporary)',
                'cancellationToken.ThrowIfCancellationRequested()', 'return new PreparedImport(',
                'catch (Exception ex)', 'DeleteTemporary(temporary,', 'finally { Imports.Release(); }')
        for effect in ('ReplaceDirectory(', 'TaskLogModel.Suspend', 'Volatile.Write(', 'DeleteTemporary(previous,'):
            self.assertNotIn(effect, prepare)
        commit = between(PACKAGE, 'internal Manifest Commit(', 'public void Dispose()')
        ordered(commit, '_disposed || _attempted || _stopping?.IsCompletedSuccessfully != true',
                '_attempted = true', 'new FileStream(ImportLock', 'FileShare.None',
                'cancellationToken.ThrowIfCancellationRequested()', 'ReplaceDirectory(',
                'Volatile.Write(ref _installed,', '_published = true')
        self.assertEqual(commit.count('ReplaceDirectory('), 1)
        self.assertNotIn('await ', commit)
        ordered(PACKAGE, 'public void Dispose()', 'if (_disposed) return', '_disposed = true',
                'ResumeAfterImport()', 'if (_published) DeleteTemporary(previous,',
                'else DeleteTemporary(temporary,', 'finally { Imports.Release(); }',
                'internal static void ReplaceDirectory(', 'Directory.Move(target, previous)',
                'Directory.Move(temporary, target)', 'catch', 'Directory.Move(previous, target)')
        ordered(PACKAGE, 'Task<Manifest> ImportAsync(string archivePath)', 'using var prepared = await PrepareImportAsync(',
                'await prepared.SuspendAsync()', 'return prepared.Commit(CancellationToken.None)')


if __name__ == '__main__':
    unittest.main()
