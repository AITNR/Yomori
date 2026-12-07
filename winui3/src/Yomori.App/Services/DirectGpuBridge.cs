// -*- coding: utf-8 -*-
// 路线 1（主打）：纯跨会话共享显存直传桥接器（Direct GPU）。
//   - 不分配 23.7 MiB 共享内存像素环，仅使用 64 字节跨会话控制块（DirectGpuControlBlock）；
//   - WGC → 跨会话 DXGI 共享纹理（Global\YomoriGpu_*）→ IDXGIKeyedMutex → SwapChain 零 CPU 拷贝直出；
//   - 遇到无独显 / 跨显卡 LUID 不匹配 / 软件渲染 / OpenSharedResourceByName 失败时明确报错，
//     不静默回退共享内存（底层 RDP 画面保持可用不黑屏，提示无独显用户切换到「内嵌内存直传」）。
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

public delegate bool DirectBgraSpanConsumer(ReadOnlySpan<byte> pixels, uint width, uint height, uint stride);

public enum DirectTickOutcome
{
    /// <summary>走底层 RDP 画面路径（连接预热中或显存直传异常保底）。</summary>
    UseRdp,
    /// <summary>拿到了新的共享显存直传帧，已呈现。</summary>
    NewFrame,
    /// <summary>代理健康但桌面静止或本拍跳过，保留上一帧。</summary>
    KeepLastFrame,
    /// <summary>Composition Swapchain 已提交新的共享显存帧。</summary>
    NewDirectFrame,
}

public sealed class DirectGpuBridge : IDisposable
{
    private const long InitialCaptureDelayMs = 20_000;
    private const int MinWarmupNonBlackSamples = 8;
    private const long NonBlackRecheckIntervalMs = 300;
    private const long WgcResetMinIntervalMs = 800;
    private const int MaxStaleWgcResets = 4;
    private const long HeartbeatStaleMs = 5000;
    private const long GraphicsStopSampleMs = 2000;
    private const int GraphicsStopWarmupFrames = 30;
    private const int GraphicsStopMinimumFrames = 20;
    private static readonly bool StopRdpGraphicsRequested = Array.Exists(Environment.GetCommandLineArgs(),
        arg => arg == "--direct-gpu-stop-rdp-graphics");

    private readonly string _channelSlug;
    private readonly string _targetUser;
    private readonly uint _width;
    private readonly uint _height;
    private readonly int _targetFps;
    private readonly RdpEmbeddedClient _client;
    private readonly Func<AgentSessionServer?> _serverProvider;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<int, (bool Active, int FpsCap)> _previewConsumers = new();

    private DirectGpuControlBlock? _ctrl;
    private string? _targetUserSid;
    private WeakReference<RdpD3DRenderer>? _boundRenderer;
    private int _gpuSharedGeneration;
    private bool _agentStarted;
    private bool _useDirectPresentation = DirectGpuPresentation.Requested;
    private long _directStartupDeadline;
    private uint _boundWidth, _boundHeight;
    private string? _directSetupError;
    private bool _rpcInFlight;
    private bool _waitingAgentLogged;
    private bool _fatal;
    private bool _fatalStatusLogged;
    private long? _initialCaptureNotBeforeTick;
    private long _nextAttemptTick;
    private long _lastNonBlackCheckTickMs;
    private long _lastWgcResetTickMs;
    private bool _warmupVerified;
    private bool _wgcResetInFlight;
    private int _wgcResetCount;
    private ulong _lastSeq;
    private int _presentedCount;
    private bool _suppressed;
    private bool _graphicsStopAttempted;
    private bool _graphicsStopActive;
    private int _graphicsStopFrameCount;
    private long _graphicsStopWindowTick;
    private bool _suppressAllowed = true;
    private bool _taskQueueActive;
    private int _tempUnsuppressCount;
    private bool _lastLoggedPaused;
    private int _lastLoggedFpsCap = -1;
    private long _agentAdapterLuid;
    private int _disposed;

    public DirectGpuBridge(
        string channelSlug,
        string targetUser,
        uint width,
        uint height,
        RdpEmbeddedClient client,
        Func<AgentSessionServer?> serverProvider,
        Action<string>? log = null,
        int targetFps = 60)
    {
        _channelSlug = channelSlug;
        _targetUser = targetUser;
        _width = width;
        _height = height;
        _client = client;
        _serverProvider = serverProvider;
        _log = log;
        _targetFps = Math.Clamp(targetFps, 5, 60);
    }

