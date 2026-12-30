using System;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Configuration;

/// <summary>Explicit network settings actions. Parsed credential values are not returned to the UI.</summary>
internal static class SettingsNetworkCommands
{
    internal sealed class ProxyAddressPlan
    {
        private readonly ProxyAddress? _address;
        private readonly string _status;
        private readonly bool _clearAuthentication;

        internal ProxyAddressPlan(string stored, string status, ProxyAddress? address = null, bool clearAuthentication = false)
        {
            Stored = stored;
            _status = status;
            _address = address;
            _clearAuthentication = clearAuthentication;
        }

        internal string Stored { get; }

        // Only called after the sanitized address has been saved. An unsuccessful
        // credential operation is not proof of the current Windows secret's value.
        internal (string Status, bool SecretTouched, bool? CredentialConfirmed) ApplyCredential(string correlation)
        {
            if (_clearAuthentication)
            {
                var presence = UpdateProxySecretStore.ReadPresence(correlation);
                if (presence == CredentialReadStatus.Missing) return (_status, false, true);
                if (presence == CredentialReadStatus.Failed)
                    return ($"{_status} Windows 中的旧代理密码状态未确认。诊断编号 {correlation}。", false, false);
                if (UpdateProxySecretStore.Clear(correlation)) return (_status, true, true);
                return ($"{_status} Windows 中的旧代理密码未能删除。诊断编号 {correlation}。", true, false);
            }
            if (_address is not { } address) return (_status, false, null);
            if (address.Password.Length > 0 && !UpdateProxySecretStore.Save(address.User, address.Password, correlation))
            {
                FailureLog.Write("settings.proxy-credential-save", correlation: correlation);
                return ($"代理地址已保存，但密码写不进 Windows 凭据管理器，旧凭据状态未确认。诊断编号 {correlation}。", true, false);
            }
            var tail = address.Password.Length > 0 ? "密码已存进 Windows 凭据管理器" : "密码沿用上次保存的那份";
            return ($"已保存代理 {address.Authority}（用户 {address.User}，{tail}）。", address.Password.Length > 0,
                address.Password.Length > 0 ? true : null);
        }
    }

    internal static ProxyAddressPlan PrepareProxyAddress(string typed, string correlation)
    {
        if (typed.Length == 0)
            return new(string.Empty, "地址已清空 —— 自定义代理不再使用，请求直连。", clearAuthentication: true);
        if (!UpdateProxyModes.TryParse(typed, out var address))
        {
            FailureLog.Write("settings.proxy-address-invalid", correlation: correlation, level: FailureLog.Level.Warning);
            // Preserve the existing invalid-address editing behavior without logging the input.
            return new(typed, "地址解析不出来：这次请求会退回系统代理，请检查协议与端口。");
        }
        return !address.HasUser
            ? new(address.StoredText, $"已保存代理 {address.Authority}（不使用认证）。", clearAuthentication: true)
            : new(address.StoredText, string.Empty, address);
    }

    internal static Task<string> ReadGitHubTokenStatusAsync(string correlation) =>
        Task.Run(() => GitHubTokenStore.Default.DescribeState(correlation));

    internal enum GitHubVerificationStatus { Valid, Unverified, RejectedCleared, RejectedSuperseded, RejectedRetained, Failed }
    internal readonly record struct GitHubVerificationResult(GitHubVerificationStatus Status, string Message);

    // The opaque save handle owns the exact credential/revision used by the existing
    // GitHub-only probe and compare-remove operation; the UI cannot retrieve the token.
    internal sealed class GitHubVerification
    {
        private readonly GitHubTokenStore _store;
        private readonly GitHubTokenStore.SavedToken _saved;
        private readonly string _correlation;
        internal GitHubVerification(GitHubTokenStore store, GitHubTokenStore.SavedToken saved, string correlation)
        {
            _store = store;
            _saved = saved;
            _correlation = correlation;
        }

        internal async Task<GitHubVerificationResult> VerifyAsync(UpdateNetworkSettings network)
        {
            var stage = "settings.github-token-verify";
            try
            {
                var (state, message) = await GitHubTokenProbeRunner.ProbeAsync(UpdateService.NetworkClient(network), _saved, _correlation).ConfigureAwait(false);
                if (state != GitHubTokenProbe.Invalid)
                    return new(state == GitHubTokenProbe.Valid ? GitHubVerificationStatus.Valid : GitHubVerificationStatus.Unverified, message);
                stage = "settings.github-token-remove-rejected";
                var removal = _store.RemoveRejected(_saved, _correlation);
                return new(removal switch
                {
                    GitHubTokenStore.RejectedTokenRemoval.Cleared => GitHubVerificationStatus.RejectedCleared,
                    GitHubTokenStore.RejectedTokenRemoval.Superseded => GitHubVerificationStatus.RejectedSuperseded,
                    _ => GitHubVerificationStatus.RejectedRetained,
                }, message);
            }
            catch (Exception error)
            {
                FailureLog.Write(stage, error, _correlation);
                return new(GitHubVerificationStatus.Failed, string.Empty);
            }
        }
    }

    internal static (GitHubVerification? Verification, string Error) BeginGitHubTokenSave(string typed, string correlation)
    {
        var store = GitHubTokenStore.Default;
        var (saved, message) = store.Save(typed, correlation);
        return saved is null ? (null, message) : (new GitHubVerification(store, saved, correlation), string.Empty);
    }

    internal static bool ClearGitHubToken(string correlation) => GitHubTokenStore.Default.Clear(correlation);
}
