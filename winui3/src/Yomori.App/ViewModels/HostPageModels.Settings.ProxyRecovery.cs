using Yomori.Contracts;
using Yomori.Models;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    async Task<string?> ISettingsPage.CheckProxyRecoveryAsync(Func<string, Task<bool>> confirm)
    {
        const string retry = "未能核对上次更改。请检查后台连接、配置目录权限和 Windows 凭据管理器，再重新核对。";
        if (!_session.Connected || Current is not { Profile: { } profile } basis) return retry;
        try
        {
            // Available during unrelated pending operations as well. The paired Host accepts only
            // this exact read shape, before any blocked writer or config-version checks on disk.
            var reply = await _session.SendForEpochAsync(new Command("settings-usage", Target: "proxy-recovery",
                Revision: basis.Revision, Version: profile.Version), basis.Position.Epoch);
            if (reply.Error != null || !_session.Connected || Current?.Position.Epoch != basis.Position.Epoch) return retry;
            var action = reply.ObjectId;
            string message;
            switch (action)
            {
                case "clean": return "没有待处理的代理更改。此核对不会测试网络连接。";
                case "missing": return "代理恢复记录已移走。请先核对配置和系统凭据，恢复原记录后再试。";
                case "isolated": return "上次记录已隔离。更新和下载仍暂停，请另选「重新设置代理」并确认。";
                case "pause-unavailable": return "暂停标记或隔离原件无法核实。请保留文件并用原 Windows 账户核对，联网继续暂停。";
                case "invalid": message = "恢复记录损坏或不属于当前数据目录。请先核实原账户和备份。"; break;
                case "conflict": message = "配置文件或系统凭据已另有变化，无法自动还原。"; break;
                case "resume-isolation": message = "上次隔离中断，已暂停联网。"; break;
                case "rollback": message = "地址已写入，系统凭据仍为原值。确认后仅还原本次地址更改。"; break;
                case "applied": message = "地址与系统凭据均符合本次更改。确认后仅结束核对。"; break;
                case "unchanged": message = "地址与系统凭据均符合更改前的状态。确认后仅结束核对。"; break;
                default: return retry;
            }
            if (!SettingsSame(basis) || _session.HasPending || basis.Active != null || basis.Unresolved.HasValue)
                return message + "请先处理其他未决操作，等待后台空闲后重新核对。";
            bool isolate = action is "invalid" or "conflict" or "resume-isolation";
            bool cancelled = false;
            var result = await ConfirmSettingsRequestAsync(basis, isolate ? "proxy-isolate" : "proxy-recovery", action, async () =>
            {
                cancelled = !await confirm(message + (isolate ?
                    "确认将原记录移入隔离区？现有配置和 Windows 凭据保持原样。更新、下载等请求在重启后仍会暂停，需另行确认重设。" :
                    "不会写入或删除 Windows 凭据。若状态发生变化，后台将停止恢复。"));
                return !cancelled;
            });
            if (cancelled) return null;
            if (result?.ObjectId != (isolate ? "isolated" : action)) return "恢复尚未确认。请先重新核对代理更改，避免重复保存。";
            await _session.RefreshAsync();
            if (!_session.Connected || Current?.Position.Epoch != basis.Position.Epoch) return retry;
            if (isolate) return "原记录已隔离，未更改地址和凭据。若配置文件已由外部修改，请先退出全部并重新打开。选择「重新设置代理」后再单独确认联网方式。";
            return action == "rollback" ? "已还原原代理地址并核对系统凭据。" : "已核对代理设置并结束恢复。";
        }
        catch
        {
            if (!_detached && SettingsSame(basis))
                FailureLog.Write("settings.recovery-check", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return retry;
        }
    }

    async Task<string?> ISettingsPage.ResetProxyAsync(Func<Task<(bool Accepted, string? Value)>> input,
        Func<string, Task<bool>> confirm)
    {
        const string retry = "未核实重设结果。请先核对上次代理更改，勿重复提交。";
        if (Current is not { Active: null, Unresolved: null, Profile.Preferences: { } prefs } basis ||
            !SettingsSame(basis) || _session.HasPending) return "请先处理未决操作，等待后台空闲。";
        try
        {
            var status = await SettingsRequestAsync(basis, new("settings-usage", Target: "proxy-recovery"));
            if (status?.ObjectId != "isolated" || !SettingsSame(basis))
                return "请先核对上次代理更改。仅在原记录已隔离后才能重设。";
            var (accepted, value) = await input();
            if (!accepted) return null;
            string expected = "";
            var change = "清空自定义代理地址并清除当前后台的代理认证";
            if (value != null)
            {
                if (value.Length is 0 or > 1280 || value.Any(char.IsControl) ||
                    !UpdateProxyModes.TryParse(value, out var address) || address.HasUser != (address.Password.Length != 0) ||
                    address.Address.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5") ||
                    address.User.Any(char.IsControl) || address.Password.Any(char.IsControl))
                    return "请输入完整的地址。需要认证时请同时填写用户名和密码。";
                expected = address.Authority;
                change = address.HasUser ? "替换自定义代理地址和 Windows 代理认证" : "替换自定义代理地址并清除原代理认证";
            }
            var route = prefs.UpdateProxyMode switch
            {
                UpdateProxyModes.Custom when value != null => "使用刚输入的自定义代理",
                UpdateProxyModes.Custom or UpdateProxyModes.None => "按当前设置直接联网，不使用代理",
                _ => "跟随系统代理设置联网"
            };
            bool cancelled = false;
            var result = await ConfirmSettingsRequestAsync(basis, "proxy-reset", value, async () =>
            {
                cancelled = !await confirm($"确认{change}？这会替换当前值，包括外部更改。双端核对成功后将{route}。隔离原件保留。");
                return !cancelled;
            });
            if (cancelled) return null;
            if (result?.ObjectId != "reset") return retry;
            await _session.RefreshAsync();
            if (!SettingsOnline || Current is not { } now || now.Position.Epoch != basis.Position.Epoch ||
                now.Profile?.Preferences?.UpdateProxyUrl != expected || now.Profile.Preferences.UpdateProxyMode != prefs.UpdateProxyMode ||
                (await SettingsRequestAsync(now, new("settings-usage", Target: "proxy-recovery")))?.ObjectId != "clean") return retry;
            return "已核实重设结果，恢复联网。原记录仍保存在隔离区。";
        }
        catch
        {
            if (!_detached && SettingsSame(basis))
                FailureLog.Write("settings.proxy-reset", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return retry;
        }
    }
}
