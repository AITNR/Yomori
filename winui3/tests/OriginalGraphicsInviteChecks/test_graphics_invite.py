"""Offline wiring checks. Mutants are applied to in-memory copies only."""
from pathlib import Path
import re
import unittest
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
SRC = HERE.parents[1] / "src"
APP = SRC / "Yomori.App"
VM = APP / "ViewModels"
VIEWS = APP / "Views"
HOST = SRC / "Yomori.Host"


def read(path):
    return path.read_text(encoding="utf-8-sig")


FLOW = read(VM / "GraphicsInviteReview.cs")
UI = read(VM / "HostPageModels.Graphics.Invite.cs")
PAGE = read(VIEWS / "RdpChannelPage.Invite.cs")
XAML = read(VIEWS / "RdpChannelPage.xaml")


def require(condition, name):
    if not condition:
        raise ValueError(name)


def ordered(source, *tokens):
    for token in tokens:
        _, found, source = source.partition(token)
        require(found, token)


def commands(flow):
    calls = re.findall(r'await send\(new\("([\w-]+)"(.*?)\), (leave|CancellationToken.None)\)', flow, re.S)
    expected = {"surface-invite", "surface-prompt", "surface-prepare", "surface-connect", "operation",
                "surface-close", "decline-invite", "dismiss-desktop"}
    require(len(calls) == len(expected) == flow.count("await send(") and
            {name for name, _, _ in calls} == expected, "command inventory")
    for name, args, token in calls:
        args = " ".join(args.split())
        if name in {"surface-invite", "surface-prompt", "surface-close", "surface-connect", "surface-prepare"}:
            for key in ("Channel: Channel.Id", "Name: mode", "Version: Version", "_basis.Revision"):
                require(key in args, name + " target")
            require((args.startswith(", Instance, ") if name == "surface-prepare" else "Instance: Instance" in args),
                    name + " instance")
        if name in {"surface-close", "surface-prompt", "decline-invite"}:
            require("Target: code" in args, name + " review")
        else:
            require("code" not in args, "code in unrelated command")
        if name in {"surface-close", "surface-connect", "surface-prepare"}:
            require("Enabled: true" in args and token == "leave", name + " cancellation")
        if name == "surface-connect":
            require(args.startswith(", operation,"), "prompt id")
        if name in {"dismiss-desktop", "decline-invite"}:
            require(token == "CancellationToken.None", "cleanup swallowed by page cancellation")


def verify(flow=FLOW, ui=UI, page=PAGE, xaml=XAML):
    handler = "OnReviewGraphicsInviteClicked"
    buttons = [b for b in ET.fromstring(xaml).iter() if b.get("Click") == handler]
    require(len(buttons) == 1 and buttons[0].get("Content") == "核对外部连接", "button")
    ordered(page, "async void " + handler, "_pageAlive", "VM is not IGraphicsInvitePage", "_lifetime.Token",
            "Unloaded += Leave", "ReviewGraphicsInviteAsync(_channelId, XamlRoot, scope.Token)", "Unloaded -= Leave")
    ordered(ui, "if (_graphicsPrompting)", "_session.PermissionReview", "_graphicsPrompting = true",
            "GraphicsInviteReview.Supports", "ShowInviteDialogAsync(select", "GraphicsSendAsync(command, review.Epoch",
            "await review.RunAsync", "finally { _graphicsPrompting = false;")
    for guard in ("workspace == _session.WorkspaceId", "generation == _session.InteractionGeneration",
                  "!_graphicsClosing", "!_graphicsHidden", "!_session.HasPending", "_session.Connected",
                  "GraphicsChanged += Recheck", "dialog.Hide()", "GraphicsChanged -= Recheck", "timer.Stop()"):
        require(guard in ui, guard)
    for fact in ("MCP", "未提供发起人身份", "Text = code", "target.Id", "target.Host", "target.Account",
                 "target.Width", "target.Height", "{mode}", "{scope}", "{current}", "60 秒", "剩余时间未知",
                 "不授予发起人查看画面或输入权限", "本机已拒绝", "已取消核对", "超时", "连接已中断"):
        require(fact in ui, fact)
    ordered(ui, "IsChecked = false", "IsPrimaryButtonEnabled = false", 'SecondaryButtonText = "拒绝"',
            "verified.Checked", "verified.Unchecked", "await ShowInviteDialogAsync(dialog",
            "ContentDialogResult.Primary when verified.IsChecked == true && valid() => Decision.Accept",
            "ContentDialogResult.Secondary => Decision.Decline", "_ => Decision.Cancel",
            "dialog.DefaultButton = ContentDialogButton.Close")
    commands(flow)
    ordered(ui, 'void RevokeInput()', 'review.Original is not', 'SurfaceIdentityKey.Of(review.Epoch, original)',
            '.Matches(owner.Tile.Epoch, owner.Tile.Target)', 'owner.Owner.Revoke();')
    ordered(flow, '"surface-invite"', 'ParseClaim(claim.ObjectId)', 'Check();', 'await confirm(', 'Check();',
            'if (decision != Decision.Accept)', 'return decision == Decision.Decline', 'await refresh();',
            'Check();', 'if (disconnect)', 'revokeInput();', 'Check();', '"surface-close"', 'Outcome.DisconnectRequested',
            '"surface-prompt"', 'operation = ParseId(prompt.ObjectId)', 'Check();', 'if (Original == null)',
            '"surface-prepare"', 'SameWorker(worker, pid.Value)', 'worker.State == "ready"', '"surface-connect"',
            'SameWorker(after, pid.Value)', '"operation", Instance', 'finally', 'if (!completed)',
            '"decline-invite"', '"dismiss-desktop"')
    for guard in ('Mcp: "write"', 'AllowGraphics: true', 'External: true', 'now.Position.Epoch == Epoch',
                  'now.Revision == _basis.Revision', 'profile.Version == Version', 'profile.Channels.Contains(Channel)',
                  'current.Instance == Instance', 'current.Mode == Original.Mode', 'current.Pid == Original.Pid',
                  'current.State == Original.State', 'leave.ThrowIfCancellationRequested()', 'and < 60_000',
                  'id.ToString("N") == text', 'id != Guid.Empty', '["connect" or "disconnect", var code]'):
        require(guard in flow, guard)
    for forbidden in ("Clipboard", "WorkspaceWindow", "WebInput", '"control.live"', '"manual-input"',
                      '"open-desktop"', '"surface-mount"', '"mstsc"', 'Navigate(', 'File.', 'error.Message',
                      'App.ViewModel', 'ConnectGraphicsCoreAsync', 'DisconnectAsync(', '对方已收到'):
        require(forbidden not in flow + ui + page, forbidden)
    require(re.findall(r'FailureLog\.[^;]*;', flow + ui + page) ==
            ['FailureLog.Write("graphics.invite", code: error.HResult, localOnly: true);'], "sensitive logging")


