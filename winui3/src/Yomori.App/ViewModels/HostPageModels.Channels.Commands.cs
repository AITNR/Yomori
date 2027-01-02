using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Models;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private sealed class ChannelProblem(string message) : Exception(message) { }
    private async Task<bool> ChannelRunAsync(Func<Task> action)
    {
        if (_channelBusy) return false;
        _channelBusy = true;
        _channelStatus = "";
        ChannelNotify();
        try { await action(); return true; }
        catch (ChannelProblem error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.channels.validation.09b6a49a", handledRoute: true);
            ChannelMessage(error.Message);
        }
        catch (OperationCanceledException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.channels.cancel.7680bda5", handledRoute: true);
            ChannelMessage("操作已取消或结果未确认，请核对后台状态。");
        }
        catch
        {
            if (!_detached && _session.Connected)
                FailureLog.Write("channel.command", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            ChannelMessage("后台未确认本次操作。请刷新并核实结果，勿重复发送。");
        }
        finally { _channelBusy = false; ChannelNotify(); }
        return false;
    }
    private static async Task ChannelConfirmAsync(string title, string message, string button)
    {
        if (await DialogHelper.ShowMessageAsync(title, message, "取消", button) != ContentDialogResult.Primary)
            throw new ChannelProblem("已取消本次操作。");
    }
    private ProfileChannel ChannelSaved(Snapshot view, string? id = null)
    {
        id ??= _channelSelected?.Id;
        if (!ChannelSame(view) || _channelDrafts.Keys.Any(c => c.Id == id) ||
            view.Profile!.Channels.SingleOrDefault(c => c.Id == id) is not { } target)
            throw new ChannelProblem("请先保存通道，并核对目标账户。");
        return target;
    }
    private async Task<Reply> ChannelSendAsync(Snapshot view, Command command)
    {
        if (!ChannelSame(view)) throw new ChannelProblem("通道或后台已变化，请刷新后重新核对。");
        var reply = await _session.SendForEpochAsync(command, view.Position.Epoch);
        if (reply.Error != null) throw new ChannelProblem(reply.Error.Message + " " + reply.Error.Action);
        if (!_session.Connected || reply.Position.Epoch != view.Position.Epoch || Current?.Position.Epoch != view.Position.Epoch)
            throw new ChannelProblem("后台已经重新启动，请核对原操作结果。");
        return reply;
    }
    private async Task<ChannelDetails> ChannelApplyAsync(Snapshot view, string? id, ChannelAction action,
        string? confirm = null, string? secret = null)
    {
        var prompt = new Command("channel-prompt", Revision: view.Revision, Channel: id, Version: view.Profile!.Version, ChannelAction: action);
        var reply = await ChannelSendAsync(view, prompt);
        if (!Guid.TryParseExact(reply.ObjectId, "N", out var ticket) || ticket == Guid.Empty || !ChannelSame(view))
            throw new ChannelProblem("后台没有签发有效的本次确认。");
        if (confirm != null) await ChannelConfirmAsync("确认更改", confirm, "确认");
        var result = await ChannelSendAsync(view, prompt with { Method = "channel-apply", Operation = Guid.NewGuid(),
            Instance = ticket, ChannelAction = action with { Secret = secret } });
        if (action.Kind is "input-lock" or "all-input-lock" or "bridge")
        {
            // A field edit changed the version. Do not tag the apply response with
            // whatever version a later snapshot happens to carry.
            var refreshed = ChannelBasis();
            if (refreshed.Revision == view.Revision && refreshed.Position.Epoch == view.Position.Epoch &&
                ChannelSameTarget(refreshed.Profile!.Channels.SingleOrDefault(p => p.Id == id), view.Profile.Channels.Single(p => p.Id == id)) &&
                await ChannelDetailsAsync(refreshed) is { } readback && ChannelSame(refreshed)) return readback;
        }
        else if (result.ChannelDetails is { } details && ChannelApplyDetails(view, details)) return details;
        throw new ChannelProblem("后台已完成操作，详情尚未核实。请刷新核对，勿重复发送。");
    }
    private static string ChannelLabel(ProfileChannel c) => $"{c.Name}（{c.Host} · {c.Account}）";
    private static bool ChannelSameTarget(ProfileChannel? a, ProfileChannel b) => a != null && a.Id == b.Id &&
        a.Account == b.Account && a.Host == b.Host && a.AgentPort == b.AgentPort;

    Task<bool> IChannelsPage.SaveChannelAsync(RdpChannel channel) => ChannelRunAsync(() => ChannelSaveCoreAsync(channel));
    private async Task ChannelSaveCoreAsync(RdpChannel row)
    {
        var view = ChannelBasis();
        if (!_channelDrafts.TryGetValue(row, out var basis) || !ChannelSame(basis) || !ReferenceEquals(row, _channelSelected))
            throw new ChannelProblem("没有可提交的当前草稿。后台版本变化后请核对并重新编辑。");
        var profile = view.Profile!;
        var prior = profile.Channels.SingleOrDefault(c => c.Id == row.Id);
        var name = row.DisplayName.Trim();
        string host = row.Host, account = row.User, bridge = row.BridgePath;
        int width = row.DesktopWidth, height = row.DesktopHeight;
        if (name.Length is 0 or > 80 || host.Length is 0 or > 160 || account.Length is 0 or > 128 ||
            width is < RdpResolutions.MinWidth or > RdpResolutions.MaxWidth || height is < RdpResolutions.MinHeight or > RdpResolutions.MaxHeight)
            throw new ChannelProblem("请核对通道名称、主机、账户和分辨率。");
        bool retarget = prior == null || prior.Host != host || prior.Account != account;
        bool changeSize = prior == null ? width != RdpResolutions.DefaultWidth || height != RdpResolutions.DefaultHeight :
            width != prior.Width || height != prior.Height;
        if (prior != null && (_channelDetailKey != (view.Position.Epoch, profile.Version) || !_channelDetails.ContainsKey(row.Id)))
            throw new ChannelProblem("请先刷新通道详情，草稿已保留。");
        bool changeBridge = bridge != (_channelDetails.GetValueOrDefault(row.Id)?.Bridge ?? "");
        if (retarget && prior?.Enabled == true) throw new ChannelProblem("请放弃草稿并先停用原通道，再更换目标。");
        if (changeBridge && (retarget || changeSize || prior?.Name != name))
            throw new ChannelProblem("桥目录需要单独保存。请先还原目录，保存目标和分辨率后再修改目录。");
        if (changeBridge && prior?.Enabled == true) throw new ChannelProblem("请先停用通道并关闭监听，再修改桥目录。");
        string id = row.Id;
        if (retarget)
        {
            await ChannelConfirmAsync("核对通道目标", $"{name} · {host} · {account} · {width} × {height}。保存后通道处于停用状态，请单独核对凭据和代理。", "保存目标");
            var reply = await ChannelSendAsync(view, new("channel-target", Guid.NewGuid(), view.Revision, Name: name,
                Channel: prior?.Id, Version: profile.Version, Enabled: true, Endpoint: new(host, account)));
            if (reply.ObjectId is not { Length: > 0 } savedId || prior != null && savedId != prior.Id ||
                prior == null && profile.Channels.Any(p => p.Id == savedId) ||
                Current is not { Profile: { } next } saved || saved.Position != reply.Position || saved.Revision != view.Revision ||
                next.Channels.SingleOrDefault(p => p.Id == savedId) is not { Enabled: false } target ||
                target.Host != host || target.Account != account || target.Name != name ||
                target.Width != (prior?.Width ?? RdpResolutions.DefaultWidth) || target.Height != (prior?.Height ?? RdpResolutions.DefaultHeight) ||
                prior != null && target.AgentPort != prior.AgentPort)
                throw new ChannelProblem("目标保存后后台状态已变化，未继续修改分辨率。请核对已保存的通道，勿重复新建。");
            id = savedId;
            if (changeSize)
            {
                // Continue only on the exact disabled target just acknowledged. If the
                // second write fails, the draft now edits that id and cannot create it again.
                if (prior == null)
                {
                    if (_channelItems.SingleOrDefault(p => p.Id == id && p != row) is { } projected) ChannelDrop(projected);
                    row.Id = id;
                    row.AgentPort = target.AgentPort;
                }
                _channelDrafts[row] = saved;
                try
                {
                    await ChannelSendAsync(saved, new("configure-channel", Guid.NewGuid(), saved.Revision, $"{width}x{height}", name,
                        Channel: id, Version: next.Version));
                }
                catch (Exception error)
                {
                    if (error is not (ChannelProblem or OperationCanceledException) && ChannelSame(saved))
                        FailureLog.Write("channel.save-followup", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    var reason = error is ChannelProblem problem ? problem.Message : "结果尚未确认，请刷新核对，勿重复发送。";
                    throw new ChannelProblem($"已保存停用的通道目标。原分辨率为 {target.Width} × {target.Height}，保留 {width} × {height} 草稿。{reason}");
                }
            }
        }
        else if (changeBridge)
        {
            var details = await ChannelApplyAsync(view, id, new("bridge", Bridge: bridge), "仅可使用应用桥目录下的分目录。确认修改当前停用通道？");
            var normalized = bridge.Length == 0 ? "" : System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(bridge));
            if (!string.Equals(details.Channels.Single(c => c.Id == id).Bridge, normalized, StringComparison.OrdinalIgnoreCase))
                throw new ChannelProblem("桥目录回读不一致，请刷新核对实际路径。");
        }
        else await ChannelSendAsync(view, new("configure-channel", Guid.NewGuid(), view.Revision, $"{width}x{height}", name,
            Channel: id, Version: profile.Version));
        var current = Current?.Profile?.Channels.SingleOrDefault(c => c.Id == id);
        if (current == null || current.Host != host || current.Account != account || current.Name != name ||
            current.Width != width || current.Height != height || retarget && current.Enabled)
            throw new ChannelProblem(retarget && changeSize ? "已保存停用的通道目标，分辨率尚未核实。已保留草稿，请刷新核对。" :
                "回读与提交内容不一致，请保留草稿并核对后台结果。");
        _channelDrafts.Remove(row);
        RefreshChannels();
        ChannelPage.SelectedChannel = _channelItems.Single(c => c.Id == id);
        ChannelMessage(retarget ? "已保存。请核对凭据和代理后启用通道。" : "已保存。");
    }
    Task IChannelsPage.RemoveChannelAsync() => ChannelRunAsync(async () =>
    {
        var view = ChannelBasis();
        var c = ChannelSaved(view);
        var reply = await _session.QueryAsync(new("preview-removal", Channel: c.Id));
        if (reply.Error != null || reply.Removal is not { } plan || plan.Id != c.Id || plan.Version != view.Profile!.Version ||
            plan.Revision != view.Revision || !ChannelSame(view)) throw new ChannelProblem("删除预览已失效。");
        string Label(string key) => key switch { TaskScopePlanner.KeepOrphan => "保留原引用，停止执行", "" => "改派到本机",
            _ => "改派到 " + ChannelLabel(view.Profile.Channels.Single(p => p.Id == key)) };
        var choice = new ComboBox { ItemsSource = plan.Targets.Select(Label).ToArray(), PlaceholderText = "选择引用处理方式" };
        var dialog = new ContentDialog { Title = "删除通道", XamlRoot = App.MainWindow!.Content.XamlRoot,
            Content = new StackPanel { Spacing = 10, Children = { new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = $"{ChannelLabel(c)}，共有 {plan.References} 处引用，今天启用 {plan.EnabledToday} 处。不会删除 Windows 账户。" }, choice } },
            PrimaryButtonText = "确认删除", CloseButtonText = "取消", IsPrimaryButtonEnabled = false, DefaultButton = ContentDialogButton.Close };
        choice.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = choice.SelectedIndex >= 0;
        if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || choice.SelectedIndex < 0) return;
        await ChannelSendAsync(view, new("remove-channel", Guid.NewGuid(), view.Revision, Target: plan.Targets[choice.SelectedIndex],
            Enabled: true, Channel: c.Id, Version: plan.Version));
        if (Current?.Profile?.Channels.Any(p => p.Id == c.Id) != false) throw new ChannelProblem("未核实通道删除结果。");
        ChannelMessage("已删除通道并更新引用。");
    });
    Task IChannelsPage.ChangeChannelEnabledAsync(bool enabled) => ChannelRunAsync(async () =>
    {
        var view = ChannelBasis(); var c = ChannelSaved(view);
        if (enabled == c.Enabled) return;
        await ChannelConfirmAsync(enabled ? "启用通道" : "停用通道", ChannelLabel(c) + "。请核对关联的自动运行计划。", "确认");
        await ChannelSendAsync(view, new("configure-channel", Guid.NewGuid(), view.Revision, Channel: c.Id, Enabled: enabled, Version: view.Profile!.Version));
        if (Current?.Profile?.Channels.SingleOrDefault(p => p.Id == c.Id)?.Enabled != enabled) throw new ChannelProblem("通道状态尚未核实。");
    });
    Task<bool> IChannelsPage.ChangeChannelLockAsync(RdpChannel channel, bool locked) => SetChannelInputLockAsync(channel.Id, locked, true);
    internal Task<bool> SetChannelInputLockAsync(string channelId, bool locked, bool allInput = false) => ChannelRunAsync(async () =>
    {
        var view = ChannelBasis(); var c = ChannelSaved(view, channelId);
        if (view.Surfaces?.Any(s => s.Channel == c.Id) == true && (!await ReleaseChannelGraphicsAsync(c.Id) ||
            !ChannelSame(view) || Current?.Surfaces?.Any(s => s.Channel == c.Id) == true ||
            !ChannelSameTarget(Current?.Profile?.Channels.SingleOrDefault(p => p.Id == c.Id), c)))
            throw new ChannelProblem("画面未释放或通道已变化，输入锁未更改。");
        var details = await ChannelApplyAsync(view, c.Id, new(allInput ? "all-input-lock" : "input-lock", Locked: locked),
            $"{ChannelLabel(c)}。{(locked ? "锁定" : "解除锁定")}本通道{(allInput ? "全部" : "画面")}输入？");
        var saved = details.Channels.Single(d => d.Id == c.Id);
        if ((allInput ? saved.AllInputLocked : saved.InputLocked) != locked) throw new ChannelProblem("输入锁状态尚未核实。");
        if (!locked && Current?.Profile?.Channels.SingleOrDefault(p => p.Id == c.Id)?.InputLocked == true)
            ChannelMessage("已解除所选输入锁，其他输入锁仍在生效，请核对当前及同账户通道。");
    });
    internal Task LogoffChannelAsync(string channelId) => ChannelRunAsync(async () =>
    {
        var view = ChannelBasis(); var c = ChannelSaved(view, channelId);
        var agent = view.Agents?.SingleOrDefault(a => a.Channel == c.Id);
        if (!RdpTargets.IsLocal(c.Host) || agent is not { Online: true, Readiness: "ready", FinishGeneration: not null, FinishTarget: not null })
            throw new ChannelProblem("请先核实独立本机代理会话，并确认已获得会话收尾授权。");
        await ChannelApplyAsync(view, c.Id, new("logoff", Generation: agent.FinishGeneration),
            $"立即注销 {ChannelLabel(c)} · {agent.FinishTarget}？该会话中未保存的工作将丢失。");
        ChannelMessage("后台已确认注销目标会话。");
    });
    Task IChannelsPage.UpdateCredentialAsync(string? password) => ChannelRunAsync(async () =>
    {
        var view = ChannelBasis(); var c = ChannelSaved(view);
        if (password?.Length == 0) throw new ChannelProblem("请填写登录密码。");
        await ChannelApplyAsync(view, c.Id, new(password == null ? "credential-delete" : "credential-save"),
            $"{(password == null ? "清除" : "保存")}此工作区内 {ChannelLabel(c)} 的凭据？", password);
        if (Current?.Profile?.Channels.Single(p => p.Id == c.Id).Credential != (password == null ? "missing" : "found"))
            throw new ChannelProblem("后台未确认凭据状态，请刷新后核对。");
        ChannelMessage(password == null ? "已清除凭据。" : "已保存凭据。");
    });
    Task IChannelsPage.GrantChannelAsync() => ChannelRunAsync(async () =>
    {
        var view = ChannelBasis(); var c = ChannelSaved(view);
        if (!RdpTargets.IsLocal(c.Host)) throw new ChannelProblem("远程账户仅支持检查。");
        await ChannelApplyAsync(view, c.Id, new("grant-admin"), $"将 {ChannelLabel(c)} 加入本机管理员组？此账户将拥有本机管理权限。");
        await ChannelPage.InspectChannelsAsync();
    });
    Task IChannelsPage.CreateChannelAccountAsync(string name, string password, bool admin, bool hide, bool save) => ChannelRunAsync(async () =>
    {
        var view = ChannelBasis();
        await ChannelApplyAsync(view, null, new("create-account", name, admin, hide),
            $"在本机创建 {name}，{(admin ? "授予管理员权限" : "加入远程桌面用户组")}，{(hide ? "隐藏" : "保留")}登录入口。将新增停用的通道。", password);
        if (!ChannelSame(view)) throw new ChannelProblem("账户已经创建，通道配置已变化，请手动新建通道。");
        var progress = "账户已创建，通道尚未核实。请刷新核对，勿重复创建账户。";
        try
        {
            var result = await ChannelSendAsync(view, new("channel-target", Guid.NewGuid(), view.Revision, Name: name,
                Version: view.Profile!.Version, Enabled: true, Endpoint: new(RdpTargets.DefaultHost, name)));
            var refreshed = ChannelBasis();
            if (refreshed.Position != result.Position || refreshed.Revision != view.Revision ||
                view.Profile.Channels.Any(p => p.Id == result.ObjectId) ||
                refreshed.Profile!.Channels.SingleOrDefault(p => p.Id == result.ObjectId) is not { Enabled: false } item ||
                item.Account != name || item.Host != RdpTargets.DefaultHost) throw new ChannelProblem("未继续保存凭据。");
            progress = "账户和停用通道已创建，请核对凭据，勿重复创建。";
            RefreshChannels();
            ChannelPage.SelectedChannel = _channelItems.Single(c => c.Id == item.Id);
            if (save)
            {
                if (item.Credential != "missing") throw new ChannelProblem("已存在凭据或状态不明，未自动覆盖。");
                await ChannelApplyAsync(refreshed, item.Id, new("credential-save"), secret: password);
                if (Current?.Profile?.Channels.SingleOrDefault(p => p.Id == item.Id)?.Credential != "found")
                    throw new ChannelProblem("凭据状态尚未核实。");
            }
        }
        catch (Exception error)
        {
            if (error is not (ChannelProblem or OperationCanceledException) && !_detached && _session.Connected && Current?.Position.Epoch == view.Position.Epoch)
                FailureLog.Write("channel.account-followup", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            throw new ChannelProblem(progress + (error is ChannelProblem problem ? problem.Message : "请刷新并核实原操作结果。"));
        }
        ChannelMessage("账户和停用通道已创建，请核对凭据和代理后启用。");
    });
    Task IChannelsPage.OpenChannelBridgeAsync() => OpenChannelBridgeAsync(_channelSelected?.Id ?? "");
    internal Task OpenChannelBridgeAsync(string id) => ChannelRunAsync(async () =>
    {
        var view = ChannelBasis(); var c = ChannelSaved(view, id);
        var info = await ChannelApplyAsync(view, c.Id, new("open-bridge"));
        if (info.Directory is not { } path || !System.IO.Directory.Exists(path)) throw new ChannelProblem("桥目录不存在或无法访问。");
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    });
    Task IChannelsPage.ConnectChannelAsync() => ChannelRunAsync(() => ChannelInspectAgentAsync(true));
    private async Task ChannelInspectAgentAsync(bool connect)
    {
        var view = ChannelBasis(); var c = ChannelSaved(view);
        if (!c.Enabled) throw new ChannelProblem("请先启用通道。");
        void CheckTarget()
        {
            if (!ChannelSame(view) || _channelSelected?.Id != c.Id || ChannelDirty ||
                Current?.Profile?.Channels.SingleOrDefault(p => p.Id == c.Id) is not { Enabled: true } now || !ChannelSameTarget(now, c))
                throw new ChannelProblem("通道、账户或后台已变化，请重新预检。");
        }
        bool local = RdpTargets.IsLocal(c.Host);
        if (!local || view.Agents?.Any(a => a.Channel == c.Id) != true)
        {
            if (!connect) throw new ChannelProblem(local ? "请先授权并配置此通道的后台代理监听。" : "远程目标仅支持只读预检。");
            await ChannelConfirmAsync("仅连接画面", ChannelLabel(c) + "。后台未核实独立本机代理，不部署或修改目标账户。", "继续连接");
        }
        else
        {
            var inspect = new Command("inspect-agent", Revision: view.Revision, Channel: c.Id, Version: view.Profile!.Version, Enabled: true);
            var check = (await ChannelSendAsync(view, inspect)).Inspection;
            CheckTarget();
            if (check?.Channel != c.Id) throw new ChannelProblem("无法核实代理检查目标。");
            if (check.Confirmation is Guid token)
            {
                var approved = check.RepairTarget;
                var listener = check.ListenerId;
                if (token == Guid.Empty || string.IsNullOrWhiteSpace(approved) || check.DeploymentVerified != false || check.Readiness != "offline" ||
                    !Guid.TryParseExact(listener, "N", out var listenerId) || listenerId == Guid.Empty)
                    throw new ChannelProblem("无法核实修复目标或会话，请重新预检。");
                await ChannelConfirmAsync("修复本机通道代理", $"{ChannelLabel(c)} · {approved} · 端口 {c.AgentPort}。{check.Payload}。{check.Logon}。将部署独立代理和登录任务。", "修复并复查");
                CheckTarget();
                if (Current?.Agents?.SingleOrDefault(a => a.Channel == c.Id) is not { Readiness: "offline", Online: false })
                    throw new ChannelProblem("代理状态已变化，请重新预检。");
                await ChannelSendAsync(view, new("repair-agent", Guid.NewGuid(), view.Revision, Enabled: true, Channel: c.Id, Version: view.Profile.Version, Instance: token));
                CheckTarget();
                check = (await ChannelSendAsync(view, inspect)).Inspection;
                CheckTarget();
                if (check?.Channel != c.Id || check.Confirmation != null || check.DeploymentVerified != true || check.ListenerId != listener)
                    throw new ChannelProblem("修复后未能核实同一目标的登录任务和代理文件，已停止连接。");
            }
            if (check.Readiness is not ("ready" or "offline")) throw new ChannelProblem("代理或会话身份尚未就绪，请核对通道状态。");
            if (!connect && check.DeploymentVerified != true)
                throw new ChannelProblem($"独立代理部署尚未核实。{check.Payload}。{check.Logon}。请核对修复授权和离线状态。");
            ChannelMessage(check.Payload + "。" + check.Logon);
            if (connect && check.DeploymentVerified != true)
                await ChannelConfirmAsync("核对代理检查结果", $"{ChannelLabel(c)}。{check.Payload}。{check.Logon}。仅连接画面？", "继续连接");
        }
        if (!connect) return;
        CheckTarget();
        await ConnectGraphicsAsync(c.Id);
    }
    private async Task ChannelUninstallAsync()
    {
        var view = ChannelBasis(); var c = ChannelSaved(view);
        await ChannelApplyAsync(view, c.Id, new("remove-agent"), $"卸载 {ChannelLabel(c)} 已核实的独立代理副本和登录任务？不会修改其他通道。");
        ChannelMessage("已卸载当前通道的独立代理和登录任务。");
    }
}
