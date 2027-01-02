using System.Diagnostics;
using System.Text.Json;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed class HostMirrorCredentials(ISettingsPage page)
{
    internal Task<bool?> ConfiguredAsync() => page.CredentialStatusAsync("mirror");
    internal Task<bool> SaveAsync(string value, Func<Task<bool>> confirm) => page.ChangeCredentialAsync("mirror", value, confirm);
    internal Task<bool> ClearAsync(Func<Task<bool>> confirm) => page.ChangeCredentialAsync("mirror", null, confirm);
}

internal sealed partial class HostPageModels
{
    IReadOnlyList<KeyValuePair<string,string>> IUpdateSettings.UpdateChannelItems => UpdateChannels.Items;
    IReadOnlyList<KeyValuePair<string,string>> IUpdateSettings.UpdateCheckModeItems => UpdateCheckModes.Items;
    IReadOnlyList<KeyValuePair<string,string>> IUpdateSettings.UpdateProxyModeItems => UpdateProxyModes.Items;
    UpdateNetworkSettings IUpdateSettings.CaptureUpdateNetworkSettings() => new(
        Current?.Profile?.Preferences?.UpdateProxyMode ?? UpdateProxyModes.System, Current?.Profile?.Preferences?.UpdateProxyUrl ?? "");
    Task<bool> IUpdateSettings.TrySaveUpdateChannelAsync(string channel, string correlation) => SavePreferenceAsync("update-channel", channel);
    Task<bool> IUpdateSettings.TrySaveUpdateCheckModeAsync(string mode, string correlation) => SavePreferenceAsync("update-check-mode", mode);
    async Task<SettingsProxyModeResult> IUpdateSettings.ApplySettingsProxyModeAsync(string requested, string correlation)
    {
        bool ok = await SavePreferenceAsync("update-proxy-mode", requested);
        var state = SettingsPageModel.CaptureSettingsUiSnapshot();
        return new(ok && state.UpdateProxyMode == requested, state.UpdateProxyMode, state.UpdateProxyUrl);
    }
    async Task<SettingsProxyAddressResult> IUpdateSettings.ApplySettingsProxyAddressAsync(string typed, Func<Task<bool>> confirm)
    {
        var original = SettingsPageModel.CaptureSettingsUiSnapshot().UpdateProxyUrl;
        if (typed == original) return new(true, original, "", null);
        if (typed != "" && (!UpdateProxyModes.TryParse(typed, out var parsed) || parsed.HasUser || parsed.Password.Length != 0))
            return new(false, original, "请输入代理服务器地址，认证信息需要单独确认。", false);
        var address = UpdateProxyModes.TryParse(typed, out var proxy) ? proxy.Authority : "";
        bool ok = await SettingsPageModel.ChangeCredentialAsync("proxy", address.Length == 0 ? null : address, confirm);
        var actual = SettingsPageModel.CaptureSettingsUiSnapshot().UpdateProxyUrl;
        ok &= actual == address;
        return new(ok, actual, ok ? "已更新代理地址，不使用认证。" : "未确认代理地址和认证状态，请核对后再试。", ok);
    }
    async Task<bool> ISettingsPage.CheckUpdateAsync(Guid? download)
    {
        if (Current is not { } now || download.HasValue && (now.Package is not { Project: null, Phase: "update-ready" } ready ||
            ready.Operation != download || download.Value == Guid.Empty)) return false;
        return await SendSettingsAsync(now, new(download.HasValue ? "update-download" : "update-check", Guid.NewGuid(),
            now.Revision, Enabled: true, Instance: download ?? default, Version: now.Profile?.Version));
    }

