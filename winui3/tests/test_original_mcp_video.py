"""Offline MCP window video checks. Synthetic identities only, no services or images."""
from dataclasses import dataclass, replace
from pathlib import Path
import unittest


SRC = Path(__file__).resolve().parents[1] / 'src'


def read(path):
    return (SRC / path).read_text(encoding='utf-8-sig')


def ordered(case, text, *parts):
    pos = 0
    for part in parts:
        start = text.find(part, pos)
        case.assertGreaterEqual(start, 0, part)
        pos = start + len(part)


class WindowVideoSource(unittest.TestCase):
    def test_missing_is_off_and_only_paired_ui_can_write_preferences(self):
        config = read('Yomori.App/Models/AppConfig.cs')
        self.assertIn('private bool _mcpWindowVideoEnabled;', config)
        self.assertIn('private int _mcpWindowVideoFps = 30;', config)
        self.assertIn('ref _mcpWindowVideoFps, Math.Clamp(value, 1, 60)', config)
        page = read('Yomori.App/Views/SettingsPage.xaml.cs')
        self.assertIn('WindowVideoSwitch.IsEnabled = !snapshot.Locked;', page)
        self.assertIn('WindowVideoFpsBox.IsEnabled = !snapshot.Locked && snapshot.WindowVideoEnabled;', page)
        model = read('Yomori.App/ViewModels/HostPageModels.Settings.Network.cs')
        ordered(self, model, 'TryApplyMcpWindowVideoAsync(', 'SavePreferenceAsync("mcp_window_video_enabled", enabled: enabled)',
                'Preferences?.WindowVideo == enabled', 'TryApplyMcpWindowVideoFpsAsync(', 'fps is >= 1 and <= 60',
                'SavePreferenceAsync("video-fps"', 'Preferences?.WindowVideoFps == fps')
        host = read('Yomori.Host/HostState.cs')
        ordered(self, host, 'bool videoEdit =', '"mcp_window_video_enabled" or "video-fps"',
                'automatic || web != null || !ValidMcpVideoEdit(c, peer)', 'c.Version != _config.Version',
                'c.Revision != revision', 'case "profile":', 'if (videoEdit && _skyReview?.Tool == "workspace_video")',
                'EndSkyReview("revoked")', '_config.Edit(')
        guard = read('Yomori.Host/HostState.McpVideo.cs')
        self.assertIn('WindowVideo: true, WindowVideoFps: >= 1 and <= 60', guard)
        self.assertIn('IsTaskEditorPeer(peer)', guard)
        self.assertNotIn('Web', guard)

    def test_existing_client_and_target_proofs_are_required(self):
        endpoint = read('Yomori.Host/WorkspaceMcp.cs')
        ordered(self, endpoint, 'LocalMcpAccess.Accept(', '!_access.Authorized(', 'X-Yomori-Skydive-Client',
                'args = ScopedArgs(route, args)', 'SkyTargetsAsync(sky,')
        sky = read('Yomori.Host/HostState.Sky.cs')
        ordered(self, sky, 'if (caller == Guid.Empty || !SkyConfigured', 'route == "yomori_frames"',
                'route = "workspace_video"', 'count != 3', '"client_pid"', 'await _gate.WaitAsync(ct)',
                'ExpireSkyReview()', 'prior.Tool != route', '!VideoAvailable()', 'video = ReadMcpVideoPreference()',
                'if (video == null) return Denied()', 'CheckVideoReader(readerPid)', 'Video = video',
                'original.Caller != caller || original.Code != code', 'await VideoStatusAsync(original, ct)')
        ordered(self, sky, 'session.Target.Mode != "direct_gpu"', '!InputSurfaceReady(session, c.Lease, c.Binding)',
                'InspectForegroundAsync(', 'ReferenceEquals(pending, _skyReview)', '!IsTaskEditorPeer(peer)',
                'ActiveAdapter != adapter', 'string.IsNullOrWhiteSpace(reference)', '"Yomori.SessionDesktop"',
                'Reference = reference', 'LiveAdapter = pending.Tool == "workspace_video" ? adapter : 0')
        ordered(self, read('Yomori.Host/HostState.cs'), 'case "sky-review":', 'ExpireSkyReview()',
                'review.Peer != peer', 'confirm-video-{review.ReaderPid}', 'c.Target != review.Code.ToString("N")',
                'viewer.Binding != c.Binding', 'Approved = true')
        ordered(self, read('Yomori.App/Services/LocalFramePipe.cs'), 'peer.SessionId != self.SessionId',
                'identity.User', 'pid != _pid', 'VerifyPeer(_pid, DiagnosticId) != _started',
                'FixedTimeEquals(proof, _key)', 'publish-slot-names')

    def test_fps_reaches_existing_publisher_and_each_frame_checks_the_same_window(self):
        run = read('Yomori.App/Services/WindowVideoRun.cs')
        ordered(self, run, 'new WindowVideoControlBlock(', 'source, fps()', 'control.Check(fps())',
                'internal void Publish(', 'Check();', 'publish();')
        block = read('Yomori.App/Services/WindowVideoControlBlock.cs')
        self.assertIn('Write(VideoLayout.Fps, fps)', block)
        self.assertIn('const int Fps = 7,', read('Yomori.App/Services/WindowVideoLayout.cs'))
        rust = read('../agent-rs/src/window_publisher.rs')
        ordered(self, rust, 'while live()', 'let fps = h[7].load(Acquire)', '!(1..=60).contains(&fps)',
                'Duration::from_nanos(1_000_000_000 / fps as u64)')
        origin = read('Yomori.Infrastructure.Windows/WorkspaceAgent.LiveWindow.cs')
        ordered(self, origin, 'origin.Current() && authorized()', '!WindowAcknowledged(call, reply) || !Valid()',
                'RetireWindow(origin)', '!WindowActivation.Token(reference)', 'Text = reference',
                'actual != generation', 'info.Width != target.Width || info.Height != target.Height')

    def test_no_unreviewed_or_late_open_and_no_shared_desktop_fallback(self):
        pipe = read('Yomori.Host/HostState.VideoPipe.cs')
        ordered(self, pipe, 'if (!review.Approved) return', '_videoPipe.Status(stream)',
                'review.Desktop ? !review.LocalLive', 'string.IsNullOrWhiteSpace(review.Reference)',
                'var adapter = review.LiveAdapter', 'review.LocalLive ? 30 : review.Video?.Fps ?? 0',
                'ReferenceEquals(Volatile.Read(ref _skyReview), review)', 'review.Started < review.Lifetime',
                'review.Video?.Version == _config.Version', 'McpMode != "off" && SkyConfigured',
                'Phase: "stream", Sequence: > 0, Error: null', 'gpu.ActiveAdapter == adapter',
                'gpu.View.Binding == viewer.Binding', 'ManualInput.Focused(', '_gate.Release()',
                'remaining > 0 && Current()', 'agent.OpenVideoAsync(', 'Current, remaining, fps, ct',
                'await _gate.WaitAsync()', 'ExpireSkyReview()', '!ct.IsCancellationRequested && Current()',
                'return (opened.Status(stream), false)', 'opened.Stop()')
        agent = read('Yomori.Infrastructure.Windows/WorkspaceAgent.VideoPipe.cs')
        ordered(self, agent, 'fps is < 1 or > 60', '!authorized()', 'ReserveWindowAsync(',
                'VideoCounters(() => fps)', 'WindowVideoRun(', '() => fps, () => !Valid()', 'video.NextAsync(',
                'await CheckWindowAsync(', 'Valid() && pair.Copy(', 'CheckVideoReader(pid) != started', 'new LocalFramePipe(')
        self.assertNotIn('OpenDesktop', agent)

    def test_invalidation_precedes_drain_and_late_result_cannot_be_reused(self):
        host = read('Yomori.Host/HostState.cs')
        ordered(self, host, 'case "revoke-mcp":', 'c.Target == "all" && _skyReview?.LocalLive != true',
                'EndSkyReview("revoked")', 'else if (McpMode == "write")', 'if (_skyReview?.Tool == "workspace_video")',
                'EndSkyReview("revoked")', 'McpMode = "read"', 'McpExpired)', 'EndSkyReview("expired")')
        sky = read('Yomori.Host/HostState.Sky.cs')
        ordered(self, sky, 'Volatile.Write(ref _skyReview, null)', 'StopVideoPipe()', '_skyReceipts.Add(',
                'review.Tool == "workspace_video" && !McpVideoCurrent(review)', 'EndSkyReview("revoked")')
        self.assertIn('LocalLive && Approved ? 300000 : 30000', sky)
        guard = read('Yomori.Host/HostState.McpVideo.cs')
        ordered(self, guard, 'review.Video != ReadMcpVideoPreference()', '!SkyAvailable', 'review.LiveAdapter == 0',
                '_config.CheckCurrent()', 'CheckVideoReader(review.ReaderPid) == review.ReaderStarted', 'catch (Exception) { return false; }')
        pipe = read('Yomori.Host/HostState.VideoPipe.cs')
        ordered(self, pipe, '_videoDrain.IsCompletedSuccessfully', 'pipe?.Stop()', 'pipe?.Completion ?? _videoOpening?.Task',
                '"closing"', '"release_unknown"')