    public bool IsSuppressed => Volatile.Read(ref _suppressed);
    public uint Width => _width;
    public uint Height => _height;
    public long PreferredAdapterLuid => Volatile.Read(ref _agentAdapterLuid);
    public bool IsGpuActive => _ctrl is { ProducerOnline: true, IsGpuSharedActive: true } && !_fatal;
    public bool IsFatal => Volatile.Read(ref _fatal);

    private bool EffectiveSuppressAllowed =>
        Volatile.Read(ref _suppressAllowed)
        && !Volatile.Read(ref _taskQueueActive)
        && Volatile.Read(ref _tempUnsuppressCount) == 0;

    public void SetTaskQueueActive(bool active)
    {
        Volatile.Write(ref _taskQueueActive, active);
        if (active && StopRdpGraphicsRequested)
            ReleaseSuppressIfActive("任务队列已启动");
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
        if (_disposed != 0) return;
        // 切页新建 RdpD3DRenderer 时，EnsureBoundOnUi 会触发 gpu_direct_rebind 并从显存末帧缓存立刻补绘 1 帧。
        Volatile.Write(ref _lastSeq, 0);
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
        }
        if (ctrl is null) return;
        var effectiveCap = anyActive ? (maxFps > 0 ? Math.Min(maxFps, _targetFps) : _targetFps) : 0;
        ctrl.SetConsumerControl(anyActive, effectiveCap);

        var paused = !anyActive;
        if (paused && Volatile.Read(ref _graphicsStopActive))
            ReleaseSuppressIfActive("直呈预览已隐藏");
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

    private DirectGpuControlBlock? EnsureControlBlockLocked()
    {
        if (_ctrl is not null) return _ctrl;
        try
        {
            _targetUserSid = DirectGpuControlBlock.TryResolveUserSid(_targetUser);
            var ctrlName = DirectGpuControlBlock.BuildName(_channelSlug, _width, _height, global: true);
            _ctrl = DirectGpuControlBlock.Create(ctrlName, _width, _height, _targetUserSid);
            _log?.Invoke($"[direct-gpu] 已创建 64B 跨会话显存控制块 {ctrlName}（零像素环，省 23.7 MiB 共享内存，SID={_targetUserSid ?? "default"}）。");
            return _ctrl;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[direct-gpu] 创建显存直传控制块失败：{ex.Message}");
            Volatile.Write(ref _fatal, true);
            return null;
        }
    }

