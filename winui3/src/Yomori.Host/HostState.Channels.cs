using System.Diagnostics;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private sealed record ChannelPrompt(Guid Ticket, int Peer, long Started, long Issued, Command Basis, string? Identity,
        RdpBundledUninstallTarget? Uninstall = null);
    private ChannelPrompt? _channelPrompt;

    private static bool IsChannelRequest(Command? c) => c is { ChannelAction: not null } or
        { Method: "channels-inspect" or "channel-prompt" or "channel-apply" };

    // Compare whole records, including future optional fields. A channel secret must never
    // be accepted on an ordinary journalled command or on an unrelated early dispatch path.
    internal static bool ValidChannelCommand(Command c)
    {
        if (string.IsNullOrWhiteSpace(c.Version) || c.Version.Length > 64 || c.Revision < 0) return false;
        if (c.Method == "channels-inspect") return c == new Command(c.Method, Revision: c.Revision, Version: c.Version, Enabled: c.Enabled);
        if (c.Method is not ("channel-apply" or "channel-prompt") || c.ChannelAction is not { } a) return false;
        bool apply = c.Method == "channel-apply";
        if (apply != (c.Instance != Guid.Empty) || apply != (c.Operation != Guid.Empty) ||
            c != new Command(c.Method, c.Operation, c.Revision, Channel: c.Channel, Version: c.Version,
                Instance: c.Instance, ChannelAction: a)) return false;
        if (a.Kind is "create-account" or "wizard-setup" or "rdp-uninstall") { if (c.Channel != null) return false; }
        else if (string.IsNullOrWhiteSpace(c.Channel) || c.Channel.Length > 64) return false;
        if (apply && a.Kind is ("create-account" or "credential-save"))
        {
            if (string.IsNullOrEmpty(a.Secret) || a.Secret.Length > 256 || a.Secret.Any(char.IsControl)) return false;
        }
        else if (a.Secret != null) return false;
        return a.Kind switch
        {
            "create-account" => a.Account is { Length: > 0 and <= 20 } && a.Admin.HasValue && a.Hide.HasValue &&
                a == new ChannelAction(a.Kind, a.Account, a.Admin, a.Hide, Secret: a.Secret),
            "credential-save" => a == new ChannelAction(a.Kind, Secret: a.Secret),
            "wizard-setup" => ValidWizardAction(a, apply),
            "rdp-uninstall" => ValidRdpUninstall(a),
            "credential-delete" or "grant-admin" or "remove-agent" or "open-bridge" => a == new ChannelAction(a.Kind),
            "bridge" => a.Bridge is { Length: <= 512 } && a == new ChannelAction(a.Kind, Bridge: a.Bridge),
            "input-lock" or "all-input-lock" => a.Locked.HasValue && a == new ChannelAction(a.Kind, Locked: a.Locked),
            "logoff" => a.Generation is { Length: > 0 and <= 180 } && a == new ChannelAction(a.Kind, Generation: a.Generation),
            _ => false,
        };
    }

    private async Task<Reply> ChannelRequestAsync(Request request, int peer, CancellationToken wait)
    {
        var id = request.Id;
        var c = request.Command;
        Reply Denied() => Failure(id, "denied", "channel", "请核对本机权限、通道、会话和操作目标。", "请刷新后重新确认。");
        Reply Stale() => Failure(id, "stale", "channel", "通道、后台或确认信息已改变。", "请重新核对后再操作。");
        if (id == Guid.Empty || peer <= 0 || !ValidChannelCommand(c)) return Denied();
        await _gate.WaitAsync(wait);
        bool recorded = false, submitted = false, completed = false;
        Fault? warning = null;
        Entry? entry = null;
        try
        {
            if (request.Epoch != Epoch || ShuttingDown || c.Version != _config.Version || c.Revision != _calendar.Revision) return Stale();
            using var frontend = Process.GetProcessById(peer);
            long started = frontend.StartTime.ToFileTimeUtc();
            var image = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Yomori.exe"));
            if (!string.Equals(frontend.MainModule?.FileName, image, StringComparison.OrdinalIgnoreCase) || frontend.HasExited) return Denied();
            _config.CheckCurrent();
            if (c.Method == "channels-inspect")
            {
                var details = _config.ReadChannelDetails();
                if (c.Enabled == true)
                {
                    var scan = LocalUserDirectory.Scan();
                    if (scan.Code != 0) return Failure(id, "scan", "channel", "未能读取本机账户。", "请检查权限后重试。");
                    details = details with { Accounts = scan.All.Select(a => new ChannelAccount(a.Name, a.Usable,
                        a.IsCurrentUser, a.Detail, a.Note, a.IsAdministrator)).ToArray(), Partial = scan.PartialDetails };
                }
                return new(id, Position, ChannelDetails: details);
            }
            var action = c.ChannelAction!;
            if (_maintenance || _blocked || _repairOperation.HasValue || _inputOperation.HasValue || _active.HasValue ||
                _owner.ActiveBatch != null || _packages.Busy || _manualGrant != null || WebInputFrozen ||
                (_config.WizardPending && action.Kind != "wizard-setup")) return Busy(id);
            var target = c.Channel == null ? null : _config.Channels().Single(ch => ch.Id == c.Channel);
            if (target != null && !_config.IsConfiguredChannel(target.Id)) return Stale();
            if (action.Kind is "input-lock" or "all-input-lock")
            {
                // The worker retains the policy it was started with. Only an all-input
                // lock is inherited by other channels of the same Windows account.
                bool SameAccount(string host, string user) => WorkspaceConfiguration.SameInputAccount(
                    target!.Host, target.Account, host, user);
                if (_surfaces.Values.Any(s => s.Target.Channel == c.Channel ||
                    action.Kind == "all-input-lock" && SameAccount(s.Target.Host, s.Target.User)) ||
                    _window?.Target is { } desktop && SameAccount(desktop.Port == 3389 ? desktop.Host :
                        $"{desktop.Host}:{desktop.Port}", desktop.User))
                    return Failure(id, "busy", "channel", "该账户仍有使用原输入策略的画面。", "请先断开对应画面，再核对输入锁。");
            }
            else if (_surfaces.Count != 0 && action.Kind is not ("credential-save" or "credential-delete" or "open-bridge" or "logoff")) return Busy(id);
            if (action.Kind is "grant-admin" or "remove-agent" or "logoff" && !RdpTargets.IsLocal(target!.Host)) return Denied();
            string? identity = null;
            WorkspaceAgent? agent = null;
            if (action.Kind is "remove-agent" or "logoff")
            {
                agent = _agent?.Require(target!.Id);
                if (agent == null || !agent.SeparateSession) return Denied();
                if (action.Kind == "remove-agent")
                {
                    if (!CanRepair(agent, c)) return Denied();
                    identity = agent.ConfirmRemoval();
                }
                else
                {
                    if (_agent!.AllowFinish != true || _config.AgentReadiness(agent) != "ready" ||
                        _agent.All.Any(other => other != agent && other.FinishTarget == agent.FinishTarget)) return Denied();
                    agent.VerifyChannelLogoff(action.Generation!);
                    identity = agent.FinishTarget;
                }
            }
            if (action.Kind == "grant-admin")
            {
                var local = LocalUserDirectory.Read(target!.Account);
                if (local is not { IsCurrentUser: false, Usable: true } || local.Name != target.Account) return Denied();
                identity = LocalUserDirectory.ResolveSid(local.Name);
                if (string.IsNullOrWhiteSpace(identity)) return Denied();
            }
            if (action.Kind == "bridge") _config.ChannelDirectory(target!.Id, action.Bridge);
            if (action.Kind == "wizard-setup" && !WizardTargetValid(c, peer, started)) return Stale();
            if (action.Kind == "rdp-uninstall" && c.Method == "channel-prompt")
                return await PromptRdpUninstallAsync(id, c, peer, started, wait);
            if (c.Method == "channel-prompt")
            {
                var ticket = Guid.NewGuid();
                _channelPrompt = new(ticket, peer, started, _clock.GetTimestamp(), c, identity);
                return new(id, Position, ObjectId: ticket.ToString("N"));
            }
            if (_channelPrompt is not { } approval || approval.Ticket != c.Instance || approval.Peer != peer ||
                approval.Started != started || approval.Identity != identity || _clock.GetElapsedTime(approval.Issued) >= TimeSpan.FromSeconds(60) ||
                approval.Basis != new Command("channel-prompt", Revision: c.Revision, Channel: c.Channel, Version: c.Version,
                    ChannelAction: action with { Secret = null, Supplement = action.Supplement is { } s ? s with { Ini = null } : null }) || _entries.ContainsKey(c.Operation)) return Stale();
            _channelPrompt = null;
            if (action.Kind == "wizard-setup") return BeginWizard(id, c, peer, started);
            if (action.Kind == "rdp-uninstall") return BeginRdpUninstall(id, c, approval);
            // Do not retain any action parameters in the journal. Unknown replies are resolved
            // by operation id only. A second apply always requires fresh consent and a new id.
            entry = new Entry(new Command("channel-apply", c.Operation, c.Revision, Target: action.Kind,
                Channel: c.Channel, Version: c.Version), "pending");
            using var pin = action.Kind is "input-lock" or "all-input-lock" or "bridge" ? null : _config.PinCurrent();
            Save(entry);
            recorded = true;
            CancelAutoExit();
            string? directory = null;
            void Submit() => submitted = true;
            void Reject()
            {
                // A negative provider result is final. An exception after submission or
                // a failed readback must keep the pending operation for reconciliation.
                submitted = false;
                throw new InvalidOperationException();
            }
            switch (action.Kind)
            {
                case "open-bridge":
                    directory = _config.ChannelDirectory(target!.Id);
                    if (!Directory.Exists(directory)) throw new DirectoryNotFoundException();
                    break;
                case "input-lock": case "all-input-lock": case "bridge":
                    _config.EditChannelField(target!.Id, action, Submit);
                    break;
                case "credential-save": case "credential-delete":
                    var workspace = Guid.ParseExact(Path.GetFileName(_workspace.Root), "N");
                    var key = RdpCredentialStore.WorkspaceKey(workspace, target!.Host, target.Account);
                    bool save = action.Kind == "credential-save";
                    Submit();
                    if (!(save ? RdpCredentialStore.WriteSecret(key, target.Account, action.Secret!) : RdpCredentialStore.DeleteSecret(key))) Reject();
                    if (RdpCredentialStore.WorkspaceStatus(workspace, target.Host, target.Account) !=
                            (save ? CredentialReadStatus.Found : CredentialReadStatus.Missing)) throw new IOException();
                    break;
                case "create-account":
                    var neverExpires = _config.ReadChannelDetails().NeverExpires;
                    Submit();
                    var created = LocalUserAccountService.Create(action.Account!, action.Secret!, "由 Yomori 创建",
                        action.Admin!.Value, neverExpires, action.Hide!.Value);
                    if (!created.Ok) Reject();
                    if (created.AccountName != action.Account) throw new InvalidOperationException();
                    if (!(created.GroupAdded || created.AlreadyMember) || action.Hide.Value && !created.HiddenApplied)
                        warning = new("partial", "channel", "账户已创建，组权限或登录界面设置未完全生效。",
                            "请核对现有账户后手动添加通道，勿重复创建账户。");
                    break;
                case "grant-admin":
                    Submit();
                    var grant = LocalGroupMembershipService.AuthorizeAsAdministrator(target!.Account, identity);
                    if (grant.Outcome == RdpGrantOutcome.Unconfirmed) throw new IOException();
                    if (!grant.IsSuccess) Reject();
                    if (!grant.RecordSaved) warning = new("partial", "channel", "已授予管理员权限，但记录保存失败。", "请核对组成员，勿重复授权。");
                    break;
                case "remove-agent": case "logoff":
                    _repairOperation = c.Operation;
                    _gate.Release();
                    try
                    {
                        await Task.Run(() =>
                        {
                            if (action.Kind == "remove-agent") agent!.RemoveChannelInstallation(identity!, Submit);
                            else agent!.LogoffChannel(action.Generation!, Submit);
                        });
                    }
                    finally { await _gate.WaitAsync(); _repairOperation = null; }
                    break;
                default: throw new InvalidOperationException();
            }
            Save(entry with { State = "completed", Revision = c.Revision, Error = warning });
            completed = true;
            Changed("channel-apply", c.Channel);
            return new(id, Position, warning, Revision: c.Revision, ChannelDetails: _config.ReadChannelDetails() with { Directory = directory });
        }
        catch
        {
            if (completed) return new(id, Position, warning, Revision: c.Revision);
            // Never pass through provider exceptions, credentials or account details.
            if (recorded && entry != null)
            {
                if (submitted) Block();
                else
                {
                    try { Save(entry with { State = "rejected", Error = Denied().Error }); }
                    catch
                    {
                        Block();
                        return Failure(id, "storage", "channel", "操作已拒绝，但未能保存拒绝记录。", "请核对原操作记录。", true);
                    }
                }
            }
            return submitted ? Failure(id, "uncertain", "channel", "本次更改的结果尚未核实。",
                "请检查实际账户、通道或会话状态，勿重复发送。", true) : Denied();
        }
        finally { _gate.Release(); }
    }
}
