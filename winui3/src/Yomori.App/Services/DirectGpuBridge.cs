// -*- coding: utf-8 -*-
// 纯跨会话共享显存直传桥接器（Direct GPU — 严格无静默回退）：
//   - 仅走 Composition Swapchain 直呈路径（present:<luid>:<name>），不再静默降级旧 KeyedMutex 路径；
//   - 已出画面的连接遇到 GPU 写入超时时尝试换绑。终止错误通过 FatalError 透出给 RdpView。
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

public delegate bool DirectBgraSpanConsumer(ReadOnlySpan<byte> pixels, uint width, uint height, uint stride);

public enum DirectTickOutcome
{
    /// <summary>正在建立远端会话、等待副会话代理上线或等待首个非黑直呈帧（显示显式进度文案，不偷画 RDP）。</summary>
    Starting,
    /// <summary>代理健康但桌面静止或本拍无新帧，保留上一帧。</summary>
    KeepLastFrame,
    /// <summary>Composition Swapchain 已提交新的共享显存帧。</summary>
    NewDirectFrame,
    /// <summary>显存直传发生致命错误或超时：调用方直接在界面显式报错（绝不回退 RDP）。</summary>
    Fatal,
}

public readonly record struct DirectGpuAgentWakeResult(
    bool Ok,
    bool TaskMissing,
    string TaskName,
    string? Error);

internal enum PublisherStopStatus
{
    Pending, WorkerJoined, NoPublisher, DifferentPublisher, UnverifiedAck, Rejected, Unconfirmed,
}

internal readonly record struct PublisherStopEvidence(string Generation, string StartRequest, PublisherStopStatus Status);

public sealed class DirectGpuBridge : IDisposable
{
    private const long StartupTimeoutMs = 25_000;
    private const long AgentWakeDelayMs = 1_500;
    private const int MinWarmupNonBlackSamples = 8;
    private const long NonBlackRecheckIntervalMs = 300;
    private const long WgcResetMinIntervalMs = 800;
    private const int MaxStaleWgcResets = 6;
    private const long HeartbeatStaleMs = 5000;
    private const string RecoveryAgentVersion = "3.2.10";

    private readonly string _channelSlug;
    private readonly string _targetUser;
    private readonly uint _width;
    private readonly uint _height;
    private readonly int _targetFps;
    private readonly RdpEmbeddedClient _client;
    private readonly Func<AgentSessionServer?> _serverProvider;
    private readonly Func<DirectGpuAgentWakeResult>? _wakeAgent;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<int, (bool Active, int FpsCap)> _previewConsumers = new();
    private bool _previewActive;

    private DirectGpuControlBlock? _ctrl;
    private string? _targetUserSid;
    private WeakReference<RdpD3DRenderer>? _boundRenderer;
    private static long _nextGpuSharedGeneration;
    private long _gpuSharedGeneration;
    internal long TextureGeneration => Interlocked.Read(ref _gpuSharedGeneration);
    internal int EffectivePreviewCap => _previewActive ? Volatile.Read(ref _lastLoggedFpsCap) : 0;
    internal Action<string>? CadenceLog => _log;
    private bool _agentStarted;
    private long _startupDeadline;
    private long _waitAgentSinceTick;
    private bool _agentWakeAttempted;
    private bool _agentWakeInFlight;
    private uint _boundWidth, _boundHeight;
    private bool _rpcInFlight;
    private bool _waitingAgentLogged;
    private bool _fatal;
    private string? _fatalError;
    private string _statusMessage = "显存直传初始化中：正在建立远端会话…";
    private long _nextAttemptTick;
    private long _lastNonBlackCheckTickMs;
    private long _lastWgcResetTickMs;
    private bool _warmupVerified;
    private bool _wgcResetInFlight;
    private int _wgcResetCount;
    private bool _suppressed;
    private bool _suppressAllowed = true;
    private int _tempUnsuppressCount;
    private bool _lastLoggedPaused;
    private int _lastLoggedFpsCap = -1;
    private DirectGpuReadiness? _readiness;
    private DirectGpuRecovery? _recovery;
    private Task<bool>? _legacyRecoveryProbe;
    private readonly DirectGpuDesktopWait _desktopWait = new();
    private Task<(bool IsWaiting, bool SecureDesktop)>? _legacyDesktopWaitProbe;
    private bool _hasPresented;
    private long _lastPresentedSequence = -1;
    private (AgentSessionServer Server, string Generation, string StartRequest)? _publisher;
    private PublisherStopEvidence? _publisherStopEvidence;
    private int _disposed;

    // Independent of the view's local GPU resource state. A joined worker is not
    // a claim that the graphics driver has synchronously reclaimed all memory.
    internal PublisherStopEvidence? PublisherStopSnapshot
    {
        get { lock (_gate) return _publisherStopEvidence; }
    }

    public DirectGpuBridge(
        string channelSlug,
        string targetUser,
        uint width,
        uint height,
        RdpEmbeddedClient client,
        Func<AgentSessionServer?> serverProvider,
        Action<string>? log = null,
        int targetFps = 60,
        Func<DirectGpuAgentWakeResult>? wakeAgent = null)
    {
        _channelSlug = channelSlug;
        _targetUser = targetUser;
        _width = width;
        _height = height;
        _client = client;
        _serverProvider = serverProvider;
        _log = log;
        _targetFps = Math.Clamp(targetFps, 5, 60);
        _wakeAgent = wakeAgent;
    }

    public bool IsSuppressed => Volatile.Read(ref _suppressed);
    internal long? LastPresentedSequence
    {
        get
        {
            var sequence = Interlocked.Read(ref _lastPresentedSequence);
            return sequence < 0 ? null : sequence;
        }
    }
    public uint Width => _width;
    public uint Height => _height;
    public long PreferredAdapterLuid
    {
        get { lock (_gate) return _disposed == 0 && !_fatal ? _readiness?.AdapterLuid ?? 0 : 0; }
    }
    public bool IsGpuActive
    {
        get
        {
            lock (_gate) return _disposed == 0 && _recovery is null && _ctrl is { ProducerOnline: true, IsGpuSharedActive: true }
                && !Volatile.Read(ref _fatal);
        }
    }
    internal bool WindowSessionActive => Volatile.Read(ref _disposed) == 0 && !IsFatal && _client.State == RdpClientState.Connected;
    public bool IsFatal => Volatile.Read(ref _fatal);
    public string? FatalError => Volatile.Read(ref _fatalError);
    public string StatusMessage => Volatile.Read(ref _statusMessage);

    private bool EffectiveSuppressAllowed =>
        Volatile.Read(ref _suppressAllowed)
        && Volatile.Read(ref _tempUnsuppressCount) == 0;

    public void SetTaskQueueActive(bool active)
    {
        // 任务执行期间保持直传状态与 RDP 输出裁剪策略不变（兼容调用方入口）。
        _ = active;
    }

    public void SetSuppressAllowed(bool allow, string reason)
    {
        var prev = Volatile.Read(ref _suppressAllowed);
        if (prev == allow) return;
        Volatile.Write(ref _suppressAllowed, allow);
        if (!allow)
            ReleaseSuppressIfActive(reason);
    }

    public void AcquireTempUnsuppress(string reason)
    {
        var c = Interlocked.Increment(ref _tempUnsuppressCount);
        if (c == 1)
            ReleaseSuppressIfActive(reason);
    }