@dataclass(frozen=True)
class Evidence:
    authenticated: bool = True
    external: bool = True
    reader: tuple = (1, 2, 3, 4)  # process, creation, account, session
    caller: int = 1
    viewer: tuple = (1, 2, 3)  # instance, lease, binding
    window: tuple = (1, 2, 3, 4)  # generation, adapter, reference, dimensions
    focused: bool = True
    picture: bool = True
    version: int = 1


class SimulatedPipe:
    """Reference model for request, explicit consent, asynchronous open and drain."""
    def __init__(self, prefs):
        self.enabled = prefs.get('mcp_window_video_enabled') is True
        self.fps = prefs.get('mcp_window_video_fps', 30)
        self.pending = self.approved = self.active = None
        self.drained = True
        self.sent = 0

    def request(self, evidence):
        if (not self.enabled or not self.drained or self.pending or not evidence.authenticated or
                not evidence.external or not evidence.caller or not all(evidence.reader)):
            return None
        self.pending = (object(), evidence, self.fps)
        return self.pending

    def approve(self, ticket, target):
        if ticket and ticket is self.pending and ticket[1] == target and target.picture and target.focused:
            self.approved = ticket

    def begin_open(self, ticket, caller):
        if self.drained and ticket and ticket is self.approved and ticket[1].caller == caller:
            self.drained = False

    def complete_open(self, ticket, evidence, elapsed):
        if not self.drained and ticket and ticket is self.approved and ticket[1] == evidence and 0 <= elapsed < 30000:
            self.active = ticket

    def edit(self, enabled, fps):
        self.revoke()
        self.enabled, self.fps = enabled, fps

    def publish(self, ticket, evidence, elapsed):
        if ticket and ticket is self.active:
            if ticket[1] != evidence or not 0 <= elapsed < 30000:
                self.revoke()
            else:
                self.sent += 1

    def revoke(self):
        self.pending = self.approved = self.active = None


