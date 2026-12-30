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
        self.assertIn("VM.ApplySettingsProxyAddress(typed, correlation)", page_edit)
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
        page = method(read_csharp(PAGE), "OnSaveGitHubToken")
        self.assertIn("SettingsNetworkCommands.BeginGitHubTokenSave(GitHubTokenBox.Password, correlation)", page)
        self.assertIn("await verification.VerifyAsync(network)", page)
        self.assertNotIn("SavedToken", page)
        self.assertIn("if (_unloaded || !IsLoaded) return;", method(read_csharp(PAGE), "OnClearGitHubToken"))
        source = read_csharp(COMMANDS)
        begin = source[source.index("BeginGitHubTokenSave(string typed") : source.index("internal static bool ClearGitHubToken")]
        self.assertIn("store.Save(typed, correlation)", begin)
        self.assertIn("new GitHubVerification(store, saved, correlation)", begin)
        verify = source[source.index("VerifyAsync(UpdateNetworkSettings network)") : source.index("BeginGitHubTokenSave(string typed")]
        steps = ["GitHubTokenProbeRunner.ProbeAsync(UpdateService.NetworkClient(network), _saved, _correlation)",
                 "if (state != GitHubTokenProbe.Invalid)", "return new(state == GitHubTokenProbe.Valid", "_store.RemoveRejected(_saved, _correlation)"]
        self.assertEqual([verify.index(x) for x in steps], sorted(verify.index(x) for x in steps))
        self.assertIn("GitHubVerificationStatus.RejectedSuperseded", verify)
        self.assertIn("action == _tokenActionSeq && IsCurrentLoad(generation)", page)
