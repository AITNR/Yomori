using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    internal sealed record ScriptPackageTestTransport(
        Func<LaunchProject, UpdateNetworkSettings, CancellationToken, string?, Task<ScriptPackageService.Release?>> ReadRelease,
        Func<ScriptPackageService.Package, string, CancellationToken, Task<bool>> Download);

    private readonly ScriptPackageTestTransport? _scriptPackageTestTransport;
    private readonly ScriptConfirmations _scriptConfirmations = new();
    private readonly Dictionary<string, ScriptJob> _scriptJobs = new();

    private sealed class ScriptJob(string projectId, CancellationToken lifetime) : IProgress<double>
    {
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly string DiagnosticId = Guid.NewGuid().ToString("N")[..12];
        internal string State = "running";
        internal long FinishedAt;
        internal string[] EntryIds = [];
        internal string? Next;
        private int _percent;
        public void Report(double fraction) => Volatile.Write(ref _percent, (int)Math.Clamp(fraction * 100, 0, 100));
        internal object Describe() => new
        {
            operationId = Id, diagnosticId = DiagnosticId, projectId, status = State, entryIds = EntryIds,
            downloadPercent = Volatile.Read(ref _percent), next = Next,
        };
    }

    private static object ScriptError(string code, string message) => new
    {
        isError = true, content = new[] { new { type = "text", text = message } },
        structuredContent = new { status = code, message },
    };

    private async Task<object> ScriptsAsync(string tool, JsonElement args)
    {
        var diagnosticId = Guid.NewGuid().ToString("N")[..12];
        ScriptRequest request;
        try { request = ScriptRequest.Parse(tool, args); }
        catch (ArgumentException error)
        {
            FailureLog.Write("mcp-script.invalid-arguments", error, diagnosticId, level: FailureLog.Level.Warning);
            return ScriptError("invalid_arguments", "请核对操作及必需字段，不接受自定义命令或路径。");
        }
        try
        {
            CancellationToken lifetime;
            lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? new CancellationToken(true);
            return await OnUiAsync(() => ScriptOnUiAsync(tool, request, lifetime, diagnosticId)).Unwrap().ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            FailureLog.Write("mcp-script.request-cancelled", error, diagnosticId, level: FailureLog.Level.Info);
            return ScriptError("cancelled", $"请求已取消或超时。诊断编号 {diagnosticId}");
        }
        catch (Exception ex)
        {
            FailureLog.Write("mcp-script.request", ex, diagnosticId);
            return ScriptError("unavailable", $"无法核对脚本目录或发布源，请在任务编排中检查。诊断编号 {diagnosticId}");
        }
    }

    private object JobRequest(ScriptRequest request)
    {
        if (!_scriptJobs.TryGetValue(request.OperationId!, out var job) ||
            (job.FinishedAt != 0 && Environment.TickCount64 - job.FinishedAt > 3_600_000))
            return ScriptError("not_found", "操作不存在或已过期。");
        if (request.Action == "cancel" && job.FinishedAt == 0)
        {
            job.Stop.Cancel();
            job.State = "cancelling";
        }
        return Ok(job.Describe());
    }

    private bool RefreshManagedBindings(ScriptPackageInstall.VerifiedReplacement proof)
    {
        if (_vm.Config.ManagedScriptProfiles is not { } profiles) return true;
        var complete = true;
        foreach (var old in profiles.Where(p => p?.ScriptId == proof.Project))
        {
            var tasks = _vm.Tasks.Where(t => string.Equals(t.McpTaskId, old.TaskId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (tasks.Length != 1 || !string.Equals(tasks[0].ScriptPath, proof.Path, StringComparison.OrdinalIgnoreCase)) continue;
            if (old.EntrySha256 != proof.Before || old.RevisionSequence == long.MaxValue
                || profiles.Count(p => string.Equals(p?.TaskId, old.TaskId, StringComparison.OrdinalIgnoreCase)) != 1
                || ManagedScriptSettings.Conflict(tasks[0], old) != null) { complete = false; continue; }
            var next = old with { EntrySha256 = proof.After, PackageVersion = proof.Version, RevisionSequence = old.RevisionSequence + 1 };
            if (!ManagedScriptSettings.CheckEntry(next, proof.Path) || !_vm.CanEditMcpConfiguration
                || _vm.ReadManagedScriptSettingsBaseline() is not { } baseline || !_vm.SaveManagedScriptSettings(baseline, old, next))
                complete = false;
        }
        return complete;
    }

    private async Task<object> ScriptOnUiAsync(string tool, ScriptRequest request, CancellationToken lifetime, string diagnosticId)
    {
        lifetime.ThrowIfCancellationRequested();
        var read = tool == "yomori_scripts";
        if (!read && !_vm.Config.McpAllowControl) return ScriptError("read_only", "控制已关闭。");
        if (request.OperationId is not null) return JobRequest(request);
        var library = LaunchPresetStore.Library;
        var projects = library.Projects.Where(p => request.ProjectId is null || p.Id == request.ProjectId).ToArray();
        if (request.ProjectId is not null && projects.Length != 1) return ScriptError("not_found", "项目 ID 不存在或不唯一。");
        var mirror = _vm.Config.PreferMirrorChyanForScripts;
        if (request.Action == "catalog") return Ok(new
        {
            revision = library.Rev,
            projects = projects.Select(p => new { projectId = p.Id, name = p.Name, game = p.Game,
                upstream = ScriptPackageService.GetSource(p) is not null,
                mirrorAvailable = p.MirrorChyanRid.Length > 0, mirrorSelected = mirror && p.MirrorChyanRid.Length > 0,
                presets = LaunchPresetResolver.BuildChoices(LaunchPresetResolver.ForProject(library, p, null),
                    new LauncherProfile(), out _).Where(c => c.Verified).Select(c => new { presetId = c.Key, label = c.Summary }) }),
        });
        if (!read && (!_vm.CanEditScripts || ScriptTransferGate.Busy)) return ScriptError("busy", "队列、任务编辑或脚本传输正忙。");
        var channels = _vm.Config.Rdp.Channels.Where(c => c is not null && c.Id.Length > 0)
            .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
            .Select(g => g.Single()).Where(c => RdpTargets.IsLocal(c.Host)).ToArray();
        var channel = channels.SingleOrDefault(c => c.Id == request.ChannelId);
        if (request.ChannelId is not null && (channel is null || !read && !TaskScopePlanner.IsScopeUsable(channel, _vm.RdpSettings.Enabled)))
            return ScriptError("invalid_channel", "请指定唯一、已配置的本机副会话通道 ID。");
        var refs = _vm.Tasks.Select((task, index) => (task, index))
            .Where(r => r.task.IsScriptTask && channels.Any(c => c.Id == r.task.ChannelId)
                && (request.ChannelId is null || r.task.ChannelId == request.ChannelId))
            .Select(r => new { r.task, id = ScriptSetup.LegacyTaskRef(r.index, r.task) }).ToArray();
        var tasks = refs.Select(r => r.task).ToArray();
        var paths = _vm.Tasks.Where(t => t.IsScriptTask && t.ScriptProjectId is not null && channels.Any(c => c.Id == t.ChannelId))
            .ToLookup(t => t.ScriptProjectId!, t => t.ScriptPath);
        if (read)
        {
            var summaries = refs.Where(r => request.ProjectId is null || r.task.ScriptProjectId == request.ProjectId)
                .Select(r => new { taskRef = r.id, projectId = r.task.ScriptProjectId, channelId = r.task.ChannelId,
                    name = r.task.Name, enabled = r.task.Enabled, type = ScriptSetup.EntryType(r.task.ScriptPath),
                    presetId = r.task.LaunchPresetId, customArguments = r.task.UseArgs && r.task.LaunchPresetId.Length == 0 }).ToArray();
            var found = await Task.Run(() => projects.SelectMany(p => ScriptSetup.Entries(library, p, PackageRoot, paths[p.Id])
                .Select(e => new { projectId = p.Id, entry = e.Describe() })).ToArray(), lifetime);
            return Ok(new { revision = library.Rev, entries = found, tasks = summaries });
        }
        var project = projects.Single();
        var snapshot = Revision();
        string Revision() => ScriptSetup.Digest(new { library.Rev, mirror = _vm.Config.PreferMirrorChyanForScripts,
            enabled = _vm.RdpSettings.Enabled, channels = _vm.Config.Rdp.Channels.Select(c => new { c.Id, c.Enabled, c.Host }),
            tasks = _vm.Tasks });
        bool Current() => !lifetime.IsCancellationRequested && _vm.Config.McpAllowControl && _vm.CanEditScripts &&
            ReferenceEquals(library, LaunchPresetStore.Library) && snapshot == Revision();
        var entries = await Task.Run(() => ScriptSetup.Entries(library, project, PackageRoot, paths[project.Id]).ToList(), lifetime);
        var entry = entries.SingleOrDefault(e => e.Id == request.EntryId);
        if (request.EntryId is not null && entry is null) return ScriptError("stale", "请重新查询可用入口。");
        if (!Current() || ScriptTransferGate.Busy) return ScriptError("stale", "任务、目录或权限已变更。");
        object? Confirm(object target, object preview)
        {
            var digest = ScriptSetup.Digest(new { tool, request = request with { Confirmation = null }, snapshot, target,
                listener = lifetime.GetHashCode() });
            if (request.Confirmation is null)
                return Ok(new { status = "confirmation_required", preview, confirmation = _scriptConfirmations.Issue(digest), expiresIn = 120 });
            return _scriptConfirmations.Consume(request.Confirmation, digest) ? null : ScriptError("stale", "请重新预览并确认。");
        }
        if (tool == "yomori_script_task")
        {
            if (_vm.Tasks.Count(t => t.IsFinishTask && string.Equals(t.ChannelId, request.ChannelId,
                StringComparison.OrdinalIgnoreCase)) > 1) return ScriptError("conflict", "目标通道有重复收尾任务，请先整理。");
            var current = refs.SingleOrDefault(r => r.id == request.TaskRef)?.task;
            if (request.TaskRef is not null && (current is null || current.ChannelId != request.ChannelId))
                return ScriptError("stale", "任务已变化，请重新查询指定通道。");
            if (tasks.Any(t => t != current && (t.ScriptProjectId == project.Id ||
                t.ScriptPath.Equals(entry!.Path, StringComparison.OrdinalIgnoreCase))))
                return ScriptError("conflict", "此通道已存在该项目或入口，请核对已有任务。");
            if (current is not null && (current.Enabled || current.ScriptProjectId is not null && current.ScriptProjectId != project.Id
                || current.HasSubtasks || (current.UseArgs || current.Args.Length != 0) && !entry!.Choices.Any(c =>
                    c.Key == current.LaunchPresetId && c.Args == current.Args)))
                return ScriptError("manual_required", "请先停用任务；不同项目、子任务或自定义参数需在界面核对。");
            var choice = entry!.Choices.SingleOrDefault(c => c.Key == request.PresetId);
            if (choice is null && (request.PresetId is not null || entry.Choices.Count > 0 || current?.UseArgs == true))
                return ScriptError("invalid_preset", "请选择该程序已核验的启动预设。");
            var draft = current?.Clone() ?? ScriptSetup.NewScript(project, channel!.Id);
            draft.ScriptProjectId = project.Id;
            ScriptSetup.Bind(draft, entry.Path, choice, entry.Log, library.Rev);
            var preview = new { projectId = project.Id, channelId = channel!.Id, taskName = draft.Name,
                previousType = current is null ? null : ScriptSetup.EntryType(current.ScriptPath),
                previousPreset = current?.LaunchPresetId, timeoutMinutes = draft.TimeoutMinutes,
                verifySessionAccess = true,
                file = Path.GetFileName(entry.Path), presetId = choice?.Key, enabled = false, needsManualSetup = choice is null };
            if (Confirm(draft, preview) is { } reply) return reply;
            return _vm.SaveScriptEdit(current, draft, diagnosticId) ? Ok(new { status = "saved", task = preview })
                : ScriptError("save_failed", $"保存失败，未应用任务修改。诊断编号 {diagnosticId}");
        }

        if (entry is not null && !entry.Managed) return ScriptError("manual_required", "非受管安装请在任务编排中更新。");
        if (entry is null && (entries.Count != 0 || Directory.Exists(ScriptSetup.Folder(PackageRoot, project))))
            return ScriptError("conflict", "已有安装，请查询入口或使用更新操作。");
        var network = UpdateNetworkSettings.FromConfig(_vm.Config);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var candidate = await Task.Run(() => ScriptPackageTransfer.ResolveAsync(project, network, mirror, entry?.Path,
            timeout.Token, _scriptPackageTestTransport?.ReadRelease), timeout.Token);
        if (!Current() || ScriptTransferGate.Busy) return ScriptError("stale", "请重新检查队列和脚本目录。");
        if (candidate is null) return ScriptError("manual_required", "没有可用的自动下载源，请在任务编排中选择安装目录或官方成品。");
        var package = candidate.Package;
        if (candidate.MirrorPlatform is null && package.Sha256 is null)
            return ScriptError("unverified_package", "该官方发布资产没有可校验的 SHA-256，未执行自动安装。");
        if (entry is not null && ScriptInstalledVersion.Normalize(entry.Version) is { } local &&
            ScriptInstalledVersion.NormalizeRelease(project, package.Version) is { } published && UpdateService.CompareVersions(local, published) >= 0)
            return Ok(new { status = "up_to_date" });
        var summary = new { projectId = project.Id, version = package.Version, source = candidate.Source,
            asset = candidate.MirrorPlatform is null ? package.Name : null, sha256 = package.Sha256,
            previousVersion = entry?.Version, updatesExisting = entry is not null, autoRun = false };
        if (Confirm(new { summary, candidate }, summary) is { } pending)
            return pending;
        var lease = ScriptTransferGate.TryEnter(fromMcp: true);
        if (lease is null) return ScriptError("busy", "已有下载或更新。");
        var job = new ScriptJob(project.Id, lifetime);
        if (_scriptJobs.Count >= 16) _scriptJobs.Remove(_scriptJobs.Keys.First());
        _scriptJobs.Add(job.Id, job);
        job.Stop.CancelAfter(TimeSpan.FromHours(1));
        _ = RunPackageAsync();
        return Ok(job.Describe());

        async Task RunPackageAsync()
        {
            var stage = "delivery";
            try
            {
                var token = job.Stop.Token;
                var delivery = await Task.Run(() => ScriptPackageTransfer.DeliveryAsync(candidate, project, network, token), token);
                token.ThrowIfCancellationRequested();
                if (delivery is not { } file)
                {
                    job.Next = "请在任务编排中检查镜像设置或更换来源后重新预览。";
                    FailureLog.Write("mcp-script.delivery-unavailable", correlation: job.DiagnosticId, level: FailureLog.Level.Warning);
                    job.State = "manual_required";
                    return;
                }
                if (!Current()) { job.State = "stale"; return; }
                ScriptPackageInstall.VerifiedReplacement? replacement = null;
                stage = "stage-package";
                job.State = await Task.Run(() => ScriptPackageInstall.StageAsync(library, project, PackageRoot, file.Package,
                    entry?.Path, file.Sha256, async path => _scriptPackageTestTransport is { } testTransport
                        ? await testTransport.Download(file.Package, path, token)
                        : (await ScriptPackageTransfer.DownloadAsync(file.Package, path, network, file.Sha256,
                            job, token, job.DiagnosticId, mirrorDelivery: candidate.MirrorPlatform is not null)).Ok,
                    async () => (entry is null || ScriptSetup.Entries(library, project, PackageRoot, Array.Empty<string>())
                        .Any(e => e.Id == entry.Id)) && await OnUiAsync(Current), token, job.DiagnosticId,
                    inferPackageName: candidate.MirrorPlatform is not null, verified: proof => replacement = proof), token);
                if (job.State == "manual_required")
                    job.Next = @"请在 %LOCALAPPDATA%\Yomori\ScriptPackages\Installers 核对安装包或目录："
                        + ScriptPackageInstall.InstallerKey(project, file.Package) + "，安装后在任务编排中选择实际入口。";
                if (job.State is "installed" or "updated")
                {
                    stage = "verify-entry";
                    var final = job.State;
                    job.State = "running";
                    job.EntryIds = await Task.Run(() => ScriptSetup.Entries(library, project, PackageRoot, [])
                        .Select(e => e.Id).ToArray());
                    job.State = job.EntryIds.Length == 0 ? "manual_required" : final;
                    if (job.State == "updated" && entry != null && _vm.Config.ManagedScriptProfiles?.Any(p =>
                        p?.ScriptId == project.Id && _vm.Tasks.Any(t => t.McpTaskId == p.TaskId &&
                            string.Equals(t.ScriptPath, entry.Path, StringComparison.OrdinalIgnoreCase))) == true)
                    {
                        lease.Dispose(); // installation and verification complete; settings writes recheck busy state
                        if (replacement == null || !Current() || !RefreshManagedBindings(replacement))
                            job.Next = "脚本已更新，请在「设置 → 开发者 → 脚本授权」点击「管理」核对入口。";
                    }
                    if (job.EntryIds.Length == 0)
                        FailureLog.Write("mcp-script.no-entry-after-install", correlation: job.DiagnosticId, level: FailureLog.Level.Warning);
                }
            }
            catch (OperationCanceledException error)
            {
                FailureLog.Write("mcp-script.job-cancelled", error, job.DiagnosticId, level: FailureLog.Level.Info);
                job.State = "cancelled";
            }
            catch (ScriptPackageService.UpdateRollbackException error)
            {
                FailureLog.Write("mcp-script.rollback-failed", error, job.DiagnosticId);
                job.Next = @"请保留 %LOCALAPPDATA%\Yomori\ScriptPackages 内的 .staging-* 备份并人工核对。";
                job.State = "rollback_failed";
            }
            catch (Exception error)
            {
                FailureLog.Write("mcp-script." + stage, error, job.DiagnosticId);
                job.State = "failed";
            }
            finally
            {
                if (job.State is "stale" or "download_failed" or "hash_mismatch" or "unsupported_package" or "invalid_package"
                    or "invalid_directory" or "no_entry" or "incompatible_package")
                    FailureLog.Write("mcp-script." + job.State.Replace('_', '-'), correlation: job.DiagnosticId, level: FailureLog.Level.Warning);
                job.FinishedAt = Environment.TickCount64;
                job.Stop.Dispose();
                lease.Dispose();
            }
        }
    }
}