    private async Task<Reply?> SettingsRequestAsync(Snapshot basis, Command command, CancellationToken ct = default)
    {
        if (!SettingsSame(basis) || _session.HasPending) return null;
        try
        {
            var reply = await _session.SendForEpochAsync(command with { Revision = basis.Revision, Version = basis.Profile!.Version },
                basis.Position.Epoch, ct);
            if (reply.Error == null && _session.Connected && Current?.Position.Epoch == basis.Position.Epoch) return reply;
        }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested && !_detached && SettingsSame(basis))
                FailureLog.Write("settings.request", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            /* Never include credential, path, transport or storage details. */
        }
        return null;
    }

    async Task<bool?> ISettingsPage.CredentialStatusAsync(string target)
    {
        if (Current is not { } now) return null;
        return (await SettingsRequestAsync(now, new("settings-usage", Target: target)))?.ObjectId switch
        { "configured" => true, "empty" => false, _ => null };
    }
    async Task<string> ISettingsPage.ChangeGitHubTokenAsync(string? value, Func<Task<bool>> confirm)
    {
        if (Current is not { } now) return "请先连接后台。";
        if (value != null && (string.IsNullOrWhiteSpace(value) || value.Length > 1280 || value.Any(char.IsControl)))
            return "请输入有效的 GitHub 令牌。";
        var result = await ConfirmSettingsRequestAsync(now, "github", value, confirm);
        return result?.ObjectId switch
        {
            "verified" => "已保存并验证 GitHub 令牌。",
            "unverified" => "已保存，暂时无法验证令牌，稍后可重新验证。",
            "cleared" => "已清除 GitHub 令牌。",
            "rejected" => "GitHub 已拒绝本次令牌，已清除。",
            "superseded" => "令牌已变更，未清除新的凭据。请重新核对。",
            "clear-failed" => "GitHub 已拒绝本次令牌，未确认清除，请核对凭据状态。",
            _ => "未确认更改，请核对后台连接和凭据状态。"
        };
    }

    async Task<bool> ISettingsPage.ChangeCredentialAsync(string target, string? value, Func<Task<bool>> confirm)
    {
        if (target is not ("mirror" or "proxy") || Current is not { } now || value != null && (string.IsNullOrWhiteSpace(value) || value.Length > 1280 || value.Any(char.IsControl)))
            return false;
        var result = await ConfirmSettingsRequestAsync(now, target, value, confirm);
        if (result == null) return false;
        if (target == "proxy")
        {
            var expected = UpdateProxyModes.TryParse(value, out var proxy) ? proxy.Authority : "";
            try
            {
                await _session.RefreshAsync();
                return SettingsOnline && Current?.Position.Epoch == now.Position.Epoch &&
                    Current.Profile?.Preferences?.UpdateProxyUrl == expected;
            }
            catch
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.settings.credential-refresh.8dc1aef9", handledRoute: true);
                return false;
            }
        }
        return await SettingsPageModel.CredentialStatusAsync(target) == (value != null);
    }
    private async Task<Reply?> ConfirmSettingsRequestAsync(Snapshot now, string target, string? value, Func<Task<bool>> confirm)
    {
        bool mirror = target == "mirror";
        bool save = value != null;
        var prompt = await SettingsRequestAsync(now, mirror ? new("mirror-credential-prompt") :
            new("settings-credential-prompt", Target: target, Enabled: save));
        if (!Guid.TryParseExact(prompt?.ObjectId, "N", out var ticket) || ticket == Guid.Empty ||
            !SettingsSame(now) || !await confirm() || !SettingsSame(now)) return null;
        // No operation ID, no pending journal, no replay. Both messages are bound to the same epoch.
        return await SettingsRequestAsync(now, mirror ?
            new("mirror-credential", Instance: ticket, Enabled: save, MirrorCredential: value) :
            new("settings-credential", Target: target, Instance: ticket, Enabled: save, Name: value));
    }
    async Task ISettingsPage.OpenDirectoryAsync(string purpose)
    {
        if (Current is not { } now) return;
        var folder = (await SettingsRequestAsync(now, new("settings-directory", Target: purpose)))?.ObjectId;
        try
        {
            if (folder != null && System.IO.Path.IsPathFullyQualified(folder) && System.IO.Directory.Exists(folder))
            {
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
                return;
            }
        }
        catch
        {
            if (!_detached && SettingsSame(now))
                FailureLog.Write("settings.open-directory", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            /* No local path disclosure. */
        }
        Report("无法打开后台目录，请核对连接及目录权限。");
    }
    async Task ISettingsPage.ExportConfigAsync()
    {
        if (Current is not { } now) return;
        var result = await SettingsRequestAsync(now, new("settings-export"));
        Report(result?.ObjectId == "Yomori.preferences.json" ? "已导出到配置目录的 Yomori.preferences.json。" :
            "未确认导出，请核对目录中的 Yomori.preferences.json 和写入权限。已有同名文件不会覆盖。");
        if (result != null) await SettingsPageModel.OpenDirectoryAsync("config");
    }
    async Task ISettingsPage.ImportConfigAsync()
    {
        if (Current is not { } now) return;
        if (_session.HasDrafts) { Report("请先处理未保存的草稿，再导入偏好。"); return; }
        var digest = (await SettingsRequestAsync(now, new("settings-import")))?.ObjectId;
        if (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitUpper) || !SettingsSame(now))
        { Report("未能核对偏好，请检查后台状态和配置目录中的 Yomori.preferences.json。"); return; }
        if (!await Views.SettingsPage.ConfirmHostSettingsAsync("导入偏好设置？",
            "将替换外观、关闭方式、更新渠道和检查偏好、日志保留份数、连接超时、音频和图形设置。新版备份还会替换侧栏、通道信息栏宽度、单任务和通道通知。整轮通知、账户、凭据、授权与自动关机保持不变。导入前会保留偏好副本。")) return;
        if (_session.HasDrafts) { Report("检测到未保存的草稿，已停止导入。"); return; }
        var operation = Guid.NewGuid();
        if (await SendSettingsAsync(now, new("profile", operation, now.Revision, "settings-import", digest, Version: now.Profile!.Version)))
            Report($"已导入偏好设置。原偏好保存在配置目录的 Yomori.preferences.json.before-{operation:N}。");
    }
    async Task<string?> ISettingsPage.MaintenanceAsync(string action, string? value)
    {
        if (Current is not { } now) return null;
        if (action == "logs") return (await SettingsRequestAsync(now, new("settings-usage", Target: "logs")))?.ObjectId;
        var result = await ConfirmSettingsRequestAsync(now, action, value, () => action == "restore-registry"
            ? Views.SettingsPage.ConfirmHostSettingsAsync("授权后台还原所选备份？", "仅允许执行本次选择。远程桌面服务重启可能断开现有会话。")
            : Views.SettingsPage.ConfirmHostSettingsAsync(
            action == "model" ? "导入 GPU 日志模型？" : "清理旧日志？", action == "model" ?
            "后台将验证所选模型压缩包并替换模型组件。" : "仅清理后台原始日志中超过每个通道保留份数的部分，删除后无法恢复。"));
        if (result != null)
        {
            try { await _session.RefreshAsync(); }
            catch
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.settings.maintenance-refresh.0d3e143f", handledRoute: true);
                return null;
            }
        }
        return result?.ObjectId;
    }

    McpUiSnapshot IMcpSettings.CaptureMcpUiSnapshot()
    {
        var s = Current?.Profile?.Preferences;
        var active = Current?.Profile?.Policy?.Mcp is "read" or "write";
        var port = active ? s?.ListeningMcpPort ?? 0 : s?.McpPort ?? SettingsDefaults.McpPort;
        return new(active, !SettingsOnline, port, s?.WindowVideo == true, s?.WindowVideoFps ?? SettingsDefaults.McpWindowVideoFps,
            s?.UuSessionFixEnabled == true, SettingsOnline && active && port is >= 1024 and <= 65535 ? $"http://127.0.0.1:{port}/mcp/" : "");
    }
    private McpApplyResult SettingsMcpResult(bool ok) => new(ok, ok, ok, false, SettingsPageModel.CaptureMcpUiSnapshot(),
        ok ? "" : "后台未确认更改。请核对当前访问状态。");
    async Task<McpApplyResult> IMcpSettings.TryApplyMcpEnabledAsync(bool enabled, string correlation)
    {
        if (enabled) return SettingsMcpResult(await Views.SettingsPage.RequestHostPermissionsAsync(true));
        var interaction = _session.InteractionGeneration;
        if (Current is not { } now || !await Views.SettingsPage.ConfirmHostSettingsAsync("关闭本次 MCP 访问？",
            "后台将立即停止接收新的 MCP 请求，已经受理的任务继续执行。") || interaction != _session.InteractionGeneration) return SettingsMcpResult(false);
        return SettingsMcpResult(await RevokeMcpAsync(now, new("revoke-mcp", Target: "all", Enabled: false)) && Current?.Profile?.Policy?.Mcp == "off");
    }
    async Task<McpApplyResult> IMcpSettings.TryApplyMcpPortAsync(int port, string correlation) =>
        SettingsMcpResult(Current?.Profile?.Policy?.Mcp == "off" && await SavePreferenceAsync("mcp-port", port.ToString()) &&
            Current?.Profile?.Preferences?.McpPort == port && Current?.Profile?.Policy?.Mcp == "off");
    async Task<McpApplyResult> IMcpSettings.TryApplyMcpWindowVideoAsync(bool enabled, string correlation) =>
        SettingsMcpResult(await SavePreferenceAsync("mcp_window_video_enabled", enabled: enabled) &&
            Current?.Profile?.Preferences?.WindowVideo == enabled);
    async Task<McpApplyResult> IMcpSettings.TryApplyMcpWindowVideoFpsAsync(int fps, string correlation) =>
        SettingsMcpResult(fps is >= 1 and <= 60 &&
            await SavePreferenceAsync("video-fps", fps.ToString(System.Globalization.CultureInfo.InvariantCulture)) &&
            Current?.Profile?.Preferences?.WindowVideoFps == fps);
    Task<bool> ISettingsPage.LimitAccessAsync(bool revokeWrite, int seconds) => revokeWrite
        ? RevokeMcpAsync(Current, new("revoke-mcp", Target: "write", Enabled: false))
        : SendSettingsAsync(Current, new("limit-mcp", Seconds: seconds));

    private async Task<bool> RevokeMcpAsync(Snapshot? basis, Command command)
    {
        if (_detached || basis == null || !SettingsSame(basis)) return false;
        try
        {
            var target = _session.EmergencyFor(basis);
            var reply = await _session.SendEmergencyAsync(command, target);
            return !_detached && reply.Error == null && _session.Connected && Current?.Position.Epoch == basis.Position.Epoch;
        }
        catch (Exception)
        {
            if (!_detached && SettingsSame(basis))
                FailureLog.Write("settings.revoke", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
        }
    }

    async Task<bool> ISettingsPage.AuthorizeAsync(IReadOnlyCollection<string> grants, int port, string? token, CancellationToken consent)
    {
        bool CurrentReview() => !_detached && !consent.IsCancellationRequested && consent == _session.PermissionReview;
        if (!CurrentReview()) return false;
        var old = Current;
        if (old is not { Active: null, Unresolved: null, Maintenance: false, Profile.Policy: { Pending: 0, Viewers: 0 } } ||
            !SettingsSame(old) || _session.HasDrafts || _session.HasPending || old.Surfaces?.Length > 0 || old.Desktop?.Pid != null) return false;
        bool mcp = grants.Contains("--allow-mcp");
        if (mcp && (token is not { Length: >= 32 and <= 256 } || token.Any(c => c is < '!' or > '~') ||
            port != old.Profile.Preferences?.McpPort || port is < 1024 or > 65535)) return false;
        try
        {
            HostSession.ValidateGrants(grants.ToArray(), mcp ? new HostSession.McpGrant(port, token!) : null);
            string? approval = null;
            bool local = grants.Contains("--allow-local"), agent = grants.Contains("--allow-agent");
            if (local || agent)
            {
                var prompt = await SettingsRequestAsync(old, new("settings-credential-prompt", Target: "programs", Enabled: true), consent);
                if (!CurrentReview() || prompt?.ObjectId == null || JsonSerializer.Deserialize<ProgramOffer>(prompt.ObjectId) is not { } offer ||
                    offer.Ticket == Guid.Empty || !SettingsSame(old)) return false;
                var selected = await Views.SettingsPage.SelectProgramsAsync(offer, local, agent);
                if (!CurrentReview() || selected == null || !SettingsSame(old) || _session.HasDrafts || _session.HasPending) return false;
                var value = JsonSerializer.Serialize(new ProgramSelection(local, agent, selected));
                var accepted = await SettingsRequestAsync(old, new("settings-credential", Target: "programs", Enabled: true,
                    Instance: offer.Ticket, Name: value), consent);
                approval = offer.Ticket.ToString("N");
                if (!CurrentReview() || accepted?.ObjectId != approval || !SettingsSame(old)) return false;
            }
            if (!CurrentReview()) return false;
            await _session.ShutdownAsync(consent);
            if (!CurrentReview()) return false;
            using (HostSession.ForThisLaunch(approval))
            {
                if (mcp) await _session.StartWithMcpAsync(grants, port, token!, consent);
                else await _session.StartAsync(grants: grants, ct: consent);
            }
            if (!CurrentReview() || !SettingsOnline || Current is not { Profile.Policy: { } policy } now || now.Position.Epoch == old.Position.Epoch ||
                _session.LaunchedEpoch != now.Position.Epoch) return false;
            bool Has(string grant) => grants.Contains("--allow-" + grant);
            bool verified = now.AllowGraphics == Has("graphics") && now.AllowInput == Has("input") && now.CanRunLocal == Has("local") &&
                policy.AgentEnabled == Has("agent") && policy.DesktopEnabled == Has("desktop") && policy.Replay == Has("replay") &&
                policy.AgentReplay == Has("agent-replay") && policy.AgentRepair == Has("agent-repair") && policy.Shots == Has("shots") &&
                policy.SessionFinish == Has("session-finish") && policy.AutoConnect == Has("auto-connect") &&
                policy.Mcp == (Has("mcp-write") ? "write" : mcp ? "read" : "off") &&
                (!mcp || now.Profile.Preferences?.ListeningMcpPort == port);
            if (!verified || approval != null && (await SettingsRequestAsync(now, new("settings-usage", Target: "programs")))?.ObjectId != approval)
            {
                Report("重启后未能核对全部授权，请重新检查程序文件及后台权限。");
                return false;
            }
            if (!CurrentReview()) return false;
            RememberLanGrants(now, grants);
            return true;
        }
        catch
        {
            if (!consent.IsCancellationRequested && !_detached && _session.Connected && Current?.Position.Epoch == old.Position.Epoch)
                FailureLog.Write("settings.authorize", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Report("授权未确认，请核对后台状态。未自动恢复原授权。"); return false;
        }
    }
}
