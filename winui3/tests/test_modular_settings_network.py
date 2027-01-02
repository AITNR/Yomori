"""Offline, non-credential-executing P11 network settings boundary checks."""
from pathlib import Path
import unittest

if __package__:
    from ._csharp_checks import method, read_csharp
else:
    from _csharp_checks import method, read_csharp

APP = Path(__file__).resolve().parents[1] / "src/Yomori.App"
PAGE = APP / "Views/SettingsPage.xaml.cs"
COMMANDS = APP / "Application/Configuration/SettingsNetworkCommands.cs"
VM = APP / "ViewModels/MainViewModel.SettingsNetwork.cs"
MODEL = APP / "ViewModels/HostPageModels.Settings.Network.cs"
HOST = APP.parent / "Yomori.Host/HostState.Settings.cs"
CONFIG = APP.parent / "Yomori.Infrastructure.Windows/WorkspaceConfiguration.Settings.cs"
HOST_PAGE = APP / "Views/SettingsPage.Host.cs"


class SettingsNetworkBoundaryChecks(unittest.TestCase):
    def test_explicit_proxy_edit_persists_address_before_credential_action(self):
        page = read_csharp(PAGE)
        for direct in ("UpdateProxySecretStore.", "GitHubTokenStore.", "GitHubTokenProbeRunner.", "VM.TrySaveUpdateProxyUrl(", "VM.TrySaveUpdateProxyMode("):
            self.assertNotIn(direct, page)
        address = method(read_csharp(VM), "ApplySettingsProxyAddress")
        steps = ["SettingsNetworkCommands.PrepareProxyAddress(typed, correlation)",
                 "if (changed && !TrySaveUpdateProxyUrl(plan.Stored, correlation))",
                 "return new(false, Config.UpdateProxyUrl", "plan.ApplyCredential(correlation)",
                 "return new(true, Config.UpdateProxyUrl"]
        self.assertEqual([address.index(x) for x in steps], sorted(address.index(x) for x in steps))
        self.assertNotIn("ApplyCredential(", address.split("return new(false,", 1)[0])
        page_edit = method(page, "OnUpdateProxyUrlLostFocus")
        self.assertIn("if (_syncing || _unloaded || !IsLoaded) return;", page_edit)
        self.assertIn("await VM.ApplySettingsProxyAddressAsync(typed, ConfirmAsync)", page_edit)
        self.assertIn('await VM.ChangeCredentialAsync("proxy", typed, ConfirmAsync)', page_edit)
        self.assertIn("_proxyBasis != VM.SettingsGeneration", page_edit)
        self.assertIn("if (!CurrentEdit()) return;", page_edit)
        self.assertIn("IsCurrentLoad(generation) && edit == _proxyEdit", page_edit)
        self.assertIn('SettingsPageModel.ChangeCredentialAsync("proxy"', read_csharp(MODEL))
        host = method(read_csharp(HOST), "SettingsRequestAsync")
        self.assertLess(host.index("approval.Peer != peer"), host.index("_config.SaveProxyAddress(address, correlation, approval.Proxy)"))
        self.assertIn("PublishProxy(address, correlation, approval)", read_csharp(CONFIG))
        proxy = read_csharp(CONFIG.with_name("WorkspaceConfiguration.Proxy.cs"))
        change = method(proxy, "PublishProxy")
        steps = ['HoldProxyLock()', 'ReadProxyProof(approval.Key, approval.Ticket)', 'ProxyEdit(original, stored)',
                 'journal.Publish(ProxyMarker)', 'ProxySettingsJournal.Read(marker, _id)',
                 'new ProxyFileReplacement(stage, config)', 'var staged = replacement.Source', 'var before = replacement.Target',
                 'VerifyProxyObservation(approval, before)', 'ProxySettingsJournal.Rename(staged, config, replacePinnedConfig: true)',
                 'replacement.Commit()', 'PinProxyFile(config)', 'Reload();', 'Version != published.Digest',
                 'if (desired.Length',
                 'RdpCredentialStore.WriteStampedSecret(', 'ResolveProxy(approval.Ticket, null, reload: true)']
        self.assertEqual([change.index(x) for x in steps], sorted(change.index(x) for x in steps))
        self.assertLess(change.index('Version != published.Digest'), change.rindex('!PriorMatches(saved)'))
        self.assertLess(change.rindex('!PriorMatches(saved)'), change.index('RdpCredentialStore.WriteStampedSecret('))
        self.assertLess(change.rindex('!PriorMatches(saved)'), change.index('RdpCredentialStore.DeleteSecret('))
        probe = proxy.split('ReadProxyProof(byte[] key, Guid ticket)', 1)[1].split('public ProxyApproval PrepareProxyEdit', 1)[0]
        self.assertIn('status != CredentialReadStatus.Found', probe)
        self.assertIn('throw new IOException()', probe)
        recovery = read_csharp(CONFIG.with_name("WorkspaceConfiguration.ProxyRecovery.cs"))
        resolve = method(recovery, 'ResolveProxy')
        steps = ['ProxyEvidence(journal, pin, cleared)', 'result == "conflict"', 'result == "rollback"',
                 'OriginalProxyBytes(journal, published)', 'StageProxy(stage, original.Bytes!)',
                 'new ProxyFileReplacement(stage, path)', 'var staged = replacement.Source', 'var pin = replacement.Target',
                 'Evidence.Capture(pin)', 'published.IsCurrent()', 'PriorMatches(journal)',
                 'ProxySettingsJournal.Rename(staged, path, replacePinnedConfig: true)', 'replacement.Commit()',
                 'Workspace.ProxyFileId(verified) != restoredId', 'ProxyEvidence(journal, verified, cleared)',
                 'ProxySettingsJournal.Complete(marker)']
        self.assertEqual([resolve.index(x) for x in steps], sorted(resolve.index(x) for x in steps))
        for mutation in ('WriteStampedSecret(', 'DeleteSecret(', 'UpdateProxySecretStore.Save(', 'UpdateProxySecretStore.Clear('):
            self.assertNotIn(mutation, recovery)
        self.assertNotIn('ProxyEdit(original, password)', change)
        self.assertIn("UpdateProxyUrlBox.Text = result.ActualUrl", page_edit)
        self.assertIn("!result.Saved || result.CredentialConfirmed == false", page_edit)
        self.assertIn("result.ActualMode", method(page, "OnUpdateProxyModeChanged"))

    def test_proxy_credential_failure_or_unknown_is_not_a_confirmed_success(self):
        source = read_csharp(COMMANDS)
        parse = method(source, "PrepareProxyAddress")
        self.assertIn("address.StoredText", parse)
        self.assertNotIn("UpdateProxySecretStore.", parse)
        start = source.index("ApplyCredential(string correlation)")
        finish = source.index("internal static ProxyAddressPlan PrepareProxyAddress", start)
        apply = source[start:finish]
        for item in ("UpdateProxySecretStore.ReadPresence(correlation)", "CredentialReadStatus.Failed",
                     "旧代理密码状态未确认", "UpdateProxySecretStore.Clear(correlation)",
                     "UpdateProxySecretStore.Save(address.User, address.Password, correlation)", "旧凭据状态未确认"):
            self.assertIn(item, apply)
        self.assertIn("true, false)", apply)
        backing = read_csharp(APP / "Services/UpdateProxySecretStore.cs")
        presence = method(backing, "ReadPresence")
        self.assertIn("RdpCredentialStore.ReadSecretWithStatus(Target, correlation)", presence)
        self.assertNotIn("return secret", presence)

    def test_token_verification_uses_opaque_same_save_snapshot_and_invalid_only_removal(self):
        ui = read_csharp(HOST_PAGE)
        self.assertIn('OnSaveGitHubToken(object sender, RoutedEventArgs e) => await ChangeTokenAsync(true)', ui)
        self.assertIn('OnClearGitHubToken(object sender, RoutedEventArgs e) => await ChangeTokenAsync(false)', ui)
        page = method(ui, "ChangeTokenAsync")
        self.assertIn('if (_unloaded || !IsLoaded) return;', page)
        self.assertLess(page.index('GitHubTokenBox.Password = ""'), page.index('await VM.ChangeGitHubTokenAsync(value,'))
        self.assertNotIn("SavedToken", page)
        self.assertNotIn('GitHubTokenProbeRunner.', ui)
        self.assertIn('ConfirmSettingsRequestAsync(now, "github", value, confirm)', read_csharp(MODEL))
        host = method(read_csharp(HOST), 'SettingsRequestAsync')
        steps = ['approval.Peer != peer', 'store.Save(value!, correlation).Saved is not { } snapshot',
                 'saved = snapshot', 'client = _config.SettingsProbeClient()', '_gate.Release()',
                 'GitHubTokenProbeRunner.ProbeAsync(client, saved, correlation, timeout.Token)',
                 'finally { await _gate.WaitAsync(CancellationToken.None); }', 'if (state != GitHubTokenProbe.Invalid)',
                 'state == GitHubTokenProbe.Valid ? "verified" : "unverified"', 'store.RemoveRejected(saved, correlation)']
        self.assertEqual([host.index(x) for x in steps], sorted(host.index(x) for x in steps))
        self.assertIn('GitHubTokenStore.RejectedTokenRemoval.Superseded', host)
        self.assertIn('allowAutoRedirect: false', read_csharp(CONFIG))
        removal = method(read_csharp(APP / 'Services/GitHubTokenStore.cs'), 'RemoveRejected')
        for check in ['rejected.Revision != _revision', 'string.Equals(current, rejected.Value', 'CredentialReadStatus.Failed']:
            self.assertLess(removal.index(check), removal.index('Delete(correlation)'))
        source = read_csharp(COMMANDS)
        begin = source[source.index("BeginGitHubTokenSave(string typed") : source.index("internal static bool ClearGitHubToken")]
        self.assertIn("store.Save(typed, correlation)", begin)
        self.assertIn("new GitHubVerification(store, saved, correlation)", begin)
        verify = source[source.index("VerifyAsync(UpdateNetworkSettings network)") : source.index("BeginGitHubTokenSave(string typed")]
        steps = ["GitHubTokenProbeRunner.ProbeAsync(UpdateService.NetworkClient(network), _saved, _correlation)",
                 "if (state != GitHubTokenProbe.Invalid)", "return new(state == GitHubTokenProbe.Valid", "_store.RemoveRejected(_saved, _correlation)"]
        self.assertEqual([verify.index(x) for x in steps], sorted(verify.index(x) for x in steps))
        self.assertIn("GitHubVerificationStatus.RejectedSuperseded", verify)
        self.assertIn('IsCurrentLoad(generation) && sequence == _tokenActionSeq', page.split('finally')[-1])

    def test_update_and_token_async_completions_cannot_reset_a_reloaded_page(self):
        ui = read_csharp(HOST_PAGE)
        update = method(ui, 'OnCheckUpdate')
        for name in ('ChangeTokenAsync', 'OnCheckUpdate'):
            body = method(ui, name)
            self.assertIn('var generation = _loadGeneration', body)
            self.assertIn('catch', body)
            self.assertIn('RunOnUi(queue', body.split('finally')[-1])
            self.assertIn('IsCurrentLoad(generation)', body.split('finally')[-1])
        self.assertLess(update.index('if (!IsCurrentLoad(generation)) return;'), update.index('SetUpdateBusy(false)'))
        self.assertIn('if (!accepted) ShowSettingsStatus', update)
        loaded = read_csharp(PAGE).split('Loaded += async', 1)[1].split('RenderHostUpdate();', 1)[0]
        for reset in ('_updating = false;', 'SetUpdateBusy(false);', 'GitHubTokenSaveButton.IsEnabled = GitHubTokenClearButton.IsEnabled = true;'):
            self.assertIn(reset, loaded)
