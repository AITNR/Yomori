"""Offline boundary checks. No credentials, services, camera, input or network."""
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / 'src'

def source(name):
    return (ROOT / name).read_text(encoding='utf-8-sig')

class OriginalSky(unittest.TestCase):
    def test_page_contract(self):
        model = source('Yomori.App/ViewModels/HostPageModels.Sky.cs')
        self.assertIn('partial void RefreshSky()', model)
        self.assertIn('ISkydivePage.SaveSkyAsync', model)
        self.assertIn('SendForEpochAsync', model)
        self.assertIn('StartWorkspaceAsync(basis.Workspace', model)
        for name in ('Skydive', 'SkydiveSession'):
            page = source('Yomori.App/Views/SettingsPage.' + name + '.cs')
            for legacy in ('CodexSessions', 'MainViewModel', 'WorkspaceWindow', 'SaveSkydive(', 'CodexTargetFor('):
                self.assertNotIn(legacy, page)

    def test_editor_isolation(self):
        host = source('Yomori.Host/HostState.cs')
        self.assertIn('case "sky-profiles": return ReadSkyProfiles(id, c, peer)', host)
        self.assertIn('web != null || automatic || !ValidSkyProfileEdit(c, peer)', host)
        intent = host[host.index('var intent = c.Method == "arguments"'):]
        self.assertIn('"sky-profile"', intent[:intent.index('SHA256.HashData')])
        handler = source('Yomori.Host/HostState.SkyProfiles.cs')
        for check in ('SkyEditor(peer)', 'ui.MainModule?.FileName', 'c.Version == _config.Version',
                      '_config.PinCurrent()', 'c.Revision == _calendar.Revision', 'SkyProfilesChunk: body'):
            self.assertIn(check, handler)
        self.assertNotIn('Template', source('Yomori.Contracts/Protocol.cs').split('record SkyPreferences(')[1].split(');')[0])

    def test_review_then_control(self):
        live = source('Yomori.App/ViewModels/HostPageModels.SkyLive.cs')
        self.assertLess(live.index('PrepareLiveAsync'), live.index('var choice = await ConfirmAsync'))
        self.assertLess(live.index('var selected = await ApproveLiveControlAsync'), live.index('tile.OpenLiveAsync'))
        self.assertLess(live.index('tile.OpenLiveAsync'), live.index('tile.BindLiveControl'))
        for check in ('next != original', 'next.Operation != original.Operation', 'mode == WorkspaceLiveMode.Relative && !external && !desktop',
                      'string.Equals(local.ProcessExe, view.Program', 'external ? null : device?.Id', 'tile.RevokeLiveAsync(window, ticket, binding)'):
            self.assertIn(check, live)
        view = source('Yomori.App/ViewModels/HostPageModels.SkyViewer.cs')
        for check in ('tile.Epoch == basis.Epoch', 'tile.LiveBinding == binding', 'WindowActivationState.Deactivated', 'overlay.Unloaded += Detached'):
            self.assertIn(check, view)
        review = source('Yomori.App/ViewModels/HostPageModels.SkyReview.cs')
        self.assertLess(review.index('decision != ContentDialogResult.Primary'), review.index('tile.ReviewSkyAsync'))
        self.assertIn('SkyStop.WaitAsync', review)

    def test_local_original_page_and_focus(self):
        page = source('Yomori.App/Views/SettingsPage.SkyLocal.cs')
        editor = source('Yomori.App/Views/SettingsPage.Skydive.cs')
        for token in ('WireLocalSky();', 'SkyReload.Click', 'SkyOpenSurface.Click', 'EndLocalSky();'):
            self.assertIn(token, editor)
        for token in ('SkyRefresh.Click', 'SkyPreview.Click', 'SkyTestStart.Click', 'SkyUseExe.Click',
                      'SkyLocalDisplay.Attach(key, owner', 'SkyLocalDisplay.Detach()', 'SkyPage.SkyBasis == round.Basis',
                      'tile.LiveBinding == round.List.Binding', 'WindowActivationState.Deactivated) EndLocalSky()',
                      'round.Choice?.Row.Expires', 'SkyImage.Source = image', 'Scope = "cancel"'):
            self.assertIn(token, page)
        for forbidden in ('CodexSessionCoordinator', 'StartWorkspaceAsync', 'SkydiveLive', 'SkydiveMicrophone', 'HttpClient'):
            self.assertNotIn(forbidden, page)
        test = page.split('private async Task TestLocalSkyAsync()', 1)[1]
        self.assertLess(test.index('!SkyTestEnabled.IsOn'), test.index('await dialog.ShowAsync()'))
        self.assertLess(test.index('ContentDialogResult.Primary'), test.index('SkyPage.LocalSkyAsync('))
        self.assertLess(test.index('round.Ticket = Guid.Empty'), test.index('SkyPage.LocalSkyAsync('))
        self.assertLess(test.index('await ShowLocalFrameAsync'), test.index('round.Ticket = result.Ticket'))

    def test_local_boundaries_and_receipts(self):
        host = source('Yomori.Host/HostState.SkyLocal.cs')
        for token in ('SkyEditor(peer)', 'SkyLocalRequest.Valid(c)', 'SkyLocalRequest.SameViewer', 'ManualInput.Focused',
                      'InputSurfaceReady(session, c.Lease, c.Binding)', 'gpu.OwnsGeneration(round.Generation)',
                      'round.Agent.InspectionGeneration', '_config.AgentReadiness', '_config.PinCurrent()',
                      '!AllowInput || !_config.SkyPreferences.Control', 'WebInputFrozen', '_skyReview != null',
                      'round.Ticket = Guid.Empty', 'if (uncertain) Block()', 'round.Active?.Cancel()'):
            self.assertIn(token, host)
        self.assertLess(host.index('Save(pending)'), host.index('round.Agent.LocalStepAsync'))
        self.assertNotIn('Reference:', host)
        agent = source('Yomori.Infrastructure.Windows/WorkspaceAgent.SkyLocal.cs')
        for token in ('Op = "fullscreen_inspect"', 'Key = selection.Reference', 'Button = "observe"',
                      'FrameReplyValidation.CheckCapture', 'FrameReplyValidation.CheckAge', 'Op = "sky_window_check_v1"',
                      'receipt.State.Pattern != null', 'r.SameTarget(previous)', 'r.Complete(expected', 'Painted(png, expected)',
                      'selection.Pending = true', 'delivery != "queued"', 'await Verify(move ? index : index + 1'):
            self.assertIn(token, agent)
        self.assertEqual(agent.count('session.DispatchProbe('), 1)
        self.assertNotIn('window_input', agent)
        self.assertNotIn('sky-monitor', agent)
        rust = (ROOT.parent / 'agent-rs/src/sky_probe.rs').read_text(encoding='utf-8-sig')
        for token in ('verified_executable(w.pid)', 'YOMORI_SKY_TARGET_SHA256', 'valid_frame(g.sky_frame', 'target.verify_mode(false)'):
            self.assertIn(token, rust)
        worker = source('Yomori.Infrastructure.Windows/EmbeddedDesktop.cs')
        for token in ('_client.BeginProbe', '_client.SubmitProbe', 'SkyWire.Enqueue', '_client.EndProbe'):
            self.assertIn(token, worker)

if __name__ == '__main__':
    unittest.main()