    /// <summary>
    /// 在 UI 线程确保当前 RdpD3DRenderer 已绑定到跨会话共享显存纹理并启动/换绑副会话推流。
    /// 首次看到 FreeRDP 的画面后延迟启动 WGC，给副会话从锁屏切到桌面留出时间。
    /// </summary>
    internal void EnsureBoundOnUi(RdpD3DRenderer renderer, int rdpFrameSeq)
    {
        if (_disposed != 0 || Volatile.Read(ref _fatal) || !renderer.Initialized)
        {
            return;
        }
        if (RdpD3DRenderer.ShouldUseSoftware)
        {
            Volatile.Write(ref _fatal, true);
            _log?.Invoke("[direct-gpu] 显存直传不可用：当前处于软渲染（SoftwareBitmap）模式，无法使用 DXGI 共享显存。请在设置中切回 D3D11 硬件渲染，或改用「内嵌内存直传」。");
            return;
        }

        DirectGpuControlBlock? ctrl;
        bool needStart = false;
        bool needRebind = false;
        string? sid;
        lock (_gate)
        {
            if (!_agentStarted)
            {
                var now = Environment.TickCount64;
                if (_initialCaptureNotBeforeTick is null)
                {
                    if (rdpFrameSeq < 1)
                    {
                        return;
                    }

                    _initialCaptureNotBeforeTick = now + InitialCaptureDelayMs;
                    _log?.Invoke($"[direct-gpu] 已收到首个 RDP 画面，{InitialCaptureDelayMs / 1000} 秒后启动显存采集。");
                }

                if (now < _initialCaptureNotBeforeTick.Value || now < _nextAttemptTick)
                {
                    return;
                }
            }
            ctrl = EnsureControlBlockLocked();
            if (ctrl is null) return;
            if (_rpcInFlight) return;

            var sameRenderer = _boundRenderer is not null
                && _boundRenderer.TryGetTarget(out var prev)
                && ReferenceEquals(prev, renderer)
                && _boundWidth == renderer.RemoteWidth && _boundHeight == renderer.RemoteHeight;
            if (_agentStarted && sameRenderer)
            {
                return;
            }
            sid = _targetUserSid;
            needStart = !_agentStarted;
            needRebind = _agentStarted && !sameRenderer;
            _rpcInFlight = true;
            _boundRenderer = new WeakReference<RdpD3DRenderer>(renderer);
            _boundWidth = renderer.RemoteWidth;
            _boundHeight = renderer.RemoteHeight;
            _warmupVerified = false;
            _lastSeq = 0;
            if (_useDirectPresentation)
                _directStartupDeadline = Environment.TickCount64 + 20_000;
        }

        SyncConsumerControl();

        var gen = Interlocked.Increment(ref _gpuSharedGeneration);
        var sharedName = $"{DirectGpuControlBlock.BuildGpuSharedName(_channelSlug, renderer.RemoteWidth, renderer.RemoteHeight, global: true)}_p{Environment.ProcessId}_g{gen}";
        if (_useDirectPresentation && !renderer.TryCreateDirectPresentation(sharedName, sid, out var presentationError))
        {
            FallBackFromDirect(renderer, presentationError ?? "无法创建呈现缓冲");
            lock (_gate) { _rpcInFlight = false; }
            return;
        }
        if (!_useDirectPresentation && !renderer.TryCreateSharedTexture(sharedName, sid, out var createErr))
        {
            Volatile.Write(ref _fatal, true);
            lock (_gate) { _rpcInFlight = false; }
            _log?.Invoke($"[direct-gpu] 显存直传不可用：创建跨会话 DXGI 共享纹理失败（{createErr}，渲染端={renderer.AdapterName} luid=0x{renderer.AdapterLuid:X16}）。如本机无独显或驱动不兼容，请在设置中改用「FreeRDP 内嵌」或「mstscax」。");
            return;
        }

        var ctrlName = ctrl.MappingName;
        var rendererAdapter = renderer.AdapterName;
        var rendererLuid = renderer.AdapterLuid;
        var directPresentation = _useDirectPresentation;
        var target = directPresentation ? FormattableString.Invariant($"present:{rendererLuid}:{sharedName}") : sharedName;
        var width = (int)renderer.RemoteWidth;
        var height = (int)renderer.RemoteHeight;

        _ = Task.Run(async () =>
        {
            try
            {
                var server = _serverProvider();
                if (server is not { IsOnline: true, SupportsMcpDesktop: true })
                {
                    renderer.ReleaseSharedTexture();
                    if (!_waitingAgentLogged)
                    {
                        _waitingAgentLogged = true;
                        _log?.Invoke("[direct-gpu] 等待副会话代理上线后启动纯显存直传…");
                    }
                    lock (_gate)
                    {
                        _boundRenderer = null;
                        _nextAttemptTick = Environment.TickCount64 + 1500;
                        _rpcInFlight = false;
                    }
                    return;
                }

                if (needStart)
                {
                    var startCall = new McpCallFrame
                    {
                        Op = "gpu_direct_start",
                        Text = $"{ctrlName}|{target}",
                        Width = width,
                        Height = height,
                        HoldMs = _targetFps,
                    };
                    var reply = await server.CallMcpAsync(startCall, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                    if (reply.Ok)
                    {
                        lock (_gate)
                        {
                            _agentStarted = true;
                            _waitingAgentLogged = false;
                            _rpcInFlight = false;
                        }
                        _log?.Invoke($"[direct-gpu] 已启动副会话纯显存直传：{reply.Data}（共享纹理={sharedName}，渲染端={rendererAdapter} luid=0x{rendererLuid:X16}）。");
                        _ = PollStatusOnceAsync(server, delayMs: 1200);
                    }
                    else
                    {
                        renderer.ReleaseSharedTexture();
                        lock (_gate)
                        {
                            _boundRenderer = null;
                            _nextAttemptTick = Environment.TickCount64 + 3000;
                            _rpcInFlight = false;
                        }
                        if (directPresentation)
                            Volatile.Write(ref _directSetupError, reply.Error ?? "Agent 启动失败");
                        _log?.Invoke($"[direct-gpu] 代理启动纯显存直传失败：{reply.Error}（将稍后重试；如确认当前机器无独显，请改用「FreeRDP 内嵌」或「mstscax」）。");
                    }
                }
                else if (needRebind)
                {
                    var rebindCall = new McpCallFrame
                    {
                        Op = "gpu_direct_rebind",
                        Text = target,
                        Width = width,
                        Height = height,
                    };
                    var reply = await server.CallMcpAsync(rebindCall, TimeSpan.FromSeconds(4), CancellationToken.None).ConfigureAwait(false);
                    if (reply.Ok)
                    {
                        lock (_gate) { _rpcInFlight = false; }
                        _log?.Invoke($"[direct-gpu] 切页换绑共享显存纹理成功：{reply.Data}（渲染端={rendererAdapter} luid=0x{rendererLuid:X16}）。");
                    }
                    else
                    {
                        renderer.ReleaseSharedTexture();
                        if (directPresentation)
                            Volatile.Write(ref _directSetupError, reply.Error ?? "Agent 换绑失败");
                        else
                            Volatile.Write(ref _fatal, true);
                        lock (_gate) { _rpcInFlight = false; }
                        ReleaseSuppressIfActive("显存纹理换绑失败");
                        _log?.Invoke($"[direct-gpu] 显存直传不可用：换绑跨会话共享纹理失败（{reply.Error}）。如本机无独显或跨显卡不兼容，请改用「FreeRDP 内嵌」或「mstscax」。");
                    }
                }
            }
            catch (Exception ex)
            {
                renderer.ReleaseSharedTexture();
                lock (_gate)
                {
                    _boundRenderer = null;
                    _nextAttemptTick = Environment.TickCount64 + 3000;
                    if (directPresentation)
                        Volatile.Write(ref _directSetupError, ex.Message);
                    _rpcInFlight = false;
                }
                _log?.Invoke($"[direct-gpu] 显存直传握手异常：{ex.Message}");
            }
        });
    }

    private async Task PollStatusOnceAsync(AgentSessionServer server, int delayMs)
    {
        try
        {
            if (delayMs > 0) await Task.Delay(delayMs).ConfigureAwait(false);
            if (_disposed != 0) return;
            var reply = await server.CallMcpAsync(new McpCallFrame { Op = "gpu_direct_status" }, TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
            if (!reply.Ok || string.IsNullOrWhiteSpace(reply.Data)) return;
            _log?.Invoke($"[direct-gpu] 代理状态：{reply.Data}");
            using var doc = JsonDocument.Parse(reply.Data);
            var root = doc.RootElement;
            if (root.TryGetProperty("adapterLuid", out var luidEl) && luidEl.TryGetInt64(out var luid) && luid != 0)
            {
                Volatile.Write(ref _agentAdapterLuid, luid);
            }
            if (root.TryGetProperty("fatal", out var fatalEl) && fatalEl.ValueKind == JsonValueKind.True)
            {
                var err = root.TryGetProperty("lastError", out var errEl) ? errEl.GetString() : "未知显存直传错误";
                if (root.TryGetProperty("sharedTexture", out var target) &&
                    target.GetString()?.StartsWith("present:", StringComparison.Ordinal) == true)
                    return; // UI tick handles transition back to the keyed-mutex path.
                HandleFatalFromAgent(err ?? "未知显存直传错误");
            }
        }
        catch { }
    }

    private void HandleFatalFromAgent(string error)
    {
        if (_fatalStatusLogged) return;
        _fatalStatusLogged = true;
        Volatile.Write(ref _fatal, true);
        ReleaseSuppressIfActive("显存直传致命错误");
        _log?.Invoke($"[direct-gpu] 显存直传报错已停用（已保留底层 RDP 画面）：{error}。如当前机器无独显或双显卡不兼容，请在设置中改用「FreeRDP 内嵌」或「mstscax」。");
    }

    private void ReleaseSuppressIfActive(string reason)
    {
        lock (_gate)
        {
            Volatile.Write(ref _graphicsStopActive, false);
            if (!Volatile.Read(ref _suppressed)) return;
            _client.SetSuppressOutput(false);
            Volatile.Write(ref _suppressed, false);
        }
        _log?.Invoke($"[direct-gpu] 已恢复全屏 RDP 图形（{reason}）。");
    }

    /// <summary>
    /// 纯显存零拷贝渲染拍（仅操作 DXGI 共享纹理 → SwapChain，不触碰任何共享内存像素槽）。
    /// 关键不变量：在校验到真实非黑共享显存帧（_warmupVerified == true）之前，
    /// 绝不覆盖 SwapChain 或拦截底层 RDP 画面（始终返回 UseRdp 透传真实 RDP 帧，彻底杜绝首连黑屏）；
    /// 若检测到 WGC 绑定到黑屏显示拓扑（非黑采样 &lt; 8/16），自动触发代理 gpu_direct_reset_wgc 自愈重建。
    /// </summary>
    internal DirectTickOutcome Tick(RdpD3DRenderer renderer, int rdpFrameSeq, out bool presented, bool forceLatest = false)
    {
        presented = false;
        if (_disposed != 0 || Volatile.Read(ref _fatal))
        {
            return DirectTickOutcome.UseRdp;
        }

        var directError = Volatile.Read(ref _directSetupError);
        if (_useDirectPresentation && directError is not null)
        {
            FallBackFromDirect(renderer, directError);
            return DirectTickOutcome.UseRdp;
        }
        EnsureBoundOnUi(renderer, rdpFrameSeq);
        lock (_gate)
        {
            if (_rpcInFlight || !_agentStarted)
                return DirectTickOutcome.UseRdp;
        }

        var ctrl = _ctrl;
        if (_useDirectPresentation && ctrl is not null)
            return TickDirect(renderer, ctrl, out presented);
        if (ctrl is null || !ctrl.ProducerOnline)
        {
            return DirectTickOutcome.UseRdp;
        }

        if (ctrl.HasFatalError)
        {
            if (!_fatalStatusLogged)
            {
                var server = _serverProvider();
                if (server is { IsOnline: true })
                {
                    _ = PollStatusOnceAsync(server, delayMs: 0);
                }
                else
                {
                    HandleFatalFromAgent("代理上报显存直传初始化失败");
                }
            }
            return DirectTickOutcome.UseRdp;
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var hbMs = ctrl.HeartbeatMs;
        if (hbMs > 0 && nowMs - hbMs > HeartbeatStaleMs)
        {
            ReleaseSuppressIfActive("显存代理心跳超时");
            return DirectTickOutcome.UseRdp;
        }

        if (!ctrl.IsGpuSharedActive)
        {
            return DirectTickOutcome.UseRdp;
        }

        var pubSeq = ctrl.PublishedSeq;
        if (pubSeq == 0)
        {
            return DirectTickOutcome.UseRdp;
        }

        // 预热校验阶段：未采到真实非黑显存帧前，绝不接管 SwapChain，继续让 RdpView 绘制底层真实 RDP 画面！
        if (!_warmupVerified)
        {
            var nowTick = Environment.TickCount64;
            if (nowTick - _lastNonBlackCheckTickMs < NonBlackRecheckIntervalMs)
            {
                return DirectTickOutcome.UseRdp;
            }
            _lastNonBlackCheckTickMs = nowTick;

            var nonBlack = SampleSharedTextureNonBlack(renderer);
            if (nonBlack < MinWarmupNonBlackSamples)
            {
                TryTriggerStaleWgcReset(nonBlack, pubSeq);
                return DirectTickOutcome.UseRdp;
            }

            _warmupVerified = true;
            if (renderer.TryPresentFromSharedTexture(out _))
            {
                Volatile.Write(ref _lastSeq, pubSeq);
                presented = true;
                _presentedCount++;
            }
            if (!Volatile.Read(ref _suppressed) && EffectiveSuppressAllowed)
            {
                if (_client.SetSuppressOutput(true))
                {
                    Volatile.Write(ref _suppressed, true);
                    renderer.ReleaseDirtyFrameTexture();
                    renderer.ReleaseStaging();
                    _log?.Invoke($"[direct-gpu] 纯显存直传预热校验通过（seq={pubSeq}，非黑采样={nonBlack}/16，WGC 自愈重建={_wgcResetCount} 次），已无感接管画面并启用零拥塞零解码静默。");
                }
            }
            return presented ? DirectTickOutcome.NewFrame : DirectTickOutcome.UseRdp;
        }

        if (!forceLatest && pubSeq == Volatile.Read(ref _lastSeq))
        {
            return DirectTickOutcome.KeepLastFrame;
        }

        if (renderer.TryPresentFromSharedTexture(out var skippedBusy))
        {
            Volatile.Write(ref _lastSeq, pubSeq);
            presented = true;
            _presentedCount++;

            if (!Volatile.Read(ref _suppressed) && EffectiveSuppressAllowed)
            {
                if (_client.SetSuppressOutput(true))
                {
                    Volatile.Write(ref _suppressed, true);
                }
            }
            if (Volatile.Read(ref _suppressed))
            {
                renderer.ReleaseDirtyFrameTexture();
                renderer.ReleaseStaging();
            }
            return DirectTickOutcome.NewFrame;
        }

        if (skippedBusy)
        {
            return DirectTickOutcome.KeepLastFrame;
        }

        return DirectTickOutcome.UseRdp;
    }

    /// <summary>
    /// 检测到 WGC 绑定到断连前的黑屏显示拓扑时（RDP 已有真实画面但 WGC 共享显存仍为 0/16 全黑），
    /// 自动下发 gpu_direct_reset_wgc 重建 WGC 采集器并重新绑定当前活跃显示器，无需手动断开重连。
    /// </summary>
    private void TryTriggerStaleWgcReset(int nonBlack, ulong pubSeq)
    {
        var nowTick = Environment.TickCount64;
        lock (_gate)
        {
            if (_wgcResetInFlight || _rpcInFlight || _wgcResetCount >= MaxStaleWgcResets)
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
        }

        var attempt = _wgcResetCount;
        _log?.Invoke($"[direct-gpu] 检测到 WGC 画面全黑（非黑采样={nonBlack}/16，seq={pubSeq}），保持 RDP 真实画面显示并自动重建 WGC 采集器（第 {attempt}/{MaxStaleWgcResets} 次）…");

        _ = Task.Run(async () =>
        {
            try
            {
                var server = _serverProvider();
                if (server is { IsOnline: true, SupportsMcpDesktop: true })
                {
                    var reply = await server.CallMcpAsync(new McpCallFrame { Op = "gpu_direct_reset_wgc" }, TimeSpan.FromSeconds(4), CancellationToken.None).ConfigureAwait(false);
                    if (reply.Ok)
                    {
                        _log?.Invoke($"[direct-gpu] WGC 自愈重建完成（第 {attempt} 次）：{reply.Data}");
                    }
                    else
                    {
                        _log?.Invoke($"[direct-gpu] WGC 自愈重建失败（第 {attempt} 次）：{reply.Error}");
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[direct-gpu] WGC 自愈重建异常：{ex.Message}");
            }
            finally
            {
                lock (_gate) { _wgcResetInFlight = false; }
            }
        });
    }

    private DirectTickOutcome TickDirect(RdpD3DRenderer renderer, DirectGpuControlBlock ctrl, out bool presented)
    {
        presented = false;
        if (ctrl.HasFatalError)
        {
            FallBackFromDirect(renderer, "Agent 无法挂载直呈缓冲，请查看代理状态日志");
            return DirectTickOutcome.UseRdp;
        }
        if (!_warmupVerified && Environment.TickCount64 >= _directStartupDeadline)
        {
            FallBackFromDirect(renderer, "等待非黑直呈帧超时");
            return DirectTickOutcome.UseRdp;
        }
        if (!ctrl.ProducerOnline || !ctrl.IsGpuSharedActive ||
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ctrl.HeartbeatMs > HeartbeatStaleMs)
        {
            ReleaseSuppressIfActive("直呈代理暂不可用");
            renderer.RestoreRdpSurface();
            return DirectTickOutcome.UseRdp;
        }

        DirectBgraSpanConsumer? warmup = null;
        int nonBlack = -1;
        if (!_warmupVerified)
        {
            var now = Environment.TickCount64;
            if (now - _lastNonBlackCheckTickMs < NonBlackRecheckIntervalMs)
                return DirectTickOutcome.UseRdp;
            _lastNonBlackCheckTickMs = now;
            warmup = (pixels, width, height, stride) =>
            {
                nonBlack = CountNonBlackSamples(pixels, width, height, stride);
                return nonBlack >= MinWarmupNonBlackSamples;
            };
        }
        if (!renderer.TryPresentDirect(warmup, out var error))
        {
            if (error is not null)
            {
                FallBackFromDirect(renderer, error);
                return DirectTickOutcome.UseRdp;
            }
            if (nonBlack >= 0) TryTriggerStaleWgcReset(nonBlack, ctrl.PublishedSeq);
            CheckGraphicsStop(presented: false);
            return _warmupVerified ? DirectTickOutcome.KeepLastFrame : DirectTickOutcome.UseRdp;
        }

        if (!_warmupVerified)
        {
            _warmupVerified = true;
            _log?.Invoke($"[direct-gpu] Composition Swapchain 直呈已启用（非黑采样={nonBlack}/16，主控无 BackBuffer CopyResource）。");
        }
        presented = true;
        _presentedCount++;
        if (!Volatile.Read(ref _suppressed) && EffectiveSuppressAllowed && _client.SetSuppressOutput(true))
        {
            Volatile.Write(ref _suppressed, true);
            renderer.ReleaseDirtyFrameTexture();
            renderer.ReleaseStaging();
        }
        CheckGraphicsStop(presented: true);
        return DirectTickOutcome.NewDirectFrame;
    }

    private void CheckGraphicsStop(bool presented)
    {
        if (!StopRdpGraphicsRequested) return;

        var now = Environment.TickCount64;
        if (Volatile.Read(ref _graphicsStopActive))
        {
            if (presented) _graphicsStopFrameCount++;
            if (now - _graphicsStopWindowTick < GraphicsStopSampleMs) return;
            if (_graphicsStopFrameCount < GraphicsStopMinimumFrames)
                ReleaseSuppressIfActive($"停发 RDP 图形后的 2 秒内仅提交 {_graphicsStopFrameCount} 帧");
            _graphicsStopWindowTick = now;
            _graphicsStopFrameCount = 0;
            return;
        }

        if (!presented || _graphicsStopAttempted || !Volatile.Read(ref _suppressed)) return;
        if (now - _graphicsStopWindowTick >= GraphicsStopSampleMs)
        {
            _graphicsStopWindowTick = now;
            _graphicsStopFrameCount = 0;
        }
        if (++_graphicsStopFrameCount < GraphicsStopWarmupFrames) return;

        lock (_gate)
        {
            if (_disposed != 0 || _fatal || !EffectiveSuppressAllowed || !Volatile.Read(ref _suppressed)) return;
            _graphicsStopAttempted = true;
            if (!_client.SetSuppressOutput(true, stopGraphics: true)) return;
            _graphicsStopFrameCount = 0;
            _graphicsStopWindowTick = now;
            Volatile.Write(ref _graphicsStopActive, true);
        }
        _log?.Invoke("[direct-gpu] 已排队发送停发 RDP 图形请求，将监测直呈帧。");
    }

    private void FallBackFromDirect(RdpD3DRenderer renderer, string reason)
    {
        lock (_gate)
        {
            _useDirectPresentation = false;
            _directSetupError = null;
            _agentStarted = false;
            _boundRenderer = null;
            _nextAttemptTick = 0;
            _warmupVerified = false;
            _wgcResetCount = 0;
        }
        ReleaseSuppressIfActive("共享纹理直呈回退");
        renderer.RestoreRdpSurface();
        renderer.ReleaseSharedTexture();
        _log?.Invoke($"[direct-gpu] 共享纹理直呈回退至原有显存路径：{reason}");
    }

    private static int SampleSharedTextureNonBlack(RdpD3DRenderer renderer)
    {
        int count = 0;
        renderer.TryCaptureSharedTextureBgra((pixels, width, height, stride) =>
        {
            count = CountNonBlackSamples(pixels, width, height, stride);
            return count >= MinWarmupNonBlackSamples;
        }, releaseKey0OnReject: true);
        return count;
    }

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

    /// <summary>
    /// 供 MCP `yomori_screenshot` 按需从当前共享显存纹理直读一帧（无常驻 staging，无 23.7 MiB 共享内存环）。
    /// </summary>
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

        var server = _serverProvider();
        if (server is { IsOnline: true, SupportsMcpDesktop: true })
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await server.CallMcpAsync(new McpCallFrame { Op = "gpu_direct_stop" }, TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            });
        }

        DirectGpuControlBlock? ctrl;
        RdpD3DRenderer? renderer = null;
        lock (_gate)
        {
            ctrl = _ctrl;
            _ctrl = null;
            if (_boundRenderer is not null)
            {
                _boundRenderer.TryGetTarget(out renderer);
                _boundRenderer = null;
            }
        }
        renderer?.ReleaseSharedTexture();
        ctrl?.Dispose();
    }
}
