using System.Diagnostics;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Services;
using Yomori.Models;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private sealed record SettingsPrompt(Guid Id, string Target, bool Save, int Peer, long Started,
        long Created, string Version, long Revision, WorkspaceConfiguration.ProxyApproval? Proxy,
        Guid RecoveryTicket, string? RecoveryState);
    private SettingsPrompt? _settingsPrompt;
    private Guid? _modelImport;

    private static bool IsSettingsRequest(Command? c) => c?.Method is "settings-directory" or "settings-usage" or
        "settings-credential-prompt" or "settings-credential" or "settings-export" or "settings-import";

    private async Task<Reply> SettingsRequestAsync(Request request, int peer, CancellationToken wait)
    {
        await _gate.WaitAsync(wait);
        bool applying = false;
        try
        {
            var c = request.Command;
            var id = request.Id;
            Reply Refuse() => Failure(id, "denied", "settings", "设置操作未获确认。", "请检查后台状态并重新确认。");
            if (id == Guid.Empty || peer <= 0 || c.Version != _config.Version || c.Revision != _calendar.Revision ||
                request.Epoch != Epoch || ShuttingDown)
                return Refuse();
            using var frontend = Process.GetProcessById(peer);
            var paired = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Yomori.exe"));
            if (!string.Equals(frontend.MainModule?.FileName, paired, StringComparison.OrdinalIgnoreCase) || frontend.HasExited)
                return Refuse();
            var started = frontend.StartTime.ToFileTimeUtc();
            var expected = new Command(c.Method, Revision: c.Revision, Target: c.Target, Version: c.Version);
            if (c.Target == "proxy-recovery" && c.Method == "settings-usage" && c == expected)
                return new(id, Position, ObjectId: _config.InspectProxyRecovery(out _));
            if (_maintenance || _blocked || _repairOperation.HasValue || _inputOperation.HasValue) return Refuse();
            if (c.Target == "scheduled-plans")
                return PlanSettings(id, c, expected, peer, started, wait, ref applying);
            if (c == expected && c.Method == "settings-usage" && c.Target == "logs")
                return await ReadSettingsLogUsageAsync(request, peer, started, paired, wait);
            if (c.Target is not ("proxy-recovery" or "proxy-isolate")) _config.CheckCurrent();
            if (c == expected && c.Method == "settings-directory")
            {
                var path = c.Target switch
                {
                    "config" => _workspace.Root,
                    "logs" or "stats" => Path.Combine(_workspace.Root, "logs"),
                    "updates" => Path.Combine(_workspace.Root, "updates"),
                    _ => null
                };
                if (path == null || !Directory.Exists(path)) return Refuse();
                for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent) Workspace.CheckPath(dir.FullName);
                return new(id, Position, ObjectId: path);
            }
            if (c.Target == "programs")
            {
                if (c == expected && c.Method == "settings-usage") return new(id, Position, ObjectId: _verifiedPrograms);
                if (_active.HasValue || _packages.Busy || !c.Enabled.GetValueOrDefault()) return Refuse();
                using var programPin = _config.PinCurrent();
                if (c.Method == "settings-credential-prompt" && c == (expected with { Enabled = true }))
                    return OfferPrograms(id, peer, started, wait);
                if (c.Method == "settings-credential" && c == (expected with { Enabled = true, Name = c.Name, Instance = c.Instance }) &&
                    c.Name is { Length: > 0 and <= 4096 }) return ConfirmPrograms(id, c, peer, started, wait);
                return Refuse();
            }
            if (c == expected && c.Method == "settings-usage")
            {
                using var pin = _config.PinCurrent();
                var result = c.Target switch
                {
                    "mirror" => SettingsCredentialStatus("MirrorChyan/CDK"),
                    "github" => SettingsCredentialStatus("GitHub/ApiToken"),
                    _ => null
                };
                return result == null ? Refuse() : new(id, Position, ObjectId: result);
            }
            if (_active.HasValue || _packages.Busy) return Busy(id);
            if (c == expected && c.Target == null && c.Method is "settings-export" or "settings-import")
            {
                using var pin = _config.PinCurrent();
                try { return new(id, Position, ObjectId: _config.SettingsBackup(c.Method == "settings-export")); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
                {
                    return Failure(id, "settings-file", "settings", "偏好文件未通过检查或无法写入。", "请核对偏好文件和配置目录权限。");
                }
            }
            if (c.Target is not ("github" or "proxy" or "proxy-recovery" or "proxy-isolate" or "proxy-reset" or "model" or "prune" or "password-policy" or "restore-registry") ||
                !c.Enabled.HasValue) return Refuse();
            if (c.Target == "model" && (_modelImport.HasValue || ShutdownPending || _autoExit.HasValue)) return Busy(id);
            expected = expected with { Enabled = c.Enabled };
            if (c.Method == "settings-credential-prompt" && c == expected)
            {
                var ticket = Guid.NewGuid();
                if (c.Target == "proxy-isolate" && c.Enabled != true) return Refuse();
                var proxy = c.Target switch
                {
                    "proxy" => _config.PrepareProxyEdit(ticket),
                    "proxy-isolate" => _config.PrepareProxyIsolation(ticket, reset: false),
                    "proxy-reset" => _config.PrepareProxyIsolation(ticket, reset: true),
                    _ => null
                };
                Guid recovery = Guid.Empty;
                var state = c.Target == "proxy-recovery" ? _config.InspectProxyRecovery(out recovery) : null;
                if (c.Target == "proxy-recovery" && (c.Enabled != true || recovery == Guid.Empty)) return Refuse();
                _settingsPrompt = new(ticket, c.Target, c.Enabled.Value, peer, started, _clock.GetTimestamp(), _config.Version,
                    c.Revision, proxy, recovery, state);
                return new(id, Position, ObjectId: ticket.ToString("N"));
            }
            if (c.Method != "settings-credential" || c != (expected with { Name = c.Name, Instance = c.Instance }) ||
                _settingsPrompt is not { } approval || approval.Id != c.Instance || approval.Target != c.Target ||
                approval.Save != c.Enabled || approval.Peer != peer || approval.Started != started) return Refuse();
            _settingsPrompt = null;
            if (approval.Version != _config.Version || approval.Revision != c.Revision ||
                _clock.GetElapsedTime(approval.Created) >= TimeSpan.FromSeconds(60) || frontend.HasExited) return Refuse();
            wait.ThrowIfCancellationRequested();
            var value = c.Name;
            bool save = c.Enabled.Value;
            if (save ? string.IsNullOrWhiteSpace(value) || value.Length > 1280 || value.Any(char.IsControl) : value != null) return Refuse();
            string correlation = id.ToString("N");
            if (c.Target == "restore-registry" && save && _surfaces.Count == 0 && _window == null &&
                _powerRequest == null && _connectionRequest == null && !_readingReplay &&
                RdpTransactionStore.ReadCatalog().Items.Any(item => item.Id == value))
            {
                using var pin = _config.PinCurrent();
                applying = true;
                var result = await RdpUnlockService.RestoreRegistryAsync(value, cancellationToken: wait);
                return new(id, Position, ObjectId: result.Success ? "已完成还原，请重新检测并验证登录。" : "还原未全部成功，请核对诊断结果。");
            }
            if (c.Target == "prune" && save && int.TryParse(value, out int keep) &&
                keep is >= 1 and <= 365 && keep == _config.Preferences.ExternalLogKeepFiles)
            {
                using var pin = _config.PinCurrent();
                applying = true;
                return new(id, Position, ObjectId: SettingsLogUsage(keep));
            }
            if (c.Target == "password-policy" && (value == "enable" || value == null))
            {
                applying = true;
                if (!ApplySettingsPasswordPolicy(save, correlation)) return Refuse();
                Changed("settings", null);
                return new(id, Position);
            }
            if (c.Target == "proxy-recovery")
            {
                if (!save || value == null || value != approval.RecoveryState || approval.RecoveryTicket == Guid.Empty) return Refuse();
                applying = true;
                var resolved = _config.ConfirmProxyRecovery(approval.RecoveryTicket, value);
                Changed("settings", null);
                return new(id, Position, ObjectId: resolved);
            }
            if (c.Target == "proxy-isolate")
            {
                if (!save || value is not ("conflict" or "invalid" or "resume-isolation") || approval.Proxy == null)
                    return Refuse();
                applying = true;
                _config.IsolateProxy(approval.Proxy, value);
                Changed("settings", null);
                return new(id, Position, ObjectId: "isolated");
            }
            if (c.Target is "proxy" or "proxy-reset")
            {
                ProxyAddress? address = null;
                if (save)
                {
                    if (!UpdateProxyModes.TryParse(value, out var endpoint) || endpoint.User.Any(char.IsControl) ||
                        endpoint.Password.Any(char.IsControl) || endpoint.HasUser != (endpoint.Password.Length > 0)) return Refuse();
                    if (c.Target == "proxy-reset" && endpoint.Address.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5"))
                        return Refuse();
                    address = endpoint;
                }
                applying = true;
                if (approval.Proxy == null || !_config.SaveProxyAddress(address, correlation, approval.Proxy)) return Refuse();
                Changed("settings", null);
                return new(id, Position, ObjectId: c.Target == "proxy-reset" ? "reset" : null);
            }
            if (c.Target == "github")
            {
                applying = true;
                var store = GitHubTokenStore.Default;
                GitHubTokenStore.SavedToken saved;
                System.Net.Http.HttpClient client;
                using (var pin = _config.PinCurrent())
                {
                    if (!save) return store.Clear(correlation) && SettingsCredentialStatus("GitHub/ApiToken") == "empty"
                        ? new(id, Position, ObjectId: "cleared") : Refuse();
                    if (store.Save(value!, correlation).Saved is not { } snapshot) return Refuse();
                    saved = snapshot;
                    try { client = _config.SettingsProbeClient(); }
                    catch { return new(id, Position, ObjectId: "unverified"); }
                }
                // The network round trip must not block scheduling or the local pipe. The saved revision
                // protects a later replacement even if its value is identical to the rejected one.
                GitHubTokenProbe state;
                _gate.Release();
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(wait);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    (state, _) = await GitHubTokenProbeRunner.ProbeAsync(client, saved, correlation, timeout.Token);
                }
                catch { state = GitHubTokenProbe.Unverified; }
                finally { await _gate.WaitAsync(CancellationToken.None); }
                if (state != GitHubTokenProbe.Invalid)
                {
                    if (store.Read(correlation) != saved.Value) return Refuse();
                    return new(id, Position, ObjectId: state == GitHubTokenProbe.Valid ? "verified" : "unverified");
                }
                var removed = store.RemoveRejected(saved, correlation);
                return new(id, Position, ObjectId: removed switch
                {
                    GitHubTokenStore.RejectedTokenRemoval.Cleared => "rejected",
                    GitHubTokenStore.RejectedTokenRemoval.Superseded => "superseded",
                    _ => "clear-failed"
                });
            }
            if (c.Target == "model" && save && Path.IsPathFullyQualified(value!) && !value!.StartsWith('\\') &&
                Path.GetExtension(value).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                Workspace.CheckPath(value);
                var sequence = _sequence;
                bool CurrentImport() => _modelImport == approval.Id && _sequence == sequence && _settingsPrompt == null &&
                    request.Epoch == Epoch && approval.Version == _config.Version && approval.Revision == _calendar.Revision &&
                    !ShuttingDown && !ShutdownPending && !_autoExit.HasValue && !_maintenance && !_blocked &&
                    !_active.HasValue && _owner.ActiveBatch == null && !_packages.Busy && !_repairOperation.HasValue &&
                    !_inputOperation.HasValue && !frontend.HasExited && !wait.IsCancellationRequested &&
                    _clock.GetElapsedTime(approval.Created) < TimeSpan.FromSeconds(60);

                _modelImport = approval.Id;
                TaskLogModelPackage.PreparedImport? prepared = null;
                try
                {
                    // Never queue for the importer, verify an archive or wait for a worker under the host gate.
                    _gate.Release();
                    try { prepared = await TaskLogModelPackage.PrepareImportAsync(value, wait); }
                    finally { await _gate.WaitAsync(CancellationToken.None); }
                    if (!CurrentImport()) return Refuse();
                    _config.CheckCurrent();
                    if (!CurrentImport()) return Refuse();
                    var stopping = prepared.SuspendAsync();
                    _gate.Release();
                    // Cancellation forbids publication, but does not stop the worker's shutdown task.
                    // Observe its actual completion before resuming the model or allowing exit.
                    try { await stopping; }
                    finally { await _gate.WaitAsync(CancellationToken.None); }

                    if (!CurrentImport()) return Refuse();
                    using var pin = _config.PinCurrent();
                    if (!CurrentImport()) return Refuse();
                    wait.ThrowIfCancellationRequested();
                    applying = true;
                    prepared.Commit(wait);
                    Changed("settings", null);
                    return new(id, Position, ObjectId: "GPU 日志模型");
                }
                finally
                {
                    // Keep exit protection until this request has released its import and staging files.
                    _gate.Release();
                    try { prepared?.Dispose(); }
                    finally
                    {
                        await _gate.WaitAsync(CancellationToken.None);
                        if (_modelImport == approval.Id) _modelImport = null;
                    }
                }
            }
            return Refuse();
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested && !applying) { throw; }
        catch (Exception)
        {
            // This boundary handles secrets and paths. Do not forward exceptions, even in diagnostics.
            if (request.Command.Target is "proxy" or "proxy-recovery" or "proxy-isolate" or "proxy-reset")
                return Failure(request.Id, "proxy-recovery", "settings", "未能核实代理设置。", "请在网络代理处核对上次更改。", applying);
            return Failure(request.Id, "settings", "settings", "未能核实本次设置操作。", "请检查后台及存储状态。", applying);
        }
        finally { _gate.Release(); }
    }

    private string? SettingsCredentialStatus(string suffix)
    {
        var id = Guid.ParseExact(Path.GetFileName(_workspace.Root), "N");
        var (state, value) = RdpCredentialStore.ReadSecretWithStatus($"Yomori/HostWorkspaces/{id:N}/{suffix}");
        return state switch
        {
            CredentialReadStatus.Found when !string.IsNullOrWhiteSpace(value) => "configured",
            CredentialReadStatus.Missing => "empty",
            _ => null
        };
    }

    private bool ApplySettingsPasswordPolicy(bool enabled, string correlation)
    {
        var accounts = LocalUserPasswordPolicy.CollectChannelAccounts(_config.SettingsAccounts(), Environment.MachineName);
        var before = accounts.ToDictionary(a => a, LocalUserPasswordPolicy.Inspect, StringComparer.OrdinalIgnoreCase);
        if (before.Any(pair => !pair.Value.Ok)) return false;
        bool done = false;
        try
        {
            if (!LocalUserPasswordPolicy.Apply(accounts, enabled, correlation).AllOk ||
                accounts.Any(account => LocalUserPasswordPolicy.Inspect(account) is not { Ok: true } status || status.NeverExpires != enabled))
                return false;
            _config.SavePasswordPreference(enabled);
            done = _config.Preferences.ChannelPasswordNeverExpires == enabled;
            return done;
        }
        finally
        {
            if (!done)
            {
                foreach (var group in before.GroupBy(item => item.Value.NeverExpires))
                    LocalUserPasswordPolicy.Apply(group.Select(item => item.Key).ToArray(), group.Key, correlation);
                foreach (var item in before)
                {
                    var actual = LocalUserPasswordPolicy.Inspect(item.Key);
                    if (!actual.Ok || actual.NeverExpires != item.Value.NeverExpires) throw new InvalidOperationException();
                }
            }
        }
    }

    private string SettingsLogUsage(int? keep = null)
    {
        var folder = Path.Combine(_workspace.Root, "logs");
        Workspace.CheckPath(folder);
        long size = 0;
        int count = 0, removed = 0;
        if (Directory.Exists(folder))
            foreach (var channel in new DirectoryInfo(folder).EnumerateDirectories())
            {
                Workspace.CheckPath(channel.FullName);
                if (channel.Name != "local" && !(channel.Name.StartsWith("agent-", StringComparison.Ordinal) &&
                    int.TryParse(channel.Name.AsSpan(6), out _))) continue;
                int index = 0;
                foreach (var file in channel.EnumerateFiles("*.rawlog").Where(f => RawLogArchive.IsManagedName(f.Name))
                    .OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.Name))
                {
                    Workspace.CheckPath(file.FullName);
                    if (keep.HasValue && index++ >= keep.Value)
                    {
                        Workspace.CheckPath(channel.FullName);
                        file.Delete();
                        removed++;
                        continue;
                    }
                    size += file.Length;
                    count++;
                }
            }
        return (keep.HasValue ? $"已清理 {removed} 份。" : "") + $"原始日志共 {count} 份，占用 {size / 1048576.0:F2} MB。";
    }
}