    public void ReleaseTempUnsuppress()
    {
        Interlocked.Decrement(ref _tempUnsuppressCount);
    }

    public void UpdatePreviewConsumer(int consumerId, bool active, int fpsCap)
    {
        if (_disposed != 0) return;
        lock (_gate)
        {
            _previewConsumers[consumerId] = (active, Math.Clamp(fpsCap, 0, 60));
        }
        SyncConsumerControl();
    }

    public void RemovePreviewConsumer(int consumerId)
    {
        if (_disposed != 0) return;
        lock (_gate)
        {
            _previewConsumers.Remove(consumerId);
        }
        SyncConsumerControl();
    }

    public void RequestRepaintOnReattach()
    {
        // 切页重建 RdpD3DRenderer 时，EnsureBoundOnUi 会触发 gpu_direct_rebind 并换绑直呈缓冲。
    }

    private void SyncConsumerControl()
    {
        DirectGpuControlBlock? ctrl;
        bool anyActive = false;
        int maxFps = 0;
        lock (_gate)
        {
            ctrl = _ctrl;
            foreach (var entry in _previewConsumers.Values)
            {
                if (!entry.Active) continue;
                anyActive = true;
                if (entry.FpsCap > maxFps) maxFps = entry.FpsCap;
            }
            if (_previewActive && !anyActive && _recovery is { } recovery)
            {
                var stable = ctrl is not null && HasFreshProducer(ctrl) && HasStableRecoveryFlags(ctrl.Flags) &&
                    !_rpcInFlight && !recovery.TerminalFault;
                recovery.RememberReadyBeforeHide(stable ? _readiness : null, ctrl?.PublishedSeq ?? 0,
                    Environment.TickCount64);
            }
            _previewActive = anyActive;
        }
        if (ctrl is null) return;
        var effectiveCap = anyActive ? (maxFps > 0 ? Math.Min(maxFps, _targetFps) : _targetFps) : 0;
        ctrl.SetConsumerControl(anyActive, effectiveCap);

        var paused = !anyActive;
        if (paused != _lastLoggedPaused)
        {
            _lastLoggedPaused = paused;
            _lastLoggedFpsCap = effectiveCap;
            _log?.Invoke(paused
                ? "[direct-gpu] 主控当前无可见预览视图：显存代理已进入零拷贝休眠（CPU/GPU 占用归零，仅维持心跳）。"
                : $"[direct-gpu] 预览视图已恢复活跃：显存代理已唤醒（上限 {effectiveCap} fps）。");
        }
        else if (anyActive && effectiveCap != _lastLoggedFpsCap)
        {
            _lastLoggedFpsCap = effectiveCap;
            _log?.Invoke($"[direct-gpu] 预览视图帧率上限已切换为 {effectiveCap} fps。");
        }
    }

    internal void NotifySoftwareRenderBlocked()
    {
        FailFatal(null, "software-renderer", "当前处于软件渲染（SoftwareBitmap）模式，无法使用 DXGI 共享显存。请在「设置 → 连接 → 内嵌解码 → 画面渲染」中切回 D3D11 硬件加速（自动）。");
    }