class WindowVideoSimulation(unittest.TestCase):
    original = Evidence()

    def test_missing_disabled_or_unauthenticated_even_with_web_grant(self):
        for prefs in ({}, {'mcp_window_video_fps': 60}, {'mcp_window_video_enabled': False}, {'web': True}):
            self.assertIsNone(SimulatedPipe(prefs).request(self.original))
        for change in (dict(authenticated=False), dict(external=False), dict(caller=0), dict(reader=(1, 0, 3, 4))):
            pipe = SimulatedPipe({'mcp_window_video_enabled': True, 'web': True})
            self.assertIsNone(pipe.request(replace(self.original, **change)))

    def test_no_approval_no_matching_picture_or_other_client(self):
        for change in (dict(picture=False), dict(focused=False), dict(window=()), dict(caller=2), dict(viewer=())):
            pipe = SimulatedPipe({'mcp_window_video_enabled': True})
            ticket = pipe.request(self.original)
            pipe.begin_open(ticket, self.original.caller)
            pipe.complete_open(ticket, self.original, 1)
            self.assertIsNone(pipe.active)
            pipe.approve(ticket, replace(self.original, **change))
            pipe.begin_open(ticket, self.original.caller)
            pipe.complete_open(ticket, self.original, 2)
            self.assertIsNone(pipe.active)

    def test_only_original_client_can_claim_and_fps_change_requires_new_consent(self):
        pipe = SimulatedPipe({'mcp_window_video_enabled': True})
        ticket = pipe.request(self.original)
        pipe.approve(ticket, self.original)
        pipe.begin_open(ticket, 2)
        self.assertTrue(pipe.drained)
        pipe.begin_open(ticket, 1)
        pipe.complete_open(ticket, self.original, 10)
        self.assertEqual(pipe.active[2], 30)
        pipe.edit(True, 1)
        pipe.publish(ticket, self.original, 11)
        self.assertEqual(pipe.sent, 0)
        self.assertIsNone(pipe.request(self.original))
        pipe.drained = True
        replacement = pipe.request(self.original)
        self.assertEqual(replacement[2], 1)
        pipe.begin_open(replacement, 1)
        self.assertTrue(pipe.drained)

    def test_revoke_during_open_and_reenable_do_not_reanimate_old_consent(self):
        pipe = SimulatedPipe({'mcp_window_video_enabled': True, 'mcp_window_video_fps': 17})
        old = pipe.request(self.original)
        pipe.approve(old, self.original)
        pipe.begin_open(old, 1)
        pipe.edit(False, 17)
        pipe.edit(True, 17)
        self.assertIsNone(pipe.request(self.original))
        pipe.complete_open(old, self.original, 9)
        self.assertIsNone(pipe.active)
        pipe.drained = True
        fresh = pipe.request(self.original)
        pipe.approve(fresh, self.original)
        pipe.begin_open(fresh, 1)
        pipe.complete_open(old, self.original, 11)
        self.assertIsNone(pipe.active)
        pipe.complete_open(fresh, self.original, 12)
        self.assertEqual(pipe.active[2], 17)
        pipe.edit(False, 17)
        pipe.publish(fresh, self.original, 13)
        self.assertEqual(pipe.sent, 0)

    def test_active_stream_stops_on_first_mismatch_or_deadline(self):
        for change in (dict(authenticated=False), dict(external=False), dict(version=2), dict(caller=2),
                       dict(reader=(1, 9, 3, 4)), dict(viewer=(1, 2, 8)), dict(window=(1, 2, 8, 4)),
                       dict(focused=False), dict(picture=False), {}):
            with self.subTest(change=change):
                pipe = SimulatedPipe({'mcp_window_video_enabled': True})
                ticket = pipe.request(self.original)
                pipe.approve(ticket, self.original)
                pipe.begin_open(ticket, 1)
                pipe.complete_open(ticket, self.original, 100)
                pipe.publish(ticket, self.original, 500)
                pipe.publish(ticket, replace(self.original, **change), 600 if change else 30000)
                pipe.publish(ticket, self.original, 700)
                self.assertEqual(pipe.sent, 1)
                self.assertIsNone(pipe.active)


if __name__ == '__main__':
    unittest.main()
