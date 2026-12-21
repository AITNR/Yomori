// -*- coding: utf-8 -*-
// TCP 会话版通道网关（P0.5d）：把 RdpChannelSession 的「读写一次任务」调用
// 翻译成 AgentSessionServer 的收发消息，行为语义与 RdpBridge 对齐。
//
// 与文件桥的三点差别：
//   1. 不再有字节偏移：实时日志按 Seq 游标消费，TryReadLiveLogs 的 byteOffset
//      参数被复用为「已消费的最大 Seq」，调用方不需要知道。
//   2. status 只保留最近一帧（代理侧 StatusFrame 自带完整事件表，会话层按 Seq 去重）。
//   3. stats / shot 由主控在收到消息时落盘，不再从共享目录扫文件。
//
// P7：`log` 帧到达时在主控侧**再投一次影**（协议缺口 #5 / #6）。Rust 代理只发原始行
// + 级别（它没有逐脚本适配器与中文任务名表），投影与心跳提示必须由主控补，
// 否则通道里看到的日志与本机执行完全是两种形态。投影逻辑与文件采集共用
// ExternalLogPipeline，不另写一份。

using System.Collections.Generic;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using Yomori.Models;

namespace Yomori.Services;

public sealed class AgentSessionGateway : IRdpChannelGateway, IDisposable
{
    private readonly AgentSessionServer _server;
    private readonly string _endpoint;
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _masRound;
    private readonly object _gate = new();

    private string _currentId = string.Empty;
    private StatusFrame? _latestStatus;
    private readonly Queue<LogFrame> _logs = new();
    private readonly FailureLog.RepeatedStatus _unreadLogOverflow = new("agent-gateway.unread-log-overflow");
    private readonly FailureLog.RepeatedStatus _malformedStatusCollections = new("agent-gateway.null-status-collections");
    private readonly FailureLog.RepeatedFailure _tickFailure = new("agent-gateway.tick-log-projection");
    private readonly FailureLog.RepeatedFailure _modelAcquireFailure = new("agent-gateway.acquire-log-model");
    private readonly Queue<StatsFrame> _stats = new();
    private readonly Queue<ShotFrame> _shots = new();
    private long _lastLogSeq;

    /// <summary>主控投影序号独立递增，代理序号只用于接收去重。</summary>
    private long _maxLogSeq;
    private long _rawLogSeq;
    private long _lastModelCaptureSeq;
    private bool _captureModelErrors;

    /// <summary>
    /// 主控侧日志投影器（P7）。<c>null</c> = 不投影（保持代理原样，用于排障对照）。
    ///
    /// <para>它是有状态的（适配器探测、断点续接、心跳计时），**必须整条通道一份**，
    /// 不能每帧新建 —— 新建的话适配器永远停在"前 32 行探针期"，也永远不会补心跳。</para>
    /// </summary>
    private readonly AgentLogProjector? _logProjector;
    private bool _analyzeLogs;

    private readonly Task _pumpTask;
    private readonly Action<StatsFrame>? _statsSink;
    private readonly Action<ShotFrame>? _shotSink;
    private int _disposed;

    /// <param name="statsSink">收到统计帧时的落盘回调（主控负责，见决策 10）。</param>
    /// <param name="shotSink">收到超时截图的落盘回调。</param>
    /// <param name="logProjector">
    /// 主控侧日志投影器（P7）。为 <c>null</c> 时日志帧原样透传。
    /// </param>
    public AgentSessionGateway(
        AgentSessionServer server,
        string endpoint,
        int port,
        Action<StatsFrame>? statsSink = null,
        Action<ShotFrame>? shotSink = null,
        AgentLogProjector? logProjector = null)
    {
        _server = server;
        _endpoint = endpoint;
        _port = port;
        _statsSink = statsSink;
        _shotSink = shotSink;
        _logProjector = logProjector;
        var token = _cts.Token;
        _pumpTask = Task.Run(() => PumpAsync(token));
    }

    public AgentSessionServer Server => _server;
    internal string CaptureHost { get; init; } = string.Empty;

    public int Port => _port;

    internal UpdateNetworkSettings Network { get; init; } = new("system", "");

    private sealed record RemoteAssetPlan(AgentMasAssetUpload Upload, string PackageName, bool Runtime);
    private sealed record RemoteManifestSnapshot(MasComponents.Package Root,
        IReadOnlyList<MasComponents.Package> Packages);
    private sealed record RemoteRun(TaskConfig Task, SecurityIdentifier Sid, AgentMasDuplexStream Stream,
        IReadOnlyList<RemoteAssetPlan> Assets, RemoteManifestSnapshot Manifest);

    /// <summary>会话是否建立且 20 秒内有消息（开跑闸门的唯一在线判据）。</summary>
    public bool IsOnline => Volatile.Read(ref _disposed) == 0 && _server.IsOnline;

    public string LastError { get; private set; } = string.Empty;

