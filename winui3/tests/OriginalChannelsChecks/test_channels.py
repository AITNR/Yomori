"""Offline source contracts for the original Channels page. Never opens the Host or a workspace."""
import json
from pathlib import Path
import re
import unittest
from xml.etree import ElementTree


SRC = Path(__file__).resolve().parents[2] / "src"


def source(path):
    return (SRC / path).read_text(encoding="utf-8-sig")


def between(text, first, last):
    start = text.index(first)
    return text[start:text.index(last, start + len(first))]


def ordered(case, text, *tokens):
    start = 0
    for token in tokens:
        index = text.find(token, start)
        case.assertGreaterEqual(index, 0, token)
        start = index + len(token)


MODELS = "Yomori.App/ViewModels/"
VM = source(MODELS + "HostPageModels.Channels.cs")
COMMANDS = source(MODELS + "HostPageModels.Channels.Commands.cs")
PAGE = source("Yomori.App/Views/ChannelsPage.xaml.cs")
HOST = source("Yomori.Host/HostState.Channels.cs")
DISPATCH = source("Yomori.Host/HostState.cs")
CONFIG = source("Yomori.Infrastructure.Windows/WorkspaceConfiguration.Channels.cs")
SESSION = source(MODELS + "HostSession.Commands.cs")
PROTOCOL = source("Yomori.Contracts/Protocol.cs")
SAVE = between(COMMANDS, "private async Task ChannelSaveCoreAsync", "Task IChannelsPage.RemoveChannelAsync")
INSPECT = between(COMMANDS, "private async Task ChannelInspectAgentAsync", "private async Task ChannelUninstallAsync")