class OriginalGraphicsInviteChecks(unittest.TestCase):
    def test_actual_original_page_and_flow(self):
        verify()
        ordered(read(VIEWS / "RdpChannelPage.xaml.cs"), "OnNavigatedFrom(", "_lifetime?.Cancel();")

    def test_host_and_session_contract(self):
        host = read(HOST / "HostState.cs")
        claims = read(HOST / "HostState.ConnectionRequest.cs")
        ordered(host, 'case "surface-invite": return ClaimConnection', 'case "decline-invite":',
                'retiring.Peer == peer', 'retiring.Review.ToString("N") == c.Target', 'return new(id, Position);',
                'case "surface-prompt":', '!InviteMatches(c, peer, false)', 'Prompt = _desktopPrompt.Operation')
        self.assertIn('!InviteMatches(c, peer, true)', read(HOST / "HostState.Graphics.cs"))
        self.assertIn('invite.Instance == c.Instance', claims)
        self.assertIn('>= 60000', claims)
        self.assertIn('"disconnect:" : "connect:"', claims)
        self.assertIn('"yomori_connect"', read(HOST / "HostState.Mcp.cs"))
        session = read(VM / "HostSession.Commands.cs")
        for name in ('"surface-invite"', '"decline-invite"', '"surface-prompt"', '"surface-close"'):
            self.assertNotIn(name, session.split('bool Journaled', 1)[1].split('bool SessionOnly', 1)[0])
            self.assertIn(name, session.split('bool SessionOnly', 1)[1].split('bool RefreshAfter', 1)[0])

    def test_simulator_links_production_source(self):
        project = ET.parse(HERE / "OriginalGraphicsInviteChecks.csproj")
        linked = project.find(".//Compile").get("Include")
        self.assertEqual((HERE / linked).resolve(), VM / "GraphicsInviteReview.cs")
        self.assertIn("_flow.RunAsync(", read(HERE / "Program.cs"))

    def mutate(self, key, before, after):
        source = {"flow": FLOW, "page": PAGE, "ui": UI, "xaml": XAML}[key]
        self.assertIn(before, source)
        with self.assertRaises(ValueError):
            verify(**{key: source.replace(before, after, 1)})

    def test_missing_entry_or_leave(self):
        self.mutate("xaml", "OnReviewGraphicsInviteClicked", "Other")
        self.mutate("page", "_lifetime.Token", "CancellationToken.None")

    def test_omitted_review_or_auto_accept(self):
        self.mutate("ui", "verified.IsChecked == true && valid()", "true")
        self.mutate("ui", "_ => Decision.Cancel", "_ => Decision.Accept")
        self.mutate("ui", "剩余时间未知", "剩余 60 秒")
        self.mutate("ui", "本机已拒绝", "对方已收到")

    def test_wrong_code_and_worker(self):
        self.mutate("flow", "Target: code", "Target: null")
        self.mutate("flow", "current.Pid == Original.Pid", "true")
        self.mutate("ui", "owner.Tile.Target", "original")
        self.mutate("flow", "Instance: Instance", "Instance: Guid.NewGuid()")
        self.mutate("flow", 'worker.State == "ready"', 'worker.State != "failed"')

    def test_stale_or_missing_decline(self):
        self.mutate("flow", "and < 60_000", "and <= 60_000")
        self.mutate("flow", "if (decision != Decision.Accept)", "if (false)")
        self.mutate("flow", '"decline-invite"', '"surface-close"')
        self.mutate("ui", "generation == _session.InteractionGeneration", "true")

    def test_forbidden_use_and_disclosure(self):
        self.mutate("ui", "code: error.HResult", "error")
        self.mutate("ui", "Text = code", "Text = code + Clipboard.GetContent()")
        self.mutate("flow", "Name: mode", 'Name: "mstsc"')


if __name__ == "__main__":
    unittest.main()