    /// <summary>
    /// 本通道最后看到的 phase（会话断开也保留）。
    ///
    /// <para>给 R14 的残留提示用：代理进程一走，主控只剩这条线索能判断
    /// “它死的时候是不是正在跑任务”。没有收到过任何状态时返回空串。</para>
    /// </summary>
    public string LastStatusPhase
    {
        get
        {
            lock (_gate)
            {
                return _latestStatus?.Phase ?? string.Empty;
            }
        }
    }

    public string CommandPath => $"TCP 会话 {_endpoint}";

    public void EnsureDirectory()
    {
        // TCP 没有共享目录；保留方法只为与文件桥同接口。
    }

    public bool WriteCommand(RdpCommand command) => WriteCommandCore(command, null);
    internal bool WriteConditionalCommand(RdpCommand command, string generation) => WriteCommandCore(command, generation);

    private bool WriteCommandCore(RdpCommand command, string? generation)
    {
        LastError = string.Empty;
        if (!IsOnline)
        {
            FailureLog.Write("agent-gateway.command-offline", correlation: command.Id, code: _port);
            LastError = $"目标会话的代理未连接（{_endpoint}）。请确认代理已启动并完成认证。";
            return false;
        }

        var frame = new CommandFrame
        {
            Id = command.Id,
            CreatedAt = command.CreatedAt,
            ControllerUser = command.ControllerUser,
            Tasks = new List<TaskConfig>(),
            ShutdownAfterDone = command.ShutdownAfterDone,
            ShutdownDelaySeconds = command.ShutdownDelaySeconds,
            EnableTimeoutScreenshot = command.EnableTimeoutScreenshot,
            EnableLogErrorScreenshot = command.EnableLogErrorScreenshot,
            EnableModelLogErrorScreenshot = command.EnableModelLogErrorScreenshot,
            PreWaitDoneForOrder = command.PreWaitDoneForOrder,
            NotifyOnTaskDone = false,
            NotifyOnAllDone = false,
            IncludeStatsRuns = true,
        };
        var mas = command.Tasks.Any(t => t.Enabled && t.MasPlugin != null);
        CancellationTokenSource? round = null;
        var remoteStreams = new List<AgentMasDuplexStream>();
        var remoteAssets = new List<AgentMasAssetUpload>();
        var remoteRuns = new List<RemoteRun>();
        var remoteManifests = new List<RemoteManifestSnapshot>();
        try
        {
            if (mas)
            {
                var localTarget = RdpTargets.IsLocal(CaptureHost, command.Id);
                generation ??= _server.CurrentGeneration;
                if (generation == null || !_server.IsCurrentGeneration(generation))
                    throw new InvalidOperationException("通道代理连接已变更，请重新连接后再执行 MAS 任务。");
                if (localTarget)
                {
                    if (_server.CurrentMasAgent(generation) <= 0)
                        throw new InvalidOperationException("目标通道代理版本过旧，未提供 MAS 执行能力。请更新本机通道代理并重新连接。");
                    if (TaskConfig.BindMas == null)
                        throw new InvalidOperationException("MAS 宿主未初始化");
                }
                else
                {
                    if (!MasRemoteTransport.Enabled)
                        throw new InvalidOperationException("跨电脑 MAS 执行尚未完成真机验证，当前版本默认关闭；请在目标电脑上运行 Yomori，或改用本机通道。");
                    var rejection = _server.DescribeRemoteMasRejection(generation);
                    if (rejection.Length > 0) throw new InvalidOperationException(rejection);
                    var sidText = _server.CurrentMasAccountSid(generation);
                    if (sidText is null) throw new InvalidOperationException("目标代理未上报有效的账户 SID，无法绑定跨机执行账户。");
                }
                round = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            }
            foreach (var task in command.Tasks)
            {
                if (task.Enabled && task.MasPlugin != null)
                {
                    if (RdpTargets.IsLocal(CaptureHost, command.Id))
                    {
                        var localPackage = MasPluginResolver.Resolve(task, remote: false);
                        RequireMasInheritAdminCapability(generation, localPackage);
                        var bound = TaskConfig.BindMas!(task, _server.CurrentMasAgent(generation!), _server.CurrentWindowsSession(generation) ?? 0,
                            () => _server.IsCurrentGeneration(generation), round!.Token);
                        RequireMasInheritAdminCapability(generation, localPackage);
                        if (ReferenceEquals(bound, task)) bound = task.Clone();
                        bound.MasProfileJson = null;
                        frame.Tasks.Add(bound);
                    }
                    else
                    {
                        if (MasPluginResolver.IsCommunity(task))
                            throw new InvalidOperationException("社区 MAS 插件仅支持本机执行，不能用于跨电脑或远端通道。");
                        var packageName = task.MasPlugin!;
                        var targetPackage = MasComponents.FindTarget(packageName);
                        if (targetPackage is null || !targetPackage.SupportsExecution)
                            throw new InvalidOperationException($"插件 {packageName} 未声明可执行能力或不在当前组件清单中。");
                        MasComponents.RequireRemoteCompatible(targetPackage);
                        var adminRejection = _server.DescribeRemoteMasRejection(generation, targetPackage.InheritAdmin);
                        if (adminRejection.Length > 0) throw new InvalidOperationException(adminRejection);
                        var assetSources = ResolveRemoteAssets(targetPackage);
                        var manifest = CaptureRemoteManifest(targetPackage, assetSources);
                        remoteManifests.Add(manifest);
                        foreach (var source in assetSources)
                        {
                            RequireRemoteManifestCurrent(manifest);
                            _ = MasComponents.TrustedAssetUrl(source.PackageName, source.Runtime);
                        }
                        RequireRemoteManifestCurrent(manifest);
                        var executionId = MasRemoteTransport.NewExecutionId();
                        var prepared = MasRemoteTransport.PrepareRemoteTask(task, targetPackage.Name, targetPackage.Module,
                            targetPackage.Runtime.Hash, targetPackage.Plugin.Hash, executionId);
                        var sidText = _server.CurrentMasAccountSid(generation!);
                        if (sidText is null) throw new InvalidOperationException("目标代理未上报有效的账户 SID，无法绑定跨机执行账户。");
                        var sid = new SecurityIdentifier(sidText);
                        var stream = _server.CreateRemoteMasStream(generation!, command.Id, executionId, sidText,
                            targetPackage.InheritAdmin);
                        remoteStreams.Add(stream);
                        var plans = new List<RemoteAssetPlan>();
                        foreach (var source in assetSources)
                        {
                            var upload = _server.CreateMasAssetUpload(generation!, command.Id, executionId, sidText,
                                source.Asset.Name, source.Asset.Hash, source.Asset.Bytes, targetPackage.InheritAdmin);
                            remoteAssets.Add(upload);
                            plans.Add(new RemoteAssetPlan(upload, source.PackageName, source.Runtime));
                        }
                        using (var beginTimeout = CancellationTokenSource.CreateLinkedTokenSource(round!.Token))
                        {
                            beginTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                            foreach (var plan in plans)
                            {
                                RequireRemoteManifestCurrent(manifest);
                                _server.SendMasAssetBegin(plan.Upload, beginTimeout.Token);
                            }
                        }
                        frame.Tasks.Add(prepared);
                        remoteRuns.Add(new RemoteRun(task.Clone(), sid, stream, plans, manifest));
                    }
                }
                else
                {
                    // Disabled MAS tasks and ordinary tasks can still carry an old encrypted
                    // profile in their source object. Never forward it or mutate the original.
                    var copy = task.Clone();
                    copy.MasProfileJson = null;
                    frame.Tasks.Add(copy);
                }
            }
        }
        catch (Exception prepareError)
        {
            FailureLog.Write("mas.dispatch.prepare", prepareError, command.Id);
            CleanupRemoteAssets(remoteAssets);
            CleanupRemoteStreams(remoteStreams);
            round?.Cancel();
            round?.Dispose();
            LastError = $"MAS 任务准备失败：{prepareError.Message}";
            return false;
        }

        var sent = false;
        var error = string.Empty;
        CancellationTokenSource? previousRound = null;
        try
        {
            lock (_gate)
            {
                foreach (var manifest in remoteManifests)
                    RequireRemoteManifestCurrent(manifest);
                sent = _server.SendCommand(frame, out error, generation);
                if (sent)
                {
                    // Keep the gate until the gateway knows the new command id, so a fast status
                    // frame cannot be dropped between SendCommand and ResetStatus.
                    previousRound = _masRound;
                    // ResetStatus calls EndLogAnalysis for the old id; detach the old round
                    // first so it is cancelled once, after the new command was accepted.
                    _masRound = null;
                    ResetStatus(command.Id);
                    _masRound = round;
                    _captureModelErrors = command.EnableModelLogErrorScreenshot;
                    if (_logProjector is not null)
                    {
                        _logProjector.ConfigureTasks(command.Tasks, command.EnableModelLogErrorScreenshot, command.Id);
                        _logProjector.SetKeywords(command.Tasks.SelectMany(task => task.ExternalLogKeywords ?? new List<string>())
                            .Where(keyword => !string.IsNullOrWhiteSpace(keyword)).ToArray());
                        _analyzeLogs = command.Tasks.Any(task => task.Enabled && task.ExternalLogActive);
                    }
                }
            }
        }
        catch (Exception sendError)
        {
            CleanupRemoteAssets(remoteAssets);
            CleanupRemoteStreams(remoteStreams);
            round?.Cancel();
            round?.Dispose();
            FailureLog.Write("agent-gateway.send-command", sendError, command.Id, _port);
            LastError = $"向代理 {_endpoint} 下发指令失败：{sendError.Message}";
            return false;
        }
        if (!sent)
        {
            CleanupRemoteAssets(remoteAssets);
            CleanupRemoteStreams(remoteStreams);
            round?.Cancel();
            round?.Dispose();
            LastError = $"向代理 {_endpoint} 下发指令失败：{error}";
            return false;
        }

        // Only after the new command was accepted by the server do we stop the previous MAS
        // round. A rejected/offline send must leave the old round and its account lock intact.
        if (!ReferenceEquals(previousRound, round))
        {
            // Cancellation asks the old host to send stop_requested and release its account lock.
            // A new worker that arrives earlier sees "busy" and retries through the normal
            // account-lease handshake until the old lock is released.
            try { previousRound?.Cancel(); }
            catch (ObjectDisposedException)
            {
                FailureLog.Write("agent-gateway.cancel-old-round", level: FailureLog.Level.Info);
            }
            previousRound?.Dispose();
        }
        if (remoteRuns.Count > 0 && round is not null)
        {
            var token = round.Token;
            foreach (var remote in remoteRuns)
                _ = RunRemoteMasAsync(remote, generation!, command.Id, token);
        }
        return true;
    }

