using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Configuration;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal readonly record struct SettingsProxyModeResult(bool Saved, string ActualMode, string ActualUrl);
    internal readonly record struct SettingsProxyAddressResult(bool Saved, string ActualUrl, string Status, bool? CredentialConfirmed);

    internal SettingsProxyModeResult ApplySettingsProxyMode(string requested, string correlation)
    {
        var mode = UpdateProxyModes.Normalize(requested);
        var saved = true;
        if (Config.UpdateProxyMode != mode)
        {
            saved = TrySaveUpdateProxyMode(mode, correlation);
            if (saved) AppendLog($"网络代理已切换为「{UpdateProxyModes.Label(mode)}」。");
            // Existing clients must not survive a mode change attempt.
            UpdateService.InvalidateClients();
        }
        return new(saved, Config.UpdateProxyMode, Config.UpdateProxyUrl);
    }

    internal SettingsProxyAddressResult ApplySettingsProxyAddress(string typed, string correlation)
    {
        var plan = SettingsNetworkCommands.PrepareProxyAddress(typed, correlation);
        var changed = Config.UpdateProxyUrl != plan.Stored;
        if (changed && !TrySaveUpdateProxyUrl(plan.Stored, correlation))
        {
            // The prior real address remains authoritative. Do not modify the shared
            // Windows Credential Manager key when the corresponding config write failed.
            UpdateService.InvalidateClients();
            FailureLog.Write("settings.proxy-address-not-saved", correlation: correlation);
            return new(false, Config.UpdateProxyUrl, $"代理地址暂未保存到配置。诊断编号 {correlation}。", null);
        }
        var (status, secretTouched, credentialConfirmed) = plan.ApplyCredential(correlation);
        // Password-only changes also invalidate the network cache. A failed credential
        // attempt may have changed the external store; rebuild instead of using stale credentials.
        if (changed || secretTouched) UpdateService.InvalidateClients();
        if (changed || secretTouched || credentialConfirmed == false) AppendLog("网络代理：" + status);
        return new(true, Config.UpdateProxyUrl, status, credentialConfirmed);
    }
}