class OriginalChannels(unittest.TestCase):
    def test_real_xaml_event_signatures_and_bindings(self):
        root = ElementTree.parse(SRC / "Yomori.App/Views/ChannelsPage.xaml").getroot()
        contract = between(source(MODELS + "PageContracts.cs"), "internal interface IChannelSelection", "internal interface ILegacyChannelsPage")
        model = source("Yomori.App/Models/RdpChannel.cs")
        events = {"Click": "RoutedEventArgs", "LostFocus": "RoutedEventArgs",
                  "Toggled": "RoutedEventArgs", "SelectionChanged": "SelectionChangedEventArgs"}
        handlers, bindings = set(), set()
        for element in root.iter():
            for key, value in element.attrib.items():
                if key in events:
                    handlers.add(value)
                    signature = rf"\bvoid\s+{value}\(object sender, {events[key]} e\)"
                    self.assertEqual(len(re.findall(signature, PAGE)), 1, value)
                match = re.match(r"\{x:Bind ([\w.]+)", value)
                if not match:
                    continue
                parts = match[1].split(".")
                if parts[0] == "VM":
                    name = parts[1]
                    bindings.add(name)
                    self.assertTrue(re.search(rf"\b{name}\b", contract), name)
                    self.assertTrue(re.search(rf"IChannel(?:sPage|Selection)\.{name}\b", VM + COMMANDS), name)
                    parts = parts[2:]
                for prop in parts:
                    self.assertTrue(re.search(rf"public\s+\w+\s+{prop}\b", model), prop)
        self.assertTrue({"OnControlLockChanged", "OnSaveChannelEdits", "OnRefreshLocalUsers", "OnConnectChannel"} <= handlers)
        self.assertTrue({"ChannelDirty", "ChannelStatus", "SelectedChannel", "Channels"} <= bindings)
        for member in re.findall(r"\b(\w+)\s*\(", contract):
            self.assertIn("." + member + "(", VM + COMMANDS)
        self.assertIn("ChannelForm.IsEnabled = VM.HasSelectedChannel", PAGE)
        self.assertNotIn("MainViewModel", PAGE)

    def test_draft_basis_and_editor_invalidation(self):
        ordered(self, VM, "_channelShown is not", "_channelDrafts.TryAdd(row, view)",
                "_channelShown = view", "if (_channelDrafts.ContainsKey(row)) continue;", "row.Name = p.Name")
        same = between(VM, "private bool ChannelSame(", "private Snapshot ChannelBasis")
        for part in ("!_detached", "_session.Connected", "basis.Position.Epoch", "basis.Revision", "basis.Profile?.Version"):
            self.assertIn(part, same)
        self.assertIn('_session.SetDraft("channels.editor", _channelDrafts.Count != 0)', VM)
        ordered(self, SAVE, "!ChannelSame(basis)", "ReferenceEquals(row, _channelSelected)", 'new("channel-target"')
        self.assertNotIn("SaveChannelAsync", between(PAGE, "CommitAndFlushBeforeLeaving()", "private void OnUnloaded"))

    def test_detail_readback_version_and_independent_flags(self):
        ordered(self, VM, "_channelDetailKey != (view.Position.Epoch, profile.Version)", "_channelDetails.Clear()",
                "row.InputLocked = detail.InputLocked", "row.AllInputLocked = detail.AllInputLocked",
                "row.BridgePath = detail.Bridge", "_ = ChannelDetailsAsync(view)")
        self.assertNotIn("row.InputLocked = p.InputLocked", VM)
        ordered(self, VM, "var key = (view.Position.Epoch, view.Profile!.Version, view.Revision)",
                "_channelReadKey != key", 'QueryAsync(new("channels-inspect"', "reply.Position.Epoch == view.Position.Epoch",
                "ChannelApplyDetails(view, details)")
        ordered(self, COMMANDS, 'Method = "channel-apply"', 'action.Kind is "input-lock"',
                "ChannelSameTarget(", "await ChannelDetailsAsync(refreshed)", "ChannelSame(refreshed)")
        self.assertNotIn("ChannelApplyDetails(refreshed, details)", COMMANDS)
        self.assertIn('action.Kind == "input-lock" ? "input_locked" : "all_input_locked"', CONFIG)

    def test_target_then_resolution_and_partial_save(self):
        ordered(self, SAVE, 'new("channel-target"', 'reply.ObjectId', 'saved.Position != reply.Position',
                'saved.Revision != view.Revision', 'Enabled: false', 'target.Host != host', 'target.Account != account',
                'target.AgentPort != prior.AgentPort', 'if (changeSize)', 'row.Id = id', '_channelDrafts[row] = saved',
                'ChannelSendAsync(saved, new("configure-channel"', 'Channel: id, Version: next.Version',
                'catch (Exception error)', 'throw new ChannelProblem', 'current.Width != width',
                'current.Height != height', '_channelDrafts.Remove(row)')
        self.assertEqual(SAVE.count('new("channel-target"'), 1)
        self.assertIn('i.Key != "auto"', VM)
        self.assertIn('nameof(IChannelsPage.ChannelResolutionKey)', VM)
        self.assertIn('ChannelResolutionKey', PAGE)

    def test_bridge_canonicalization_and_scope(self):
        ordered(self, CONFIG, "Path.IsPathFullyQualified(raw)", "Path.GetFullPath(RdpChannelPaths.Resolve(",
                "path.StartsWith(root + Path.DirectorySeparatorChar", "Contains(':')", "part = part.Parent",
                "Workspace.CheckPath(part.FullName)", 'action.Kind == "bridge"', 'old.Enabled || _listeners',
                'row["bridge_path"]', 'ChannelDirectory(channel, path)')
        ordered(self, COMMANDS, 'new("open-bridge")', "info.Directory is not", "Directory.Exists(path)", "Process.Start(")
        self.assertNotIn("Process.Start(", PAGE)

    def test_lock_lifetime_and_account_scope(self):
        lock = between(HOST, 'if (action.Kind is "input-lock" or "all-input-lock")', 'if (action.Kind is "grant-admin"')
        ordered(self, lock, 'WorkspaceConfiguration.SameInputAccount(', '_surfaces.Values.Any(', 's.Target.Channel == c.Channel',
                'action.Kind == "all-input-lock" && SameAccount(s.Target.Host, s.Target.User)', '_window?.Target',
                'else if (_surfaces.Count != 0')
        projection = source("Yomori.Infrastructure.Windows/WorkspaceConfiguration.cs")
        ordered(self, projection, "SameInputAccount(string host", "Account(user), Account(otherUser)",
                "Endpoint(host), Endpoint(otherHost)", "RdpTargets.IsLocal(host) && RdpTargets.IsLocal(otherHost)",
                "other.AllInputLocked && SameInputAccount(")
        ordered(self, COMMANDS, "view.Surfaces?.Any(s => s.Channel == c.Id)", "await ReleaseChannelGraphicsAsync(c.Id)",
                "!ChannelSame(view)", "!ChannelSameTarget(", "await ChannelApplyAsync(view, c.Id", "saved.AllInputLocked : saved.InputLocked")
        release = source(MODELS + "HostPageModels.Graphics.cs")
        ordered(self, release, "Task<bool> ReleaseChannelGraphicsAsync(string channelId)", "GraphicsKey(channelId)",
                'new("surface-close", Instance: key.Instance, Channel: channelId', 'current != key')

    def test_paired_ticket_and_mixed_payload_rejection(self):
        ordered(self, DISPATCH, "if (webReadOnly", "!TaskEditorWire.ValidEnvelope", "!ValidLiveEnvelope", "if (IsChannelRequest(")
        validate = between(HOST, "internal static bool ValidChannelCommand", "private async Task<Reply> ChannelRequestAsync")
        ordered(self, validate, 'c.Method == "channels-inspect"', 'c == new Command(', 'apply != (c.Instance != Guid.Empty)',
                'apply != (c.Operation != Guid.Empty)', 'c != new Command(', 'ChannelAction: a)) return false', 'else if (a.Secret != null) return false')
        for kind in ('credential-save', 'bridge', 'input-lock', 'logoff'):
            arm = next(line for line in validate.splitlines() if f'"{kind}"' in line and '=>' in line)
            self.assertIn("a == new ChannelAction(", arm)
        ordered(self, HOST, 'request.Epoch != Epoch', 'c.Version != _config.Version', 'c.Revision != _calendar.Revision',
                'approval.Ticket != c.Instance', 'approval.Peer != peer', 'approval.Started != started', 'approval.Identity != identity',
                'TimeSpan.FromSeconds(60)', 'approval.Basis != new Command', '_entries.ContainsKey(c.Operation)', '_channelPrompt = null;', 'Save(entry);')

    def test_credential_and_journal_redaction(self):
        action = source("Yomori.Contracts/ChannelOperations.cs")
        self.assertIn('override string ToString() => "ChannelAction"', action)
        self.assertIn('Secret = null', HOST)
        journal = between(HOST, 'entry = new Entry(new Command("channel-apply"', 'using var pin')
        self.assertTrue('Target: action.Kind' in journal and not any(x in journal for x in ('Secret', 'Account', 'ChannelAction:', 'Bridge:')))
        ordered(self, COMMANDS, 'new Command("channel-prompt"', 'await ChannelConfirmAsync(', 'Method = "channel-apply"',
                'Instance = ticket', 'action with { Secret = secret }')
        ordered(self, PAGE, "var password = ChannelPasswordInput.Password;", "ChannelPasswordInput.Password = string.Empty;", "VM.UpdateCredentialAsync(password)")
        self.assertNotIn('error.Message', HOST)

    def test_new_account_credentials_only_follow_verified_new_target(self):
        create = between(COMMANDS, "Task IChannelsPage.CreateChannelAccountAsync", "Task IChannelsPage.OpenChannelBridgeAsync")
        ordered(self, create, 'new("create-account"', '!ChannelSame(view)', 'new("channel-target"',
                'refreshed.Position != result.Position', 'view.Profile.Channels.Any(p => p.Id == result.ObjectId)',
                'Enabled: false', 'item.Account != name', 'item.Host != RdpTargets.DefaultHost',
                'item.Credential != "missing"', 'ChannelApplyAsync(refreshed, item.Id, new("credential-save")',
                'Credential != "found"', 'catch (Exception error)', 'throw new ChannelProblem(progress')
        self.assertEqual(create.count('new("create-account"'), 1)

    def test_completion_is_final_and_refusal_differs_from_uncertainty(self):
        ordered(self, HOST, 'Save(entry);', 'recorded = true', 'EditChannelField(target!.Id, action, Submit)',
                'if (!created.Ok) Reject()', 'RdpGrantOutcome.Unconfirmed', 'if (!grant.IsSuccess) Reject()',
                'Save(entry with { State = "completed"', 'completed = true', 'ChannelDetails: _config.ReadChannelDetails()',
                'if (completed) return new(', 'if (submitted) Block()', 'State = "rejected"')
        ordered(self, CONFIG, "old.Enabled || _listeners", "LegacyQueueSource.AtomicWrite(", "committed();", "Reload();")
        ordered(self, HOST, "void Reject()", "submitted = false;", "throw new InvalidOperationException()")

    def test_disconnect_journals_once_no_auto_replay(self):
        journaled = between(SESSION, 'private static bool Journaled', 'private static bool SessionOnly')
        for method in ('channel-apply', 'repair-agent', 'channel-target', 'configure-channel'):
            self.assertIn(f'"{method}"', journaled)
        ordered(self, SESSION, "var durable = Journaled(command)", "Endpoint.Journal.Save(pending)",
                "var reply = await ExchangeAsync(command, epoch, token)", "reply.Error?.MayHaveApplied == false", "RefreshCoreAsync(token, epoch)")
        send = between(COMMANDS, "private async Task<Reply> ChannelSendAsync", "private async Task<ChannelDetails> ChannelApplyAsync")
        self.assertEqual(send.count("SendForEpochAsync("), 1)
        self.assertNotRegex(send, r"\b(for|while|catch)\b")
        self.assertEqual(COMMANDS.count('Method = "channel-apply"'), 1)

    def test_legacy_inspection_payload_is_unverified(self):
        inspection = between(PROTOCOL, "public sealed record AgentInspection(", "public sealed record AgentInfo(")
        self.assertTrue(re.search(r"bool\? DeploymentVerified = null, string\? ListenerId = null\);", inspection))
        evidence = source("Yomori.Infrastructure.Windows/WorkspaceAgent.Inspection.cs")
        ordered(self, evidence, "bool DeploymentVerified = false", "MatchesDeployment(workspaceTask.Xml, LocalSid())", "DeploymentVerified: true")
        self.assertEqual(evidence.count("DeploymentVerified: true"), 1)
        self.assertIn("result.DeploymentVerified, agent.DiagnosticId));", DISPATCH)
        self.assertIn('DiagnosticId { get; } = Guid.NewGuid().ToString("N")', source("Yomori.Infrastructure.Windows/WorkspaceAgent.cs"))
        post = INSPECT.split('new("repair-agent"', 1)[1]
        self.assertNotRegex(INSPECT, r"check\.Logon\s*[!=]=")
        self.assertIn("check.DeploymentVerified != false", INSPECT)
        rule = re.search(r'check\.DeploymentVerified != (true|false)', post)
        self.assertIsNotNone(rule)
        required = json.loads(rule[1])
        # Replay a pre-extension JSON shape, even with the former success text.
        old = json.loads('{"Channel":"fixture","Payload":"","Logon":"独立登录任务、目标账户和触发器匹配","Readiness":"offline"}')
        for fields, verified in (({}, False), ({"DeploymentVerified": None}, False),
                                 ({"DeploymentVerified": False}, False), ({"DeploymentVerified": True}, True)):
            self.assertEqual({**old, **fields}.get("DeploymentVerified") is required, verified)

    def test_only_local_confirmed_repairs_resume_on_same_target(self):
        ordered(self, INSPECT, "!ChannelSame(view)", "_channelSelected?.Id != c.Id", "!ChannelSameTarget(now, c)",
                "if (!local ||", "else", 'new Command("inspect-agent"', "check?.Channel != c.Id", "check.Confirmation is Guid token",
                "var approved = check.RepairTarget", "var listener = check.ListenerId", 'Guid.TryParseExact(listener, "N"',
                "await ChannelConfirmAsync(", "CheckTarget();", 'Readiness: "offline", Online: false',
                'new("repair-agent"', 'Instance: token', 'CheckTarget();', 'ChannelSendAsync(view, inspect)', 'CheckTarget();',
                'check?.Channel != c.Id', 'check.DeploymentVerified != true', 'check.ListenerId != listener',
                'check.Readiness is not ("ready" or "offline")', 'if (!connect) return;', 'CheckTarget();', 'await ConnectGraphicsAsync(c.Id)')
        self.assertEqual(INSPECT.count('new("repair-agent"'), 1)
        self.assertEqual(INSPECT.count('ChannelSendAsync(view, inspect)'), 2)


if __name__ == "__main__":
    unittest.main()