    /// <summary>
    /// 远端执行只使用当前受信目标清单中的运行时、主包和其声明的服务依赖，
    /// 不读取主控本机已安装的组件版本；任一依赖缺失、提权、摘要或模块不匹配即拒绝。
    /// </summary>
    internal static List<(string PackageName, bool Runtime, MasComponents.Asset Asset)> ResolveRemoteAssets(
        MasComponents.Package targetPackage) =>
        ResolveRemotePackages(targetPackage)
            .Select(source => (source.Package.Name, source.Runtime, source.Asset))
            .ToList();

    private static List<(MasComponents.Package Package, bool Runtime, MasComponents.Asset Asset)> ResolveRemotePackages(
        MasComponents.Package targetPackage)
    {
        if (targetPackage is null) throw new ArgumentNullException(nameof(targetPackage));
        var result = new List<(MasComponents.Package Package, bool Runtime, MasComponents.Asset Asset)>();
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);

        void Add(MasComponents.Package package, bool runtime, MasComponents.Asset asset)
        {
            if (asset is null || string.IsNullOrWhiteSpace(asset.Name) ||
                !MasRemoteTransport.IsDigest(asset.Hash) || asset.Bytes <= 0)
                throw new InvalidOperationException("MAS 组件清单校验值无效。");
            var expectedName = runtime ? "mas-runtime" : package.Name;
            if (!string.Equals(asset.Name, expectedName, StringComparison.Ordinal))
                throw new InvalidOperationException("MAS 组件清单条目与包名不一致。");
            var key = (runtime ? "runtime:" : "plugin:") + package.Name;
            if (seen.TryGetValue(key, out var existing))
            {
                if (!string.Equals(existing, asset.Hash, StringComparison.Ordinal))
                    throw new InvalidOperationException("MAS 组件在同一执行中声明了冲突版本。");
                return;
            }
            seen.Add(key, asset.Hash);
            result.Add((package, runtime, asset));
        }