    private void TriggerAgentWakeAsync()
    {
        var wake = _wakeAgent;
        if (wake is null || _disposed != 0)
        {
            lock (_gate) { _agentWakeInFlight = false; }
            return;
        }

        _log?.Invoke("[direct-gpu] 副会话已连接但代理尚未上线，尝试通过计划任务立即拉起副会话代理…");
        _ = Task.Run(() =>
        {
            try
            {
                var result = wake();
                if (_disposed != 0) return;

                if (result.Ok)
                {
                    _log?.Invoke($"[direct-gpu] 已触发计划任务 {result.TaskName} 拉起副会话代理，等待代理连入…");
                    lock (_gate)
                    {
                        _statusMessage = "显存直传初始化中：已拉起副会话代理，等待代理连入…";
                        _nextAttemptTick = Environment.TickCount64 + 250;
                    }
                    return;
                }

                if (result.TaskMissing)
                {
                    FailFatal(null, "agent-task-missing", $"副会话代理未运行且未找到计划任务 {result.TaskName}，请先点击「部署会话代理」后再重新连接。");
                    return;
                }

                var detail = string.IsNullOrWhiteSpace(result.Error) ? "未知错误" : result.Error;
                _log?.Invoke($"[direct-gpu] 通过计划任务 {result.TaskName} 拉起副会话代理失败：{detail}（继续等待至超时）");
                lock (_gate)
                {
                    _statusMessage = $"显存直传初始化中：拉起计划任务失败（{detail}），继续等待代理上线…";
                }
            }
            catch (Exception ex)
            {
                if (_disposed == 0)
                    FailureLog.Write("direct-gpu.wake-agent", ex, correlation: _client.DiagnosticChannelId,
                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                if (_disposed != 0) return;
                _log?.Invoke($"[direct-gpu] 拉起副会话代理计划任务异常：{ex.Message}（继续等待至超时）");
                lock (_gate)
                {
                    _statusMessage = $"显存直传初始化中：拉起计划任务异常（{ex.Message}），继续等待代理上线…";
                }
            }
            finally
            {
                lock (_gate) { _agentWakeInFlight = false; }
            }
        });
    }

    private void FailFatal(RdpD3DRenderer? renderer, string stage, string reason, Exception? fault = null,
        DirectGpuReadiness? expectedReadiness = null)
    {
        var shouldLog = false;
        lock (_gate)
        {
            if (!_fatal && (expectedReadiness is null || (_disposed == 0 &&
                ReferenceEquals(expectedReadiness, _readiness) && expectedReadiness.IsCurrentGeneration)))
            {
                _fatal = true;
                _readiness?.Cancel();
                _desktopWait.Reset();
                _legacyDesktopWaitProbe = null;
                _fatalError = reason;
                _statusMessage = $"显存直传失败：{reason}";
                shouldLog = true;
            }
        }
        if (shouldLog)
        {
            FailureLog.Write("direct-gpu." + stage, fault, _client.DiagnosticChannelId);
            try { renderer?.RestoreRdpSurface(); }
            catch (Exception ex) { FailureLog.Write("direct-gpu.fault-restore-surface", ex, _client.DiagnosticChannelId); }
            try { renderer?.ReleaseSharedTexture(); }
            catch (Exception ex) { FailureLog.Write("direct-gpu.fault-cleanup", ex, _client.DiagnosticChannelId); }
            try { _log?.Invoke($"[direct-gpu] 致命错误（未静默回退 RDP 或旧显存路径）：{reason}"); }
            catch (Exception ex) { FailureLog.Write("direct-gpu.fault-log-callback", ex, _client.DiagnosticChannelId); }
        }
    }

    private DirectGpuControlBlock? EnsureControlBlockLocked()
    {
        if (_ctrl is not null) return _ctrl;
        try
        {
            _targetUserSid = DirectGpuControlBlock.TryResolveUserSid(_targetUser, _client.DiagnosticChannelId);
            var ctrlName = DirectGpuControlBlock.BuildName(_channelSlug, _width, _height, global: true);
            _ctrl = DirectGpuControlBlock.Create(ctrlName, _width, _height, _targetUserSid, _client.DiagnosticChannelId);
            _log?.Invoke($"[direct-gpu] 已创建 64B 跨会话显存控制块 {ctrlName}（SID={_targetUserSid ?? "default"}）。");
            return _ctrl;
        }
        catch (Exception ex)
        {
            FailureLog.Write("direct-gpu.create-control-block", ex, _client.DiagnosticChannelId);
            _fatal = true;
            _fatalError = $"创建显存直传控制块失败：{ex.Message}";
            _statusMessage = $"显存直传失败：{_fatalError}";
            _log?.Invoke($"[direct-gpu] 致命错误：{_fatalError}");
            return null;
        }
    }

    /// <summary>
    /// 在 UI 线程确保当前 RdpD3DRenderer 已绑定到 Composition Swapchain 共享显存直呈并启动/换绑副会话推流。
    /// 初始化、视图切换和写入超时恢复都在这里创建直呈缓冲。
    /// </summary>
    private void EnsureBoundOnUi(RdpD3DRenderer renderer)
    {
        if (_disposed != 0 || Volatile.Read(ref _fatal) || !renderer.Initialized)
        {
            return;
        }
        if (RdpD3DRenderer.ShouldUseSoftware)
        {
            FailFatal(renderer, "software-renderer", "当前处于软件渲染（SoftwareBitmap）模式，无法使用 DXGI 共享显存直传；请在设置中切回 D3D11 硬件渲染。");
            return;
        }
        if (_client.State != RdpClientState.Connected)
        {
            if (_client.State is RdpClientState.Idle or RdpClientState.Connecting)
            {
                Volatile.Write(ref _statusMessage, "显存直传初始化中：正在建立远端会话…");
            }
            return;
        }

        DirectGpuControlBlock? ctrl;
        bool needStart;
        string? sid;
        AgentSessionServer server;
        string generation;
        DirectGpuRecovery? recovery;
        long textureGeneration;
        string publisherRequest;
        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (_startupDeadline == 0)
            {
                _startupDeadline = now + StartupTimeoutMs;
            }
            if (!_agentStarted && now >= _startupDeadline)
            {
                // 超出启动期限仍未拉起副会话显存推流
                _fatal = true;
                _fatalError = $"显存直传启动超时（{StartupTimeoutMs / 1000} 秒）：副会话代理未上线或未完成初始化，请确认目标会话已运行 Yomori 代理。";
                _statusMessage = $"显存直传失败：{_fatalError}";
                _log?.Invoke($"[direct-gpu] 致命错误：{_fatalError}");
                return;
            }
            if (!_agentStarted && now < _nextAttemptTick)
            {
                return;
            }
            if (_rpcInFlight) return;

            var sameRenderer = IsBoundRenderer(renderer);
            recovery = _recovery;
            if (_agentStarted && (recovery is null ? sameRenderer : !recovery.NeedsBind))
            {
                return;
            }

            // 未上线时先不创建共享缓冲，仅轮询等待直到启动期限；
            // 若远端会话已建立超过 AgentWakeDelayMs 代理仍未连入（例如覆盖升级停掉旧代理或先登录后部署），
            // 主动通过已注册的计划任务拉起一次代理，避免用户被迫注销副会话或在白屏上干等 25 秒。
            var serverNow = _serverProvider();
            if (serverNow is not { IsOnline: true, SupportsMcpDesktop: true } || serverNow.CurrentGeneration is not { } currentGeneration)
            {
                if (!_waitingAgentLogged)
                {
                    _waitingAgentLogged = true;
                    _log?.Invoke("[direct-gpu] 等待副会话代理上线以启动共享显存直传…");
                }
                if (_waitAgentSinceTick == 0)
                {
                    _waitAgentSinceTick = now;
                }

                var shouldTriggerWake = false;
                if (_wakeAgent is not null
                    && !_agentWakeAttempted
                    && !_agentWakeInFlight
                    && now - _waitAgentSinceTick >= AgentWakeDelayMs)
                {
                    _agentWakeAttempted = true;
                    _agentWakeInFlight = true;
                    shouldTriggerWake = true;
                    _statusMessage = "显存直传初始化中：副会话代理未上线，正在通过计划任务拉起…";
                }
                else if (!_agentWakeInFlight && !_agentWakeAttempted)
                {
                    _statusMessage = "显存直传初始化中：等待副会话代理上线…";
                }

                _nextAttemptTick = now + 300;
                if (shouldTriggerWake)
                {
                    TriggerAgentWakeAsync();
                }
                return;
            }
            if (recovery is not null && (!ReferenceEquals(serverNow, recovery.Origin.Server) ||
                currentGeneration != recovery.Origin.Generation)) return;

            ctrl = EnsureControlBlockLocked();
            if (ctrl is null) return;
            if (recovery is not null && !recovery.TryBegin(now, ctrl.PublishedSeq)) return;
            recovery?.SetStage("创建共享纹理");

            server = serverNow;
            generation = currentGeneration;
            publisherRequest = _publisher?.StartRequest ?? string.Empty;
            sid = _targetUserSid;
            needStart = !_agentStarted;
            _rpcInFlight = true;
            _readiness?.Cancel();
            _readiness = null;
            _boundRenderer = new WeakReference<RdpD3DRenderer>(renderer);
            _boundWidth = renderer.RemoteWidth;
            _boundHeight = renderer.RemoteHeight;
            _warmupVerified = false;
            _legacyRecoveryProbe = null;
            _desktopWait.Reset();
            _legacyDesktopWaitProbe = null;
            textureGeneration = _gpuSharedGeneration = Interlocked.Increment(ref _nextGpuSharedGeneration);
            _startupDeadline = now + StartupTimeoutMs;
            _statusMessage = recovery is not null ? "显存直传恢复中：正在换绑共享纹理…"
                : needStart ? "显存直传初始化中：正在启动副会话 WGC 显存采集…"
                : "显存直传切换中：正在换绑共享显存直呈缓冲…";
        }

        SyncConsumerControl();

        var sharedName = $"{DirectGpuControlBlock.BuildGpuSharedName(_channelSlug, renderer.RemoteWidth, renderer.RemoteHeight, global: true)}_p{Environment.ProcessId}_g{textureGeneration}";
        if (!DirectGpuPresentation.Enabled)
        {
            lock (_gate) { _rpcInFlight = false; }
            FailFatal(renderer, "presentation-disabled", "已禁用 Composition Swapchain 直呈（--direct-gpu-no-direct-presentation），且已禁止静默回退旧路径。");
            return;
        }
        if (!renderer.TryCreateDirectPresentation(sharedName, sid, out var presentationError))
        {
            lock (_gate) { _rpcInFlight = false; }
            var reason = $"创建 Composition Swapchain 直呈缓冲失败：{presentationError ?? "未知错误"}（渲染端={renderer.AdapterName} luid=0x{renderer.AdapterLuid:X16}）";
            if (recovery is not null) FailRecovery(renderer, recovery, "创建共享纹理", reason);
            else FailFatal(renderer, "presentation-create-failed", reason);
            return;
        }

        var ctrlName = ctrl.MappingName;
        var rendererAdapter = renderer.AdapterName;
        var rendererLuid = renderer.AdapterLuid;
        var target = FormattableString.Invariant($"present:{rendererLuid}:{sharedName}");
        var width = (int)renderer.RemoteWidth;
        var height = (int)renderer.RemoteHeight;

        var call = new McpCallFrame
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Op = needStart ? "gpu_direct_start" : "gpu_direct_rebind",
            Text = needStart ? $"{ctrlName}|{target}" : target,
            Key = publisherRequest,
            Width = width,
            Height = height,
            HoldMs = needStart ? _targetFps : 0,
        };
        if (needStart)
        {
            lock (_gate)
            {
                if (_disposed != 0 || _fatal) return;
                _publisher = (server, generation, call.Id);
            }
        }
        var readiness = new DirectGpuReadiness(server, generation, target, rendererLuid, now, recovery is not null);
        if (recovery is not null)
        {
            lock (_gate) { recovery.SetStage("等待共享纹理换绑回执"); }
            _log?.Invoke($"[direct-gpu] 正在恢复显存直传（第 {recovery.Attempts}/{DirectGpuRecovery.MaxAttempts} 次，代理代际={generation}，纹理代际={textureGeneration}，seq={recovery.SequenceBeforeBind}）。");
        }

