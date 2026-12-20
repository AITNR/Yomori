using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    internal sealed record ScriptPackageTestTransport(
        Func<LaunchProject, UpdateNetworkSettings, CancellationToken, string?, Task<ScriptPackageService.Release?>> ReadRelease,
        Func<ScriptPackageService.Package, string, CancellationToken, Task<bool>> Download);

    private readonly ScriptPackageTestTransport? _scriptPackageTestTransport;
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
            reason = State switch { "hash_mismatch" => "checksum_mismatch", "manual_required" => "manual_setup_required",
                "download_failed" or "invalid_package" or "no_entry" or "rollback_failed" => State, _ => null },
            downloadPercent = Volatile.Read(ref _percent), next = Next,
        };
    }

    private static object ScriptError(string code, string message, string? reason = null, string? diagnosticId = null, string? stage = null) => new
    {
        isError = true, content = new[] { new { type = "text", text = message } },
        structuredContent = new { status = code, message, reason, diagnosticId, stage,
            retryable = reason is "transfer_active" or "config_applying" or "toggle_pending" or "start_pending" or "source_unreachable" or "api_rate_limited",
            retry_after_ms = reason is "config_applying" or "toggle_pending" or "start_pending" ? 500 : reason == "transfer_active" ? 2000 : (int?)null },
    };

    private readonly Dictionary<string, (long Expires, object Detail)> _scriptFailures = new();
    private object ScriptFailure(string id, string status, string reason, string stage, string message)
    {
        lock (_scriptFailures)
        {
            if (_scriptFailures.Count >= 128) _scriptFailures.Remove(_scriptFailures.Keys.First());
            _scriptFailures[id] = (Environment.TickCount64 + 3_600_000, new { diagnosticId = id, status, stage, reason, message });
        }
        return ScriptError(status, $"{message}（{reason}）。诊断编号 {id}", reason, id, stage);
    }

    private static string ScriptFailureReason(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "permission_denied",
        System.Net.Http.HttpRequestException h when h.InnerException?.GetType().Name == "RateLimitedException" || (int?)h.StatusCode == 429 => "api_rate_limited",
        System.Net.Http.HttpRequestException h when (int?)h.StatusCode == 407 || h.HttpRequestError == System.Net.Http.HttpRequestError.ProxyTunnelError => "proxy_error",
        System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException => "source_unreachable",
        InvalidDataException => "invalid_package",
        _ => "request_unavailable",
    };

    private async Task<object> ScriptsAsync(JsonElement args)
    {
        var diagnosticId = Guid.NewGuid().ToString("N")[..12];
        ScriptRequest request;
        try { request = ScriptRequest.Parse(args); }
        catch (ArgumentException error)
        {
            FailureLog.Write("mcp-script.invalid-arguments", error, diagnosticId, level: FailureLog.Level.Warning);
            return ScriptError("invalid_arguments", "请核对 action 及必需字段。");
        }
        try
        {
            CancellationToken lifetime;
            lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? new CancellationToken(true);
            return await OnUiAsync(() => ScriptOnUiAsync(request, lifetime, diagnosticId)).Unwrap().ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            FailureLog.Write("mcp-script.request-cancelled", error, diagnosticId, level: FailureLog.Level.Info);
            return ScriptError("cancelled", $"请求已取消或超时。诊断编号 {diagnosticId}");
        }
        catch (Exception ex)
        {
            FailureLog.Write("mcp-script.request", ex, diagnosticId);
            return ScriptFailure(diagnosticId, "unavailable", ScriptFailureReason(ex), "request", "无法核对脚本目录或发布源");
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

    private async Task<object> ScriptOnUiAsync(ScriptRequest request, CancellationToken lifetime, string diagnosticId)
    {
        lifetime.ThrowIfCancellationRequested();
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

        var read = request.Action == "installed";
        if (!read && (_vm.ScriptEditBlocker ?? (ScriptTransferGate.Busy ? "transfer_active" : null)) is { } busy)
            return ScriptFailure(diagnosticId, "busy", busy, "edit", "脚本操作暂不可用");

        var channels = _vm.Config.Rdp.Channels.Where(c => c is not null && c.Id.Length > 0).ToArray();
        var channel = request.ChannelId is null ? null : channels.FirstOrDefault(c =>
            string.Equals(c.Id, request.ChannelId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Name, request.ChannelId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.User, request.ChannelId, StringComparison.OrdinalIgnoreCase));
        if (request.ChannelId is not null && channel is null)
            return ScriptError("invalid_channel", $"找不到通道「{request.ChannelId}」。");

        var refs = _vm.Tasks.Select((task, index) => (task, index))
            .Where(r => r.task.IsScriptTask && (channel is null || string.Equals(r.task.ChannelId, channel.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(r => new { r.task, id = ScriptSetup.LegacyTaskRef(r.index, r.task) }).ToArray();
        var paths = _vm.Tasks.Where(t => t.IsScriptTask && t.ScriptProjectId is not null)
            .ToLookup(t => t.ScriptProjectId!, t => t.ScriptPath);
        var registrations = _vm.Config.LocalScriptEntries;
        IEnumerable<string> Known(string id) => paths[id].Concat(registrations?.GetValueOrDefault(id) ?? []);

        if (request.Action == "import")
            return await ImportScriptAsync(request, projects.Single(), library, lifetime);

        if (read)
        {
            var summaries = refs.Where(r => request.ProjectId is null || r.task.ScriptProjectId == request.ProjectId)
                .Select(r => new { taskRef = r.id, taskId = r.task.McpTaskId, projectId = r.task.ScriptProjectId, channelId = r.task.ChannelId,
                    projectHint = ScriptSetup.ProjectHint(library, r.task),
                    game = projects.FirstOrDefault(p => p.Id == r.task.ScriptProjectId)?.Game,
                    script = projects.FirstOrDefault(p => p.Id == r.task.ScriptProjectId)?.Name,
                    order = r.task.Order, timeoutMinutes = r.task.TimeoutMinutes,
                    name = r.task.Name, enabled = r.task.Enabled, path = r.task.ScriptPath,
                    useArgs = r.task.UseArgs, args = r.task.Args,
                    type = ScriptSetup.EntryType(r.task.ScriptPath), presetId = r.task.LaunchPresetId }).ToArray();
            var found = await Task.Run(() => projects.SelectMany(p => ScriptSetup.Entries(library, p, PackageRoot, Known(p.Id))
                .Select(e => new { projectId = p.Id, entry = e.Describe(), source = e.Managed ? "managed" : "local",
                    readiness = ScriptSetup.Readiness(p, e) })).ToArray(), lifetime);
            return Ok(new { revision = library.Rev, entries = found, tasks = summaries });
        }

        var project = projects.Single();
        var entries = await Task.Run(() => ScriptSetup.Entries(library, project, PackageRoot, Known(project.Id)).ToList(), lifetime);
        var entry = request.EntryId is not null ? entries.SingleOrDefault(e => e.Id == request.EntryId) : null;
        if (request.EntryId is not null && entry is null) return ScriptError("stale", "找不到指定的 entryId，请重新查询 installed。");

        if (request.Action is "task_create" or "task_update")
        {
            TaskConfig? current = null;
            if (request.Action == "task_update")
            {
                current = refs.FirstOrDefault(r =>
                    (request.TaskId is not null && string.Equals(r.task.McpTaskId, request.TaskId, StringComparison.OrdinalIgnoreCase))
                    || (request.TaskRef is not null && r.id == request.TaskRef))?.task;
                if (current is null) return ScriptError("not_found", "找不到要更新的脚本任务，请传有效的 taskId 或 taskRef。");
            }

            var targetPath = entry?.Path ?? request.Path ?? current?.ScriptPath;
            if (string.IsNullOrWhiteSpace(targetPath))
                return ScriptError("invalid_arguments", "请提供 entryId 或本机脚本路径 path。");

            LaunchChoice? choice = null;
            LaunchLogPlan? logPlan = entry?.Log;
            if (entry is not null)
            {
                choice = request.PresetId is not null
                    ? entry.Choices.FirstOrDefault(c => c.Key == request.PresetId)
                    : entry.Choices.FirstOrDefault(c => c.Primary) ?? entry.Choices.FirstOrDefault();
                if (request.PresetId is not null && choice is null)
                    return ScriptError("invalid_preset", "未找到指定的启动预设。");
            }
            else if (File.Exists(targetPath))
            {
                var profile = LaunchPresetStore.BuildProfile(targetPath, library);
                var resolved = LaunchPresetResolver.ForProject(library, project, targetPath);
                var choices = LaunchPresetResolver.BuildChoices(resolved, profile, out _).Where(c => c.Verified).ToList();
                logPlan = LaunchPresetResolver.ResolveLog(library, resolved, profile, targetPath, useKnownLogLocation: true);
                if (request.PresetId is not null) choice = choices.FirstOrDefault(c => c.Key == request.PresetId);
            }

            var draft = current?.Clone() ?? ScriptSetup.NewScript(project, channel!.Id, enabled: request.Enabled ?? true);
            draft.ScriptProjectId = project.Id;
            if (!string.IsNullOrWhiteSpace(request.Name)) draft.Name = request.Name;
            ScriptSetup.Bind(draft, targetPath, choice, logPlan, library.Rev);
            if (request.Args is not null)
            {
                draft.UseArgs = request.Args.Length > 0;
                draft.Args = request.Args;
            }
            if (request.Enabled is { } enabled) draft.Enabled = enabled;

            return _vm.SaveScriptEdit(current, draft, diagnosticId)
                ? Ok(new { status = "saved", taskId = draft.McpTaskId, channelId = draft.ChannelId, name = draft.Name,
                    path = draft.ScriptPath, presetId = draft.LaunchPresetId, useArgs = draft.UseArgs, args = draft.Args, enabled = draft.Enabled })
                : ScriptError("save_failed", $"保存失败，未应用任务修改。诊断编号 {diagnosticId}");
        }

        if (entry is not null && !entry.Managed) return ScriptError("manual_required", "非受管安装请直接重新导入或手动更新目录。");
        if (entry is null && (entries.Count != 0 || Directory.Exists(ScriptSetup.Folder(PackageRoot, project))))
            return ScriptFailure(diagnosticId, "conflict", "directory_conflict", "destination", "已有安装，请查询 installed 或使用 action=update 更新");

        var network = UpdateNetworkSettings.FromConfig(_vm.Config);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var failure = "manual_setup_required";
        ScriptPackageTransfer.Candidate? candidate;
        try
        {
            candidate = await Task.Run(() => ScriptPackageTransfer.ResolveAsync(project, network, mirror, entry?.Path,
                timeout.Token, _scriptPackageTestTransport?.ReadRelease, reason => failure = reason), timeout.Token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            FailureLog.Write("mcp-script.resolve", error, diagnosticId, localOnly: true);
            return ScriptFailure(diagnosticId, "unavailable", ScriptFailureReason(error), "resolve", "无法核对脚本发布源");
        }
        if (candidate is null) return ScriptFailure(diagnosticId, "manual_required", failure, "resolve", "没有匹配的自动下载包");
        var package = candidate.Package;
        if (entry is not null && ScriptInstalledVersion.Normalize(entry.Version) is { } local &&
            ScriptInstalledVersion.NormalizeRelease(project, package.Version) is { } published && UpdateService.CompareVersions(local, published) >= 0)
            return Ok(new { status = "up_to_date", projectId = project.Id, version = entry.Version });

        var lease = ScriptTransferGate.TryEnter(fromMcp: true);
        if (lease is null) return ScriptFailure(diagnosticId, "busy", "transfer_active", "transfer", "已有下载或更新");
        var job = new ScriptJob(project.Id, lifetime);
        if (_scriptJobs.Count >= 16) _scriptJobs.Remove(_scriptJobs.Keys.First());
        _scriptJobs.Add(job.Id, job);
        job.Stop.CancelAfter(TimeSpan.FromHours(1));
        _ = RunPackageAsync();
        return Ok(new
        {
            operationId = job.Id, diagnosticId = job.DiagnosticId, projectId = project.Id, status = job.State,
            version = package.Version, source = candidate.Source, checksumVerified = package.Sha256 is not null,
        });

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
                    job.Next = "请检查网络/镜像设置后重试。";
                    FailureLog.Write("mcp-script.delivery-unavailable", correlation: job.DiagnosticId, level: FailureLog.Level.Warning);
                    job.State = "manual_required";
                    return;
                }
                stage = "stage-package";
                job.State = await Task.Run(() => ScriptPackageInstall.StageAsync(library, project, PackageRoot, file.Package,
                    entry?.Path, file.Sha256, async path => _scriptPackageTestTransport is { } testTransport
                        ? await testTransport.Download(file.Package, path, token)
                        : (await ScriptPackageTransfer.DownloadAsync(file.Package, path, network, file.Sha256,
                            job, token, job.DiagnosticId, mirrorDelivery: candidate.MirrorPlatform is not null)).Ok,
                    async () => !lifetime.IsCancellationRequested && (entry is null || ScriptSetup.Entries(library, project, PackageRoot, Array.Empty<string>())
                        .Any(e => e.Id == entry.Id)), token, job.DiagnosticId,
                    inferPackageName: candidate.MirrorPlatform is not null), token);
                if (job.State == "manual_required")
                    job.Next = @"请在 %LOCALAPPDATA%\Yomori\ScriptPackages\Installers 核对安装包或目录："
                        + ScriptPackageInstall.InstallerKey(project, file.Package);
                if (job.State is "installed" or "updated")
                {
                    stage = "verify-entry";
                    var final = job.State;
                    job.State = "running";
                    job.EntryIds = await Task.Run(() => ScriptSetup.Entries(library, project, PackageRoot, [])
                        .Select(e => e.Id).ToArray());
                    job.State = job.EntryIds.Length == 0 ? "manual_required" : final;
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
                job.Next = @"请保留 %LOCALAPPDATA%\Yomori\ScriptPackages 内的 .staging-* 备份并核对。";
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