        Add(targetPackage, true, targetPackage.Runtime);
        Add(targetPackage, false, targetPackage.Plugin);
        var visited = new HashSet<string>(StringComparer.Ordinal) { PackageKey(targetPackage) };
        var pending = new Queue<MasComponents.Package>();
        pending.Enqueue(targetPackage);
        while (pending.TryDequeue(out var owner))
        {
            foreach (var service in owner.ServicePlugins)
            {
                if (string.Equals(service.Package, owner.Name, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"MAS 服务插件 {service.Name} 不能引用所属组件 {owner.Name} 自身。");
                var dependency = MasComponents.FindTarget(service.Package)
                    ?? throw new InvalidOperationException(
                        $"MAS 服务插件 {service.Name} 的必需依赖 {service.Package} 不在当前受信组件目录中。");
                if (dependency.RequiresElevation)
                    throw new InvalidOperationException(
                        $"MAS 服务插件 {service.Name} 的依赖 {dependency.Name} 需要提权，跨机执行不可用。");
                if (!MasRemoteTransport.IsDigest(service.Hash) ||
                    !string.Equals(dependency.Plugin.Hash, service.Hash, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"MAS 服务插件 {service.Name} 的依赖 {dependency.Name} 受信版本摘要不匹配。");
                if (!ServiceModuleBelongs(service.Module, dependency.Module))
                    throw new InvalidOperationException(
                        $"MAS 服务插件 {service.Name} 的模块不属于依赖 {dependency.Name}。");
                Add(dependency, false, dependency.Plugin);
                if (visited.Add(PackageKey(dependency))) pending.Enqueue(dependency);
            }
        }
        foreach (var source in result)
        {
            if (!ReferenceEquals(MasComponents.FindTarget(source.Package.Name), source.Package))
                throw new InvalidOperationException("MAS 组件清单在准备期间已刷新，请重新派发任务。");
        }
        return result;

        static string PackageKey(MasComponents.Package package) =>
            package.Name + "\0" + package.Plugin.Hash;
    }

    private static RemoteManifestSnapshot CaptureRemoteManifest(
        MasComponents.Package targetPackage,
        IReadOnlyList<(string PackageName, bool Runtime, MasComponents.Asset Asset)> sources)
    {
        if (!ReferenceEquals(MasComponents.FindTarget(targetPackage.Name), targetPackage))
            throw RefreshedManifest();
        var packages = new List<MasComponents.Package> { targetPackage };
        foreach (var source in sources)
        {
            var current = MasComponents.FindTarget(source.PackageName);
            if (current is null)
                throw RefreshedManifest();
            var expected = source.Runtime ? current.Runtime : current.Plugin;
            if (!Equals(expected, source.Asset))
                throw RefreshedManifest();
            if (!packages.Any(package => ReferenceEquals(package, current)))
                packages.Add(current);
        }
        return new RemoteManifestSnapshot(targetPackage, packages);
    }

    private static void RequireRemoteManifestCurrent(RemoteManifestSnapshot manifest)
    {
        var current = MasComponents.FindTarget(manifest.Root.Name);
        if (!ReferenceEquals(current, manifest.Root))
            throw RefreshedManifest();
        MasComponents.RequireRemoteCompatible(current);
        foreach (var package in manifest.Packages)
        {
            if (!ReferenceEquals(MasComponents.FindTarget(package.Name), package))
                throw RefreshedManifest();
        }
    }

    private static InvalidOperationException RefreshedManifest() =>
        new("MAS 组件清单在派发前已刷新，请重新派发任务。");

    private void RequireMasInheritAdminCapability(string? generation, MasComponents.Package? package)
    {
        if (package is not { InheritAdmin: true }) return;
        var rejection = _server.DescribeMasInheritAdminRejection(generation);
        if (rejection.Length > 0) throw new InvalidOperationException(rejection);
    }

    private static bool ServiceModuleBelongs(string moduleSpec, string packageModule)
    {
        var separator = moduleSpec.IndexOf(':');
        if (separator <= 0 || moduleSpec.IndexOf(':', separator + 1) >= 0) return false;
        var moduleRoot = moduleSpec[..separator];
        return string.Equals(moduleRoot, packageModule, StringComparison.Ordinal) ||
            moduleRoot.StartsWith(packageModule + ".", StringComparison.Ordinal);
    }

    private static void CleanupRemoteStreams(List<AgentMasDuplexStream> streams)
    {
        foreach (var stream in streams)
        {
            try
            {
                stream.CancelFromServer("dispatch-failed", notifyPeer: false);
                stream.Dispose();
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.remote.cleanup", error, stream.ExecutionId);
            }
        }
        streams.Clear();
    }

    private static void CleanupRemoteAssets(List<AgentMasAssetUpload> uploads)
    {
        foreach (var upload in uploads)
        {
            try { upload.CancelFromServer("dispatch-failed", notifyPeer: true); }
            catch (Exception error) { FailureLog.Write("mas.remote.asset-cleanup", error, upload.ExecutionId); }
        }
        uploads.Clear();
    }

    private async Task RunRemoteMasAsync(RemoteRun run, string generation, string commandId, CancellationToken token)
    {
        try
        {
            foreach (var plan in run.Assets)
            {
                token.ThrowIfCancellationRequested();
                if (!_server.IsCurrentGeneration(generation))
                    throw new IOException("目标代理连接已变更，取消跨机 MAS 执行。");
                RequireRemoteManifestCurrent(run.Manifest);
                var zip = Path.Combine(Path.GetTempPath(), $"yomori-mas-asset-{Guid.NewGuid():N}.zip");
                try
                {
                    await MasComponents.DownloadTrustedAssetAsync(plan.PackageName, plan.Runtime, zip, Network, token)
                        .ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    RequireRemoteManifestCurrent(run.Manifest);
                    await using var file = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read,
                        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await plan.Upload.UploadAsync(file, token).ConfigureAwait(false);
                }
                finally
                {
                    try { File.Delete(zip); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        FailureLog.Write("mas.remote.asset-temp", error, plan.Upload.ExecutionId);
                    }
                }
            }
            await _server.WaitRemoteMasReadyAsync(run.Stream, token).ConfigureAwait(false);
            if (!_server.IsCurrentGeneration(generation))
                throw new IOException("目标代理连接已变更，取消跨机 MAS 执行。");
            await MasRunHost.RunRemoteAsync(run.Task, run.Sid, run.Stream, token).ConfigureAwait(false);
            run.Stream.MarkCompleted();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FailureLog.Write("mas.remote.cancelled", correlation: commandId, code: _port, level: FailureLog.Level.Info);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.remote.host", error, commandId, _port);
        }
        finally
        {
            foreach (var plan in run.Assets)
            {
                try { plan.Upload.CancelFromServer("run-cleanup", notifyPeer: true); }
                catch (Exception error) { FailureLog.Write("mas.remote.asset-cleanup", error, plan.Upload.ExecutionId); }
            }
            try { run.Stream.Dispose(); }
            catch (Exception error) { FailureLog.Write("mas.remote.dispose", error, commandId, _port); }
        }
    }

    /// <summary>TCP 会话有 ack：代理收到指令立刻回一帧。</summary>
    public bool SupportsAck => true;

    /// <summary>
    /// 取指定指令的 ack 帧；还没到就返回 <c>null</c>。
    ///
    /// <para>为什么要等这一帧：代理收到指令立刻回 ack，<c>ok=false</c> 表示它正忙着上一轮、
    /// 这条指令被整条丢掉。不等的话主控照样把界面切到"运行中"，而真正在跑的是上一批 ——
    /// 之后所有事件都对不上，用户看到的是"点了没反应"或"卡在运行中"。</para>
    /// </summary>
    public AckFrame? TryReadAck(string commandId)
    {
        var ack = _server.LastAck;
        return ack is not null && string.Equals(ack.Id, commandId, System.StringComparison.Ordinal)
            ? ack
            : null;
    }

    public void ResetStatus(string commandId)
    {
        lock (_gate)
        {
            if (string.Equals(_currentId, commandId, StringComparison.Ordinal)) return;
            EndLogAnalysis(_currentId);
            _currentId = commandId ?? string.Empty;
            _latestStatus = null;
            _unreadLogOverflow.End();
            _malformedStatusCollections.End();
            _tickFailure.End(recovered: false);
            _logs.Clear();
            _lastLogSeq = 0;
            _maxLogSeq = 0;
            _rawLogSeq = 0;
            _lastModelCaptureSeq = 0;
            _logProjector?.Reset();
        }
        LastError = string.Empty;
    }

    public void EndLogAnalysis(string commandId)
    {
        lock (_gate)
        {
            if (!string.Equals(commandId, _currentId, StringComparison.Ordinal)) return;
            _server.CancelRemoteMas(commandId, "round-ended");
            _masRound?.Cancel();
            _masRound?.Dispose();
            _masRound = null;
            _captureModelErrors = false;
            if (_logProjector is null) return;
            _analyzeLogs = false;
            _modelAcquireFailure.End(recovered: false);
            ReleaseLogModel(_logProjector);
        }
    }

    private void ReleaseLogModel(AgentLogProjector projector)
    {
        var usage = projector.ModelUsage;
        projector.ModelUsage = null;
        try { usage?.Dispose(); }
        catch (Exception error) { FailureLog.Write("agent-gateway.release-log-model", error, _currentId, _port); }
    }

    public RdpStatus? TryReadStatus()
    {
        lock (_gate)
        {
            var frame = _latestStatus;
            if (frame is null || !string.Equals(frame.Id, _currentId, System.StringComparison.Ordinal))
            {
                return null;
            }

            _malformedStatusCollections.Observe((frame.Events is null ? 1 : 0) + (frame.CandidateProcesses is null ? 2 : 0), frame.Id);
            return new RdpStatus
            {
                CommandId = frame.Id,
                AgentUser = frame.AgentUser,
                AgentVersion = frame.AgentVersion,
                Phase = frame.Phase,
                TerminalOutcome = frame.TerminalOutcome,
                SourceGeneration = frame.SourceGeneration,
                StatusText = frame.StatusText,
                CurrentTask = frame.CurrentTask,
                Progress = frame.Progress,
                Total = frame.Total,
                ElapsedSeconds = frame.ElapsedSeconds,
                UpdatedAt = frame.UpdatedAt,
                Machine = frame.Machine,
                Events = frame.Events is null ? [] : new List<RdpTaskEvent>(frame.Events),
                LiveLogProtocol = frame.LiveLogProtocol,
                LiveLogError = frame.LiveLogError,
                CandidateProcesses = frame.CandidateProcesses is null ? [] : new List<RdpCandidateProcess>(frame.CandidateProcesses),
            };
        }
    }

    public bool TryReadLiveLogs(string commandId, ref long byteOffset, out List<RdpLiveLog> logs)
    {
        logs = new List<RdpLiveLog>();
        lock (_gate)
        {
            if (!string.Equals(commandId, _currentId, StringComparison.Ordinal)) return false;
            // 心跳 / 日志中断（缺口 #6）：这条 1 Hz 的读路径是唯一稳定的节拍源 ——
            // 代理侧不会知道主控面板上已经多久没刷新了，只有这里能补。
            // 必须在取快照**之前**入队，否则这一拍补出来的行要等下一拍才显示。
            if (_logProjector is not null && Volatile.Read(ref _disposed) == 0)
            {
                LogFrame? template = null;
                foreach (var queued in _logs)
                {
                    if (string.Equals(queued.Id, _currentId, System.StringComparison.Ordinal))
                    {
                        template = queued;
                    }
                }

                try
                {
                    var source = template ?? new LogFrame { Id = _currentId };
                    foreach (var tick in _logProjector.Tick(source, _maxLogSeq + 1, CurrentRunIsTerminal)) EnqueueProjected(tick);
                    _tickFailure.End(recovered: true);
                }
                catch (Exception error) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.agent-session-gateway.try-read-live-logs.5a1223b1", handledRoute: true);
                    _tickFailure.Report(error, _currentId);
                }
                // The remote run may continue during a disconnect. Resume only when new logs arrive.
                if (!_server.IsOnline) ReleaseLogModel(_logProjector);
            }

            var seq = byteOffset;
            foreach (var frame in _logs)
            {
                if (!string.Equals(frame.Id, _currentId, System.StringComparison.Ordinal)) continue;
                if (frame.Seq <= seq) continue;
                seq = frame.Seq;
                logs.Add(new RdpLiveLog
                {
                    CommandId = frame.Id,
                    Seq = frame.Seq,
                    Time = frame.Time,
                    TaskName = frame.TaskName,
                    Message = frame.Message,
                    ArchiveMessage = frame.ArchiveMessage,
                    AnalysisErrors = frame.AnalysisErrors,
                    AnalysisComplete = frame.AnalysisComplete,
                    AnalysisModelIdentity = frame.AnalysisModelIdentity,
                    AnalysisModelGeneration = frame.AnalysisModelGeneration,
                    CaptureTail = frame.CaptureTail,
                    CaptureConnectionGeneration = frame.CaptureConnectionGeneration,
                    RawCaptureId = frame.RawCaptureId,
                    Level = frame.Level,
                    IsAbnormal = frame.IsAbnormal,
                    Compact = frame.Compact,
                    Kind = frame.Kind,
                });
            }

            _lastLogSeq = Math.Max(_lastLogSeq, seq);
            byteOffset = _lastLogSeq;
            if (_lastLogSeq >= _maxLogSeq) _unreadLogOverflow.Observe(0);
            return logs.Count > 0 || _latestStatus is not null;
        }
    }