        _ = Task.Run(async () =>
        {
            lock (_gate)
            {
                if (_disposed != 0 || _fatal || _gpuSharedGeneration != textureGeneration) return;
            }
            var reply = await server.CallMcpAsync(generation, call, TimeSpan.FromSeconds(needStart ? 5 : 4),
                CancellationToken.None, () => Volatile.Read(ref _disposed) == 0 && !_fatal &&
                    Interlocked.Read(ref _gpuSharedGeneration) == textureGeneration &&
                    (recovery is null || ReferenceEquals(Volatile.Read(ref _recovery), recovery))).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed != 0 || _fatal || _gpuSharedGeneration != textureGeneration) return;
                _rpcInFlight = false;
                if (recovery is not null)
                {
                    _readiness = readiness;
                    if (reply.DeliveryUncertain) recovery.SetUncertain();
                    recovery.SetStage(reply.Ok ? "等待副会话输出新帧" : "等待确认纹理换绑结果",
                        reply.Ok ? null : reply.Error);
                    _statusMessage = $"显存直传恢复中：{recovery.Stage}…";
                    return;
                }
                if (reply.Ok && readiness.Current)
                {
                    _readiness = readiness;
                    _agentStarted = true;
                    _waitingAgentLogged = false;
                    _statusMessage = needStart ? "显存直传初始化中：等待副会话输出首个非黑桌面帧…"
                        : "显存直传切换中：等待换绑后首帧…";
                }
                else if (!readiness.IsCurrentGeneration && needStart)
                {
                    _boundWidth = _boundHeight = 0;
                    _nextAttemptTick = Environment.TickCount64 + 500;
                    return;
                }
            }
            if (reply.Ok && readiness.Current)
                _log?.Invoke($"[direct-gpu] {(needStart ? "已启动显存直传" : "已换绑共享显存缓冲")}：{reply.Data}（共享缓冲={sharedName}，渲染端={rendererAdapter} luid=0x{rendererLuid:X16}）。");
            else
                FailFatal(renderer, needStart ? "publisher-start-rejected" : "publisher-rebind-rejected",
                    $"{(needStart ? "启动显存直传" : "换绑共享纹理")}失败：{reply.Error}");
        });
    }

    private bool IsBoundRenderer(RdpD3DRenderer renderer) =>
        _boundRenderer is not null && _boundRenderer.TryGetTarget(out var previous) && ReferenceEquals(previous, renderer)
        && _boundWidth == renderer.RemoteWidth && _boundHeight == renderer.RemoteHeight;

    private void CheckAdapter(bool producerReady, bool refresh = false)
    {
        DirectGpuReadiness? probe;
        lock (_gate)
        {
            probe = _readiness;
            if (_disposed != 0 || _fatal || probe == null || !probe.TryBegin(Environment.TickCount64, producerReady, refresh)) return;
        }

        QueryAdapter(probe);
    }

    private void QueryAdapter(DirectGpuReadiness probe)
    {
        // CallMcpAsync can write synchronously; never block the presentation thread.
        _ = Task.Run(async () =>
        {
            string? data = null;
            var call = new McpCallFrame { Op = "gpu_direct_status" };
            Exception? queryError = null;
            var rejected = false;
            try
            {
                if (!probe.Current) return;
                var reply = await probe.Server.CallMcpAsync(probe.Generation, call,
                    TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
                if (reply.Ok) data = reply.Data;
                else rejected = true;
            }
            catch (Exception error)
            {
                queryError = error;
                FailureLog.Write("direct-gpu.query-adapter", error, call.Id);
            }

            string? fatalReason;
            long adapter;
            int attempts;
            DirectGpuReadiness.StatusIssue issue;
            Exception? parseError;
            DirectGpuRecovery? recovery;
            lock (_gate)
            {
                if (_disposed != 0 || _fatal || probe != _readiness || !probe.Current) return;
                fatalReason = probe.Complete(Environment.TickCount64, data, out issue, out parseError);
                recovery = _recovery;
                if (recovery is not null && fatalReason is not null)
                    recovery.ReportFault(fatalReason, issue == DirectGpuReadiness.StatusIssue.AdapterMismatch);
                adapter = probe.AdapterLuid;
                attempts = probe.Attempts;
            }

            if (rejected)
                FailureLog.Write("direct-gpu.publisher-status-rejected", correlation: call.Id, observations: attempts);
            else if (queryError is null && issue != DirectGpuReadiness.StatusIssue.None)
                FailureLog.Write("direct-gpu.publisher-status-invalid", parseError, call.Id,
                    code: (int)issue, level: FailureLog.Level.Warning, observations: attempts);
            else if (fatalReason is not null)
                FailureLog.Write("direct-gpu.publisher-status-fatal", correlation: call.Id, observations: attempts);

            if (fatalReason is not null)
            {
                if (recovery is null)
                    FailFatal(null, "publisher-status-error", fatalReason, expectedReadiness: probe);
                return;
            }
            if (recovery is not null) return;

            try
            {
                if (queryError is not null)
                    _log?.Invoke($"[direct-gpu] 查询代理状态失败：{queryError.Message}");
                else if (adapter != 0)
                    _log?.Invoke($"[direct-gpu] 显存源已核验（第 {attempts} 次，luid=0x{adapter:X16}）。");
                else if (attempts == 1)
                    _log?.Invoke("[direct-gpu] 首次查询未取得有效显卡标识，将在显存生产者就绪后复查。");
            }
            catch (Exception error) { FailureLog.Write("direct-gpu.log-status-probe", error, _client.DiagnosticChannelId); }
        });
    }

    private void ReleaseSuppressIfActive(string reason)
    {
        lock (_gate)
        {
            if (!Volatile.Read(ref _suppressed)) return;
            _client.SetSuppressOutput(false);
            Volatile.Write(ref _suppressed, false);
        }
        _log?.Invoke($"[direct-gpu] 已解除 RDP 图形裁剪（{reason}）。");
    }

    private static bool HasStableRecoveryFlags(uint flags) =>
        (flags & (DirectGpuControlBlock.FlagGpuSharedActive | DirectGpuControlBlock.FlagGpuFatalError |
            DirectGpuControlBlock.FlagGpuRecovering | DirectGpuControlBlock.FlagGpuRebindRequired |
            DirectGpuControlBlock.FlagGpuDesktopWaiting | DirectGpuControlBlock.FlagGpuSecureDesktop)) ==
        DirectGpuControlBlock.FlagGpuSharedActive;

    private static bool HasFreshProducer(DirectGpuControlBlock ctrl)
    {
        var heartbeat = ctrl.HeartbeatMs;
        return ctrl.ProducerOnline && heartbeat > 0 &&
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - heartbeat <= HeartbeatStaleMs;
    }

    private DirectTickOutcome? ObserveRecoveryOnUi(RdpD3DRenderer renderer, DirectGpuControlBlock ctrl, uint flags)
    {
        DirectGpuRecovery recovery;
        string? failure = null;
        var now = Environment.TickCount64;
        var fresh = HasFreshProducer(ctrl);
        var rebindRequired = (flags & DirectGpuControlBlock.FlagGpuRebindRequired) != 0;
        var fatal = (flags & DirectGpuControlBlock.FlagGpuFatalError) != 0;
        var shared = (flags & DirectGpuControlBlock.FlagGpuSharedActive) != 0;
        lock (_gate)
        {
            if (_recovery is null)
            {
                var origin = _readiness;
                if (!_hasPresented || _client.State != RdpClientState.Connected || _rpcInFlight || !fresh || fatal ||
                    origin is not { Current: true })
                    return null;
                if (!rebindRequired)
                {
                    if (shared || !_warmupVerified || !IsBoundRenderer(renderer) ||
                        (flags & DirectGpuControlBlock.FlagGpuDesktopWaiting) != 0 ||
                        AgentVersionInfo.IsAtLeast(origin.Server.AgentVersion, RecoveryAgentVersion))
                    {
                        _legacyRecoveryProbe = null;
                        return null;
                    }
                    _legacyRecoveryProbe ??= ProbeLegacyRecovery(origin, ctrl.MappingName);
                    if (!_legacyRecoveryProbe.IsCompleted)
                    {
                        _statusMessage = "显存直传恢复中：正在确认代理状态…";
                        return DirectTickOutcome.Starting;
                    }
                    if (!_legacyRecoveryProbe.GetAwaiter().GetResult()) return null;
                }
                _legacyRecoveryProbe = null;
                _desktopWait.Reset();
                _legacyDesktopWaitProbe = null;
                origin.Cancel();
                _recovery = new DirectGpuRecovery(origin, now, ctrl.PublishedSeq);
            }
            recovery = _recovery;
            var readyBeforeHide = recovery.TakeReadyBeforeHide(_readiness, ctrl.PublishedSeq);
            if (_client.State != RdpClientState.Connected || !fresh || !recovery.Origin.IsCurrentGeneration ||
                !ReferenceEquals(_serverProvider(), recovery.Origin.Server))
                failure = "远程连接或副会话代理已离线或更换";
            else if (recovery.Expired(now))
            {
                // The preview deliberately did not consume an already-ready slot
                // while hidden. Allow exactly one normal presentation check now;
                // a missing/failed frame still reaches the original deadline.
                if (readyBeforeHide && HasStableRecoveryFlags(flags) && !_rpcInFlight &&
                    !recovery.TerminalFault && IsBoundRenderer(renderer))
                    return null;
                failure = recovery.Error ?? "12 秒内未收到可呈现的新帧";
            }
            else if (!_rpcInFlight && !recovery.NeedsBind && _readiness is { } binding)
            {
                if (fatal && rebindRequired) recovery.SetStage("代理打开新共享纹理");
                if (fatal && recovery.ReportedFault is null)
                {
                    CheckAdapter(shared, refresh: true);
                    return DirectTickOutcome.Starting;
                }
                if ((recovery.TerminalFault || (fatal && !rebindRequired)) && recovery.ReportedFault is { } terminal)
                    failure = terminal;
                else if (binding.TargetConfirmed && (rebindRequired || !IsBoundRenderer(renderer) || now >= recovery.AttemptDeadline))
                {
                    if (recovery.CanRetry) recovery.RequestRetry();
                    else if (!recovery.ReplyUncertain && (rebindRequired || !shared || !IsBoundRenderer(renderer)))
                        failure = recovery.Error ?? "未能在新的共享纹理上恢复出帧";
                }
                if (failure is null && !recovery.NeedsBind && (fatal || rebindRequired || !binding.TargetConfirmed))
                {
                    CheckAdapter(shared, refresh: true);
                    return DirectTickOutcome.Starting;
                }
            }
        }
        if (failure is null) return null;
        FailRecovery(renderer, recovery, recovery.Stage, failure);
        return DirectTickOutcome.Fatal;
    }

    private static Task<bool> ProbeLegacyRecovery(DirectGpuReadiness binding, string control) => Task.Run(async () =>
    {
        var call = new McpCallFrame { Op = "gpu_direct_status" };
        var reply = await binding.Server.CallMcpAsync(binding.Generation, call, TimeSpan.FromSeconds(2),
            CancellationToken.None).ConfigureAwait(false);
        return reply.Ok && binding.Current && binding.IsLegacyWriteTimeout(control, reply.Data);
    });

    private static Task<(bool IsWaiting, bool SecureDesktop)> ProbeLegacyDesktopWait(DirectGpuReadiness binding, string control) => Task.Run(async () =>
    {
        try
        {
            var call = new McpCallFrame { Op = "gpu_direct_status" };
            var reply = await binding.Server.CallMcpAsync(binding.Generation, call, TimeSpan.FromSeconds(2),
                CancellationToken.None).ConfigureAwait(false);
            if (!reply.Ok || !binding.Current) return (false, false);
            return binding.TryClassifyTransientDesktopWait(control, reply.Data, out var secureDesktop)
                ? (true, secureDesktop)
                : (false, false);
        }
        catch (Exception error)
        {
            FailureLog.Write("direct-gpu.probe-desktop-wait", error, level: FailureLog.Level.Warning,
                localOnly: true, coalesce: true);
            return (false, false);
        }
    });

    private bool ObserveDesktopWaitOnUi(DirectGpuControlBlock ctrl, uint flags, bool heartbeatFresh, long nowTick)
    {
        var connected = _client.State == RdpClientState.Connected;
        var seq = ctrl.PublishedSeq;
        DirectGpuWaitKind? logKind = null;
        string? status = null;
        bool shouldWait;

        lock (_gate)
        {
            var binding = _readiness;
            var connectionCurrent = binding is { Current: true } && ReferenceEquals(_serverProvider(), binding.Server);
            var nativeFlagsSupported = binding is not null && DirectGpuDesktopWait.SupportsNativeFlags(binding.Server.AgentVersion);

            var disposition = _desktopWait.EvaluateNative(
                connected,
                heartbeatFresh,
                connectionCurrent,
                flags,
                nativeFlagsSupported,
                nowTick,
                seq,
                out var stateChanged);

            if (disposition == DirectGpuWaitDisposition.FailOffline)
            {
                _legacyDesktopWaitProbe = null;
                return false;
            }

            if (disposition == DirectGpuWaitDisposition.Wait)
            {
                _legacyDesktopWaitProbe = null;
                if (stateChanged)
                    logKind = _desktopWait.Kind;
                status = _desktopWait.StatusMessage;
                shouldWait = true;
            }
            else if (binding is null)
            {
                _desktopWait.Reset();
                _legacyDesktopWaitProbe = null;
                return false;
            }
            else
            {
                if (_legacyDesktopWaitProbe is { IsCompleted: true } completed)
                {
                    _legacyDesktopWaitProbe = null;
                    var (isWaiting, secureDesktop) = completed.GetAwaiter().GetResult();
                    _desktopWait.RecordLegacyProbeResult(nowTick, isWaiting, secureDesktop);
                    if (!isWaiting)
                    {
                        _desktopWait.Reset();
                        return false;
                    }
                }

                if (_legacyDesktopWaitProbe is null && _desktopWait.ShouldProbeLegacy(nowTick))
                {
                    _legacyDesktopWaitProbe = ProbeLegacyDesktopWait(binding, ctrl.MappingName);
                }

                if (_desktopWait.HasValidLegacyConfirmation(nowTick, out var legacyKind))
                {
                    if (_desktopWait.Enter(legacyKind, nowTick, seq))
                        logKind = legacyKind;
                    status = _desktopWait.StatusMessage;
                    shouldWait = true;
                }
                else if (_legacyDesktopWaitProbe is not null)
                {
                    status = "显存直传恢复中：正在确认副会话桌面状态…";
                    shouldWait = true;
                }
                else
                {
                    _desktopWait.Reset();
                    return false;
                }
            }
        }

        if (logKind is { } transition)
            LogDesktopWaitTransition(transition, seq);
        if (status is not null)
            Volatile.Write(ref _statusMessage, status);
        return shouldWait;
    }

    private void LogDesktopWaitTransition(DirectGpuWaitKind kind, ulong seq)
    {
        _log?.Invoke(kind == DirectGpuWaitKind.SecureDesktop
            ? $"[direct-gpu] 远端进入 UAC 或锁屏安全桌面，暂停显存直传并保持连接等待自动恢复（seq={seq}）。"
            : $"[direct-gpu] 远端桌面变化或正在重建 WGC，暂停显存直传并等待自动恢复（seq={seq}）。");
    }

    private void FailRecovery(RdpD3DRenderer renderer, DirectGpuRecovery recovery, string stage, string reason)
    {
        RdpD3DRenderer? bound = null;
        lock (_gate)
        {
            if (_disposed != 0 || _fatal || !ReferenceEquals(_recovery, recovery)) return;
            _boundRenderer?.TryGetTarget(out bound);
            _recovery = null;
        }
        _log?.Invoke($"[direct-gpu] 写入超时后恢复失败（阶段={stage}，代理代际={recovery.Origin.Generation}，纹理代际={_gpuSharedGeneration}，尝试={recovery.Attempts}，耗时={Environment.TickCount64 - recovery.Started}ms，seq={recovery.OriginalSequence}）：{reason}");
        FailFatal(bound ?? renderer, "shared-write-recovery-failed", $"GPU 共享纹理写入超时，{stage}失败：{reason}");
        StopOwnedPublisher(onlyScoped: true);
    }

    /// <summary>
    /// 纯显存直呈渲染拍：仅走 Composition Swapchain 直呈；启动中返回 Starting，失败直接返回 Fatal，
    /// 绝不静默回退到底层 RDP 渲染或旧 KeyedMutex 路径。
    /// </summary>
    internal DirectTickOutcome Tick(RdpD3DRenderer renderer, out bool presented, RdpPreviewStallTap? stall = null, object? stallView = null)
    {
        presented = false;
        if (_disposed != 0)
        {
            return DirectTickOutcome.KeepLastFrame;
        }
        if (Volatile.Read(ref _fatal))
        {
            return DirectTickOutcome.Fatal;
        }

        var connectedControl = _ctrl;
        var flags = connectedControl?.Flags ?? 0u;
        if (connectedControl is not null && ObserveRecoveryOnUi(renderer, connectedControl, flags) is { } recoveryOutcome)
            return recoveryOutcome;

        EnsureBoundOnUi(renderer);
        if (Volatile.Read(ref _fatal))
        {
            return DirectTickOutcome.Fatal;
        }
        lock (_gate)
        {
            if (_rpcInFlight || !_agentStarted)
            {
                return DirectTickOutcome.Starting;
            }
        }

        var ctrl = _ctrl;
        if (ctrl is null)
        {
            FailFatal(renderer, "control-block-unavailable", "显存控制块未初始化");
            return DirectTickOutcome.Fatal;
        }
        if (!ReferenceEquals(ctrl, connectedControl)) flags = ctrl.Flags;

        var recovery = _recovery;
        if ((flags & DirectGpuControlBlock.FlagGpuFatalError) != 0 && recovery is null)
        {
            // Preserve the fatal diagnostic, but never let it publish a new adapter identity.
            if (_serverProvider() is { IsOnline: true } server && server.CurrentGeneration is { } generation)
            {
                _ = Task.Run(async () =>
                {
                    var call = new McpCallFrame { Op = "gpu_direct_status" };
                    try
                    {
                        if (!server.IsCurrentGeneration(generation)) return;
                        var reply = await server.CallMcpAsync(call,
                            TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
                        if (!server.IsCurrentGeneration(generation)) return;
                        if (!reply.Ok || string.IsNullOrEmpty(reply.Data))
                        {
                            FailureLog.Write(reply.Ok ? "direct-gpu.publisher-fault-details-empty" : "direct-gpu.publisher-fault-details-rejected",
                                correlation: call.Id);
                            return;
                        }
                        using var doc = JsonDocument.Parse(reply.Data);
                        if (doc.RootElement.TryGetProperty("lastError", out var err) && err.ValueKind == JsonValueKind.String)
                            _log?.Invoke($"[direct-gpu] 代理错误：{err.GetString()}");
                    }
                    catch (Exception ex) { FailureLog.Write("direct-gpu.publisher-fault-details", ex, call.Id); }
                });
            }
            FailFatal(renderer, "publisher-reported-fault", "副会话代理上报显存直呈致命错误");
            return DirectTickOutcome.Fatal;
        }

        var nowTick = Environment.TickCount64;
        var heartbeatFresh = HasFreshProducer(ctrl);
        var nativeWaitKind = DirectGpuDesktopWait.KindFromFlags(flags);
        if (recovery is null && !_warmupVerified)
        {
            if (_hasPresented && heartbeatFresh && nativeWaitKind != DirectGpuWaitKind.None)
            {
                _startupDeadline = nowTick + StartupTimeoutMs;
            }
            else if (nowTick >= _startupDeadline)
            {
                FailFatal(renderer, "first-visible-frame-timeout", $"等待首个非黑直呈帧超时（{StartupTimeoutMs / 1000} 秒，WGC 重建 {_wgcResetCount} 次）");
                return DirectTickOutcome.Fatal;
            }
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var hbMs = ctrl.HeartbeatMs;
        var producerReady = ctrl.ProducerOnline && (flags & DirectGpuControlBlock.FlagGpuSharedActive) != 0 &&
            (hbMs <= 0 || nowMs - hbMs <= HeartbeatStaleMs);
        CheckAdapter(producerReady);
        if (recovery is not null)
        {
            lock (_gate)
            {
                if (!producerReady || !IsBoundRenderer(renderer) || !recovery.CanPresent(_readiness, ctrl.PublishedSeq))
                    return DirectTickOutcome.Starting;
            }
        }
        if (!producerReady)
        {
            if (_warmupVerified)
            {
                if (ObserveDesktopWaitOnUi(ctrl, flags, heartbeatFresh, nowTick))
                {
                    if (!renderer.TryDiscardPendingDirectFrames(out var discardError))
                    {
                        FailFatal(renderer, "present-failed", $"Composition Swapchain 直呈失败：{discardError}");
                        return DirectTickOutcome.Fatal;
                    }
                    return DirectTickOutcome.Starting;
                }
                FailFatal(renderer, "publisher-offline", $"副会话显存代理离线或心跳超时（online={ctrl.ProducerOnline}, gpuActive={ctrl.IsGpuSharedActive}）");
                return DirectTickOutcome.Fatal;
            }
            if (nativeWaitKind == DirectGpuWaitKind.SecureDesktop)
            {
                Volatile.Write(ref _statusMessage, "显存直传初始化中：远端处于 UAC 或锁屏安全桌面，等待返回交互桌面…");
            }
            else
            {
                Volatile.Write(ref _statusMessage, "显存直传初始化中：等待副会话共享显存生产者就绪…");
            }
            return DirectTickOutcome.Starting;
        }

        string? desktopWaitStatus = null;
        bool waitForFreshDesktopFrame = false;
        var publishedSeq = ctrl.PublishedSeq;
        lock (_gate)
        {
            _legacyDesktopWaitProbe = null;
            if (_desktopWait.Active)
            {
                _desktopWait.MarkProducerReady();
                desktopWaitStatus = _desktopWait.StatusMessage;
                waitForFreshDesktopFrame = !_desktopWait.CanPresent(publishedSeq);
            }
        }
        if (desktopWaitStatus is not null)
            Volatile.Write(ref _statusMessage, desktopWaitStatus);
        if (waitForFreshDesktopFrame)
            return DirectTickOutcome.Starting;

        DirectBgraSpanConsumer? warmup = null;
        int nonBlack = -1;
        if (!_warmupVerified)
        {
            var now = Environment.TickCount64;
            if (now - _lastNonBlackCheckTickMs < NonBlackRecheckIntervalMs)
                return DirectTickOutcome.Starting;
            _lastNonBlackCheckTickMs = now;
            warmup = (pixels, width, height, stride) =>
            {
                nonBlack = CountNonBlackSamples(pixels, width, height, stride);
                return nonBlack >= MinWarmupNonBlackSamples;
            };
        }

        if (stall is not null && stallView is not null)
            stall.Bind(stallView, PreviewStallRoute.DirectGpu, Interlocked.Read(ref _gpuSharedGeneration));
        var directSample = warmup is null && stall?.IsFreshDirect(ctrl.PublishedSeq) == true ? stall : null;
        if (!renderer.TryPresentDirect(warmup, out var error, directSample))
        {
            if (error is not null)
            {
                if (recovery is not null) FailRecovery(renderer, recovery, "提交新画面", error);
                else FailFatal(renderer, "present-failed", $"Composition Swapchain 直呈失败：{error}");
                return DirectTickOutcome.Fatal;
            }
            if (nonBlack >= 0 && recovery is null)
            {
                TryTriggerStaleWgcReset(nonBlack, ctrl.PublishedSeq);
                Volatile.Write(ref _statusMessage,
                    $"显存直传初始化中：等待非黑桌面帧（非黑采样 {nonBlack}/16，WGC 重建 {_wgcResetCount}/{MaxStaleWgcResets}）…");
            }
            bool desktopWaitActive;
            lock (_gate) { desktopWaitActive = _desktopWait.Active; }
            return _warmupVerified && !desktopWaitActive ? DirectTickOutcome.KeepLastFrame : DirectTickOutcome.Starting;
        }

        stall?.NoteDirectPresent();
        _hasPresented = true;
        var presentedSeq = Math.Max(publishedSeq, ctrl.PublishedSeq);
        Interlocked.Exchange(ref _lastPresentedSequence, (long)Math.Min(presentedSeq, (ulong)long.MaxValue));
        bool desktopWaitCompleted;
        long desktopWaitMs;
        ulong desktopWaitSeq;
        lock (_gate)
        {
            desktopWaitCompleted = _desktopWait.CompleteOnPresent(nowTick, presentedSeq, out desktopWaitMs, out desktopWaitSeq);
        }
        if (desktopWaitCompleted)
        {
            Volatile.Write(ref _statusMessage, "显存直传已就绪");
            _log?.Invoke($"[direct-gpu] 远端交互桌面已恢复，显存直传重新出帧（耗时={desktopWaitMs}ms，seq={desktopWaitSeq}->{presentedSeq}）。");
        }
        if (recovery is not null)
        {
            lock (_gate) { _recovery = null; }
            _log?.Invoke($"[direct-gpu] 写入超时后恢复呈现（代理代际={recovery.Origin.Generation}，纹理代际={_gpuSharedGeneration}，尝试={recovery.Attempts}，耗时={Environment.TickCount64 - recovery.Started}ms，seq={recovery.OriginalSequence}->{ctrl.PublishedSeq}）。");
        }
        if (!_warmupVerified)
        {
            _warmupVerified = true;
            Volatile.Write(ref _statusMessage, "显存直传已就绪");
            _log?.Invoke($"[direct-gpu] Composition Swapchain 直呈已启用（非黑采样={nonBlack}/16，主控无 BackBuffer CopyResource，" +
                $"纹理代际={_gpuSharedGeneration}，d3d_flags_requested=0x{(uint)renderer.RequestedDeviceFlags:X2}，" +
                $"d3d_flags_actual=0x{(uint)renderer.ActualDeviceFlags:X2}）。");
        }
        presented = true;
        if (!Volatile.Read(ref _suppressed) && EffectiveSuppressAllowed && _client.SetSuppressOutput(true))
        {
            Volatile.Write(ref _suppressed, true);
            renderer.ReleaseDirtyFrameTexture();
            renderer.ReleaseStaging();
        }
        return DirectTickOutcome.NewDirectFrame;
    }

    private void TryTriggerStaleWgcReset(int nonBlack, ulong pubSeq)
    {
        var nowTick = Environment.TickCount64;
        DirectGpuReadiness binding;
        string publisherRequest;
        lock (_gate)
        {
            if (_wgcResetInFlight || _rpcInFlight || _recovery is not null ||
                _readiness is not { Current: true } current || _wgcResetCount >= MaxStaleWgcResets)
            {
                return;
            }
            if (nowTick - _lastWgcResetTickMs < WgcResetMinIntervalMs)
            {
                return;
            }
            _wgcResetInFlight = true;
            _lastWgcResetTickMs = nowTick;
            _wgcResetCount++;
            binding = current;
            publisherRequest = _publisher?.StartRequest ?? string.Empty;
        }

        var attempt = _wgcResetCount;
        _log?.Invoke($"[direct-gpu] 检测到 WGC 初始黑帧（非黑采样={nonBlack}/16，seq={pubSeq}），重建 WGC 采集器（第 {attempt}/{MaxStaleWgcResets} 次）…");

        _ = Task.Run(async () =>
        {
            try
            {
                if (binding.Current)
                {
                    var reply = await binding.Server.CallMcpAsync(binding.Generation,
                        new McpCallFrame { Op = "gpu_direct_reset_wgc", Key = publisherRequest },
                        TimeSpan.FromSeconds(4), CancellationToken.None, () => binding.Current).ConfigureAwait(false);
                    if (reply.Ok)
                    {
                        _log?.Invoke($"[direct-gpu] WGC 重建完成（第 {attempt} 次）：{reply.Data}");
                    }
                    else
                    {
                        _log?.Invoke($"[direct-gpu] WGC 重建失败（第 {attempt} 次）：{reply.Error}");
                    }
                }
            }
            catch (Exception ex)
            {
                FailureLog.Write("direct-gpu.trigger-wgc-reset", ex, correlation: _client.DiagnosticChannelId,
                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                _log?.Invoke($"[direct-gpu] WGC 重建异常：{ex.Message}");
            }
            finally
            {
                lock (_gate) { _wgcResetInFlight = false; }
            }
        });
    }

    internal static bool IsUsableFirstFrame(ReadOnlySpan<byte> pixels, uint width, uint height, uint stride) =>
        CountNonBlackSamples(pixels, width, height, stride) >= MinWarmupNonBlackSamples;

    private static int CountNonBlackSamples(ReadOnlySpan<byte> pixels, uint width, uint height, uint stride)
    {
        if (width < 8 || height < 8 || stride < width * 4) return 0;
        int count = 0;
        for (uint r = 1; r <= 4; r++)
        {
            long row = height * r / 5 * (long)stride;
            for (uint c = 1; c <= 4; c++)
            {
                long offset = row + width * c / 5 * 4;
                if (offset + 2 >= pixels.Length) continue;
                int i = (int)offset;
                if (pixels[i] > 8 || pixels[i + 1] > 8 || pixels[i + 2] > 8) count++;
            }
        }
        return count;
    }

    public bool TryCaptureScreenshotBgra(
        DirectBgraSpanConsumer consumer,
        out ulong frameSeq,
        out long capturedAtMs)
    {
        frameSeq = 0;
        capturedAtMs = 0;
        if (_disposed != 0 || Volatile.Read(ref _fatal)) return false;

        var ctrl = _ctrl;
        if (ctrl is null || !ctrl.ProducerOnline || !ctrl.IsGpuSharedActive || ctrl.IsProducerPaused)
        {
            return false;
        }
        var seq = ctrl.PublishedSeq;
        if (seq == 0) return false;

        RdpD3DRenderer? renderer = null;
        lock (_gate)
        {
            if (_recovery is not null) return false;
            if (_boundRenderer is not null)
            {
                _boundRenderer.TryGetTarget(out renderer);
            }
        }
        if (renderer is null || !renderer.Initialized) return false;

        if (!renderer.TryCaptureSharedTextureBgra(consumer))
        {
            return false;
        }
        frameSeq = seq;
        capturedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        ReleaseSuppressIfActive("显存直传桥释放");

        StopOwnedPublisher();

        DirectGpuControlBlock? ctrl;
        RdpD3DRenderer? renderer = null;
        DirectGpuRecovery? recovery;
        bool wasDesktopWaiting;
        lock (_gate)
        {
            recovery = _recovery;
            _recovery = null;
            _legacyRecoveryProbe = null;
            wasDesktopWaiting = _desktopWait.Active;
            _desktopWait.Reset();
            _legacyDesktopWaitProbe = null;
            _readiness?.Cancel();
            _readiness = null;
            ctrl = _ctrl;
            _ctrl = null;
            if (_boundRenderer is not null)
            {
                _boundRenderer.TryGetTarget(out renderer);
                _boundRenderer = null;
            }
        }
        if (recovery is not null)
            _log?.Invoke($"[direct-gpu] 连接关闭，已取消显存直传恢复（代理代际={recovery.Origin.Generation}，纹理代际={_gpuSharedGeneration}，尝试={recovery.Attempts}，耗时={Environment.TickCount64 - recovery.Started}ms，seq={recovery.OriginalSequence}）。");
        if (wasDesktopWaiting)
            _log?.Invoke("[direct-gpu] 连接关闭，已结束显存直传桌面等待。");
        renderer?.ReleaseSharedTexture();
        ctrl?.Dispose();
    }

    private void StopOwnedPublisher(bool onlyScoped = false)
    {
        (AgentSessionServer Server, string Generation, string StartRequest)? publisher;
        lock (_gate)
        {
            publisher = _publisher;
            if (publisher is { } owner && onlyScoped && !AgentVersionInfo.IsAtLeast(owner.Server.AgentVersion, RecoveryAgentVersion)) return;
            _publisher = null;
            if (publisher is { } pending)
                _publisherStopEvidence = new(pending.Generation, pending.StartRequest, PublisherStopStatus.Pending);
        }
        if (publisher is not { } active) return;
        if (!active.Server.IsCurrentGeneration(active.Generation))
        {
            RecordPublisherStop(active.Generation, active.StartRequest, PublisherStopStatus.Unconfirmed);
            FailureLog.Write("direct-gpu.stop-connection-retired", correlation: active.StartRequest, level: FailureLog.Level.Info);
            return;
        }
        var call = new McpCallFrame { Id = Guid.NewGuid().ToString("N")[..12], Op = "gpu_direct_stop", Text = active.StartRequest };
        _ = Task.Run(async () =>
        {
            var started = Environment.TickCount64;
            try
            {
                var reply = await active.Server.CallMcpAsync(active.Generation, call,
                    TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                var status = reply.DeliveryUncertain ? PublisherStopStatus.Unconfirmed :
                    !reply.Ok ? PublisherStopStatus.Rejected :
                    reply.Data switch
                    {
                        "worker_joined" => PublisherStopStatus.WorkerJoined,
                        "no_publisher" => PublisherStopStatus.NoPublisher,
                        "different_publisher" => PublisherStopStatus.DifferentPublisher,
                        _ => PublisherStopStatus.UnverifiedAck,
                    };
                RecordPublisherStop(active.Generation, active.StartRequest, status);
                if (!reply.Ok)
                    FailureLog.Write(reply.DeliveryUncertain ? "direct-gpu.stop-unconfirmed" : "direct-gpu.stop-rejected",
                        correlation: call.Id, elapsedMs: Environment.TickCount64 - started);
                else
                    FailureLog.Write(status switch
                    {
                        PublisherStopStatus.WorkerJoined => "direct-gpu.stop-worker-joined",
                        PublisherStopStatus.NoPublisher => "direct-gpu.stop-no-publisher",
                        PublisherStopStatus.DifferentPublisher => "direct-gpu.stop-different-publisher",
                        _ => "direct-gpu.stop-unverified-ack",
                    }, correlation: active.StartRequest, elapsedMs: Environment.TickCount64 - started,
                        level: FailureLog.Level.Info);
            }
            catch (Exception error)
            {
                RecordPublisherStop(active.Generation, active.StartRequest, PublisherStopStatus.Unconfirmed);
                FailureLog.Write("direct-gpu.stop-background", error, call.Id, elapsedMs: Environment.TickCount64 - started);
            }
        });
    }

    private void RecordPublisherStop(string generation, string startRequest, PublisherStopStatus status)
    {
        lock (_gate)
        {
            if (_publisherStopEvidence is not { Status: PublisherStopStatus.Pending } pending ||
                pending.Generation != generation || pending.StartRequest != startRequest) return;
            _publisherStopEvidence = pending with { Status = status };
        }
    }

}
