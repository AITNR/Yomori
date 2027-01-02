"""Offline wiring tests. RunControlChecks exercises the linked C# implementation on CI."""

from pathlib import Path
import unittest

from _csharp_checks import method, read_csharp


ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / 'src'
RUST = ROOT / 'agent-rs/src'


class RunControlTests(unittest.TestCase):
    def test_only_active_projection_is_transient(self):
        host = read_csharp(SRC / 'Yomori.Host/HostState.cs')
        dispatch = method(host, 'DispatchAsync')
        route = 'case "pause-run": case "resume-run": return await PauseRunAsync(id, c, wait);'
        self.assertLess(dispatch.index('request.Epoch != Epoch'), dispatch.index(route))
        self.assertLess(dispatch.index('webReadOnly && !IsWebReadCommand'), dispatch.index(route))
        self.assertIn('case "prepare-shutdown": case "resume": case "shutdown":', dispatch)
        self.assertIn('activeRun, Runs.FirstOrDefault()', method(host, 'Project'))
        self.assertIn('ProjectActiveRun();', method(host, 'TickAsync'))
        control = read_csharp(SRC / 'Yomori.Host/HostState.RunControl.cs')
        for forbidden in ('Save(', 'Write(', 'Start(', 'Settle(', 'File.', 'Task.Run('):
            self.assertNotIn(forbidden, control)
        project = method(control, 'ProjectActiveRun')
        self.assertIn('lane with { State = "paused", CanResume = true }', project)
        self.assertIn('lane with { State = "stopping" }', project)
        self.assertIn('PauseState.Unconfirmed => lane with { State = "uncertain"', project)

    def test_target_and_stop_priority(self):
        control = method(read_csharp(SRC / 'Yomori.Host/HostState.RunControl.cs'), 'PauseRunAsync')
        for guard in ('c != new Command(c.Method, Target: c.Target, Channel: c.Channel)',
                      'run.Batch != c.Target', 'run.Batch != _owner.ActiveBatch',
                      'c.Channel != null && lane.Channel != c.Channel', 'lane.Finished != null'):
            self.assertLess(control.index(guard), control.index('_owner.SetPaused('))
        self.assertLess(control.index('_gate.Release()'), control.index('await receipts'))
        self.assertLess(control.index('await _gate.WaitAsync(CancellationToken.None)'), control.index('_active != op'))
        self.assertIn('ControlState(run.Batch, p.Lane) != desired', control)
        owner = read_csharp(SRC / 'Yomori.Application/RunOwner.cs')
        for check in ('session.Work.Claim == claim', 'session.Work.Command == command',
                      '(session.Work.Generation ?? session.BoundGeneration) == generation'):
            self.assertIn(check, owner)
        inspect = method(owner, 'Inspect')
        self.assertLess(inspect.index('stop.IsCancellationRequested'), inspect.index('_read()'))
        self.assertIn('session.Stop.Cancel()', method(owner, 'StopScript'))
        self.assertIn('session.Stop.Cancel()', method(owner, 'Stop'))

    def test_no_retry_and_no_write_as_receipt(self):
        owner = read_csharp(SRC / 'Yomori.Application/RunOwner.cs')
        send = method(owner, 'ConfirmAsync')
        self.assertEqual(send.count('_write!('), 1)
        self.assertLess(send.index('_write!('), send.index('while (true)'))
        self.assertIn('if (_read!() == request) return true;', send)
        self.assertIn('_expected != request', send)
        self.assertIn('_read() != _expected', method(owner, 'Inspect'))
        reserve = method(owner, 'TrySet')
        self.assertLess(reserve.index('_expected.Revision + 1'), reserve.index('ConfirmAsync(request, stop)'))
        local = method(read_csharp(SRC / 'Yomori.Infrastructure.Windows/LocalExecutor.cs'), 'BindPause')
        for guard in ('_server.SupportsPause', 'Readiness(generation) != "busy"',
                      '_server.ReadConditionalResult(generation, command)', 'ack is not { Ok: true }',
                      'ack.Id != command', 'status.SourceGeneration != generation', 'status.Id != command',
                      'Phase: "running", TerminalOutcome: ""', 'Paused: bool paused, PauseRevision: long revision',
                      'status.Total != total', 'status.Progress > count', '!_server.IsCurrentGeneration(generation)'):
            self.assertLess(local.index(guard), local.index('return new(revision, paused)'))
        self.assertEqual(local.count('_server.WritePause('), 1)
        self.assertNotIn('SendCommand', local)

    def test_transport_checks_generation_again_at_write_and_filters_late_status(self):
        server = read_csharp(SRC / 'Yomori.App/Services/AgentSessionServer.cs')
        send = method(server, 'WritePause')
        for guard in ('generation != session.Generation', 'ReadConditionalResult(generation, id)',
                      'status.SourceGeneration == generation', 'status.PauseRevision == revision - 1',
                      'previous != paused', 'stop, Current'):
            self.assertIn(guard, send)
        self.assertIn('if (IsRetired || current?.Invoke() == false)', server)
        route = server.split('case StatusFrame status:', 1)[1].split('session.LastStatus = status;', 1)[0]
        for guard in ('session.ConditionalId == status.Id', 'observed < confirmed',
                      'observed == confirmed && status.Paused != prior.Paused', 'prior.TerminalOutcome'):
            self.assertIn(guard, route)

    def test_optional_wire_fields_and_running_state_origin(self):
        proto = read_csharp(SRC / 'Yomori.App/Services/AgentProtocol.cs')
        self.assertEqual(proto.count('public long? PauseRevision'), 2)
        self.assertEqual(proto.count('if (f.PauseRevision.HasValue)'), 2)
        self.assertIn('public bool? Paused', proto)
        rust = (RUST / 'proto.rs').read_text('utf8')
        self.assertEqual(rust.count('rename = "pauseRevision", default, skip_serializing_if = "Option::is_none"'), 2)
        handler = (RUST / 'session.rs').read_text('utf8').split('Frame::SetPaused {', 1)[1].split('Frame::CaptureLogError', 1)[0]
        self.assertLess(handler.index('command_control(shared, &id)'), handler.index('flag.set_paused('))
        self.assertLess(handler.index('flag.set_paused('), handler.index('r.publish_pause(&id)'))
        runner = (RUST / 'runner.rs').read_text('utf8')
        self.assertIn('state.stopped || revision.is_some_and(|n| n != next)', runner)
        self.assertIn('self.stop.pause_status()', runner)
        self.assertIn('state.paused_at.is_some(), state.pause_revision', runner)

    def test_waits_revalidate_and_do_not_consume_paused_time(self):
        executor = read_csharp(SRC / 'Yomori.Infrastructure.Windows/LocalExecutor.cs')
        run = method(executor, 'ExecuteAsync')
        self.assertEqual(run.count('pause.WaitLocalAsync('), 2)
        self.assertLess(run.index('pause.WaitLocalAsync('), run.index('await resume(work, stop)'))
        self.assertLess(run.index('await admit(work, stop)'), run.index('endpoint.BindPause(work, pause)'))
        self.assertIn('pause.WaitLocalAsync(TimeSpan.FromMinutes(minutes)', method(executor, 'TimeoutAsync'))
        child = method(executor, 'ChildrenAsync')
        self.assertLess(child.index('pause.LeaveLocalAsync(stop)'), child.index('await ReplayAsync('))
        self.assertIn('pause.Elapsed - origin', child)
        self.assertIn('pause.Elapsed - origin', method(executor, 'MonitorAsync'))
        self.assertIn('waitMode == WaitModes.FireAndContinue) pause = null', method(executor, 'RunProcessAsync'))


if __name__ == '__main__':
    unittest.main()