    // Access under _gate. The latest status and projected log queue share the same command ID.
    private bool CurrentRunIsTerminal => _latestStatus is { } status &&
        (status.Phase is "done" or "stopped" or "error" ||
         status.Events?.Any(e => e?.Kind == RdpEventKinds.Finished) == true);

    internal string? TryCaptureModelLogError(string commandId, RdpLiveLog log)
    {
        if (log.CommandId != commandId || log.CaptureTail == 0 || log.AnalysisErrors.Count == 0 ||
            !string.IsNullOrEmpty(log.RawCaptureId)) return null;
        lock (_gate)
        {
            if (_disposed != 0 || !_captureModelErrors || commandId != _currentId || CurrentRunIsTerminal ||
                log.Seq <= _lastModelCaptureSeq) return null;
            _lastModelCaptureSeq = log.Seq;
        }

        var captureId = Guid.NewGuid().ToString("N")[..12];
        return _server.SendLogErrorCapture(commandId, log.TaskName, captureId, log.CaptureTail, log.CaptureConnectionGeneration)
            ? captureId : null;
    }

    public bool SupportsPause => _server.SupportsPause;

    public bool WritePause(string commandId, bool paused) => _server.SendPause(commandId, paused);

    public bool WriteStop(string commandId, bool emergency)
    {
        LastError = string.Empty;
        if (!_server.SendStop(commandId, emergency))
        {
            LastError = $"向代理 {_endpoint} 下发停止失败：会话已断开。";
            return false;
        }

        return true;
    }

    /// <summary>取出本轮到达的统计快照（由主控落盘）。</summary>
    public List<StatsFrame> DrainStats()
    {
        lock (_gate)
        {
            var result = new List<StatsFrame>(_stats);
            _stats.Clear();
            return result;
        }
    }

    /// <summary>取出本轮到达的超时截图（由主控落盘）。</summary>
    public List<ShotFrame> DrainShots()
    {
        lock (_gate)
        {
            var result = new List<ShotFrame>(_shots);
            _shots.Clear();
            return result;
        }
    }

    private Task PumpAsync(CancellationToken token) => Task.WhenAll(
        ReadAllAsync(_server.Statuses, "agent-gateway.read-status", token),
        ReadAllAsync(_server.Logs, "agent-gateway.read-logs", token),
        ReadAllAsync(_server.Stats, "agent-gateway.read-stats", token),
        ReadAllAsync(_server.Shots, "agent-gateway.read-shots", token));

    private async Task ReadAllAsync<T>(ChannelReader<T> reader, string stage, CancellationToken token)
    {
        try
        {
            await foreach (var frame in reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (token.IsCancellationRequested) return;
                HandleIncomingFrame(frame);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-session-gateway.read-all-async.0fa202c9", handledRoute: true);
        }
        catch (Exception error) { FailureLog.Write(stage, error, _server.ChannelId, _port); }
    }

    private void HandleIncomingFrame<T>(T frame)
    {
        try
        {
            bool terminalMas = false;
            string? terminalMasId = null;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                switch (frame)
                {
                    case StatusFrame status:
                        if (string.Equals(status.Id, _currentId, StringComparison.Ordinal))
                        {
                            _latestStatus = status;
                            if (CurrentRunIsTerminal)
                            {
                                terminalMas = true;
                                terminalMasId = status.Id;
                            }
                        }
                        break;
                    case LogFrame log:
                        if (!string.Equals(log.Id, _currentId, StringComparison.Ordinal) || log.Seq <= _rawLogSeq) break;
                        _rawLogSeq = log.Seq;
                        if (_analyzeLogs && _logProjector is { ModelUsage: null } projector)
                        {
                            try
                            {
                                projector.ModelUsage = TaskLogModel.Acquire();
                                _modelAcquireFailure.End(recovered: true);
                            }
                            catch (Exception error) {
                                if (FailureLog.HandledRouteTraceEnabled)
                                    FailureLog.Write("catch-route.delegated.agent-session-gateway.handle-incoming-fra.9f6d20cf", handledRoute: true);
                                _modelAcquireFailure.Report(error, log.Id);
                            }
                        }
                        foreach (var projected in ProjectIncomingLog(log)) EnqueueProjected(projected);
                        break;
                    case StatsFrame stats:
                        _stats.Enqueue(stats);
                        while (_stats.Count > 16) _stats.Dequeue();
                        break;
                    case ShotFrame shot:
                        _shots.Enqueue(shot);
                        while (_shots.Count > 16) _shots.Dequeue();
                        break;
                }
            }

            // 落盘在锁外做，避免磁盘等待阻塞状态读取。
            if (terminalMas && terminalMasId is not null)
                _server.CancelRemoteMas(terminalMasId, "command-terminal");
            if (frame is StatsFrame statsToSave) _statsSink?.Invoke(statsToSave);
            if (frame is ShotFrame shotToSave) _shotSink?.Invoke(shotToSave);
        }
        catch (Exception error)
        {
            var (operation, id) = frame switch
            {
                LogFrame log => ("agent-gateway.project-log", log.Id),
                StatsFrame stats => ("agent-gateway.save-stats", stats.Id),
                ShotFrame shot => ("agent-gateway.save-shot", shot.Id),
                StatusFrame status => ("agent-gateway.apply-status", status.Id),
                _ => ("agent-gateway.handle-frame", _server.ChannelId),
            };
            FailureLog.Write(operation, error, id, _port);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); }
        catch (Exception error) { FailureLog.Write("agent-gateway.cancel", error, _server.ChannelId, _port); }
        try
        {
            if (!_pumpTask.Wait(TimeSpan.FromSeconds(2)))
                FailureLog.Write("agent-gateway.stop-timeout", correlation: _server.ChannelId, code: _port, elapsedMs: 2_000);
        }
        catch (Exception error) { FailureLog.Write("agent-gateway.stop", error, _server.ChannelId, _port); }
        string? activeCommand = null;
        lock (_gate)
        {
            _analyzeLogs = false;
            activeCommand = _currentId;
            _masRound?.Cancel();
            _masRound?.Dispose();
            _masRound = null;
            if (_logProjector is not null) ReleaseLogModel(_logProjector);
            _unreadLogOverflow.End();
            _malformedStatusCollections.End();
            _tickFailure.End(recovered: false);
            _modelAcquireFailure.End(recovered: false);
            try { _logProjector?.EndDiagnostics(); }
            catch (Exception error) { FailureLog.Write("agent-gateway.end-log-diagnostics", error, _server.ChannelId, _port); }
        }
        if (!string.IsNullOrEmpty(activeCommand))
            _server.CancelRemoteMas(activeCommand, "gateway-disposed");
        _cts.Dispose();
    }

    private IReadOnlyList<LogFrame> ProjectIncomingLog(LogFrame frame)
    {
        if (_logProjector is not null)
        {
            try { return _logProjector.Project(frame); }
            catch (Exception error)
            {
                FailureLog.Write("agent-gateway.project-log-fallback", error, frame.Id);
                frame.ArchiveMessage ??= frame.Message;
                frame.Message = string.Empty;
            }
        }
        return new[] { frame };
    }

    private void EnqueueProjected(LogFrame frame)
    {
        frame.Seq = ++_maxLogSeq;
        _logs.Enqueue(frame);
        while (_logs.Count > 4000)
        {
            var removed = _logs.Dequeue();
            if (removed.Seq > _lastLogSeq) _unreadLogOverflow.Observe(4000, removed.Id);
        }
    }
}
