// -*- coding: utf-8 -*-
// 主控侧 TCP 会话的生命周期管理（P0.5d）。
//
// 每路完整通道端点 (归一化 Host, slug, port) 一条监听：端口存在通道配置里（agent_port），与按通道注册的
// 登录自启任务和代理单实例互斥锁保持同一身份规则；密钥从该通道已保存的 RDP 密码派生，
// 写到代理账户也能读的 %ProgramData%\Yomori\rdp\<slug>\agent.key。
// 监听必须在用户点「开始执行」之前就开好 —— 代理由目标账户登录时拉起，
// 主控晚于代理启动是常态，靠客户端重连兜底。

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Yomori.Models;

namespace Yomori.Services;

internal sealed class AgentSessionLease : IDisposable
{
    private ChannelSessionRegistry? _owner;

    internal AgentSessionLease(
        ChannelSessionRegistry owner,
        long id,
        string channelId,
        string endpointKey,
        AgentSessionGateway gateway)
    {
        _owner = owner;
        Id = id;
        ChannelId = channelId;
        EndpointKey = endpointKey;
        Gateway = gateway;
    }

    internal long Id { get; }
    internal string ChannelId { get; }
    internal string EndpointKey { get; }
    internal AgentSessionGateway Gateway { get; }

    internal bool Release() => Interlocked.Exchange(ref _owner, null)?.ReleaseLease(this) ?? false;

    public void Dispose() => Release();
}

internal sealed class ChannelSessionRegistry : IDisposable
{
    private sealed class EndpointCloseFence
    {
        internal EndpointCloseFence(int port) => Port = port;
        internal int Port { get; }

        internal enum WaitResult
        {
            Completed,
            Pending,
            Cancelled,
            Reentrant
        }

        private readonly object _gate = new();
        private bool _completed;
        private bool _cancelled;
        private int _closingThreadId;

        internal void BeginClose()
        {
            lock (_gate)
            {
                _closingThreadId = Environment.CurrentManagedThreadId;
            }
        }

        internal WaitResult Wait(int millisecondsTimeout)
        {
            lock (_gate)
            {
                if (_cancelled) return WaitResult.Cancelled;
                if (_completed) return WaitResult.Completed;
                if (_closingThreadId == Environment.CurrentManagedThreadId) return WaitResult.Reentrant;
                Monitor.Wait(_gate, millisecondsTimeout);
                if (_cancelled) return WaitResult.Cancelled;
                if (_completed) return WaitResult.Completed;
                return _closingThreadId == Environment.CurrentManagedThreadId
                    ? WaitResult.Reentrant
                    : WaitResult.Pending;
            }
        }

        internal WaitResult WaitForCompletion(int millisecondsTimeout)
        {
            lock (_gate)
            {
                if (_completed) return WaitResult.Completed;
                if (_closingThreadId == Environment.CurrentManagedThreadId) return WaitResult.Reentrant;
                Monitor.Wait(_gate, millisecondsTimeout);
                if (_completed) return WaitResult.Completed;
                return _closingThreadId == Environment.CurrentManagedThreadId
                    ? WaitResult.Reentrant
                    : WaitResult.Pending;
            }
        }

        internal void CancelWaiters()
        {
            lock (_gate)
            {
                _cancelled = true;
                Monitor.PulseAll(_gate);
            }
        }

        internal void Complete()
        {
            lock (_gate)
            {
                _completed = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private sealed class GatewayRelease
    {
        internal GatewayRelease(string endpointKey, AgentSessionGateway gateway, EndpointCloseFence fence)
        {
            EndpointKey = endpointKey;
            Gateway = gateway;
            Fence = fence;
        }

        internal string EndpointKey { get; }
        internal AgentSessionGateway Gateway { get; }
        internal EndpointCloseFence Fence { get; }
    }

    private sealed class GatewayStartFailure
    {
        internal GatewayStartFailure(string endpointKey, GatewayCreation creation, EndpointCloseFence fence)
        {
            EndpointKey = endpointKey;
            Creation = creation;
            Fence = fence;
        }

        internal string EndpointKey { get; }
        internal GatewayCreation Creation { get; }
        internal EndpointCloseFence Fence { get; }
    }

    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, AgentSessionGateway> _gateways =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _channelEndpoints =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<AgentSessionLease> _activeLeases = new();
    private readonly Dictionary<string, int> _activeLeaseCounts =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingCloseEndpoints =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EndpointCloseFence> _closingEndpoints =
        new(StringComparer.OrdinalIgnoreCase);
    private long _nextLeaseId;
    private bool _disposed;

    internal static string EndpointKey(string host, string slug, int port) =>
        $"{slug}:{port}@{RdpTargets.Normalize(host)}";

    private static string? TryEndpointKey(RdpChannel? channel)
    {
        if (channel is null || channel.AgentPort is < RdpConfig.AgentPortStart or > RdpConfig.AgentPortEnd)
        {
            return null;
        }

        return EndpointKey(channel.Host, RdpChannelPaths.Slug(channel.User), channel.AgentPort);
    }

    public ChannelSessionRegistry(Action<string> log) => _log = log;

    internal event Action<string?>? TimelineArtifactsChanged;

    /// <summary>启动时给所有配置完整的通道开户；失败的写日志但不影响界面启动。</summary>
    public void StartListeners(IEnumerable<RdpChannel> channels)
    {
        foreach (var channel in channels)
        {
            if (channel is null || !channel.IsConfigured) continue;
            GetOrCreate(channel);
        }
    }

    internal AgentSessionGateway? FindExisting(RdpChannel channel)
    {
        var key = TryEndpointKey(channel);
        if (!channel.IsConfigured || key is null) return null;
        lock (_gate)
        {
            return _channelEndpoints.TryGetValue(channel.Id, out var mapped)
                && string.Equals(key, mapped, StringComparison.OrdinalIgnoreCase)
                && _gateways.TryGetValue(key, out var gateway)
                && string.Equals(gateway.CaptureHost, channel.Host, StringComparison.OrdinalIgnoreCase) ? gateway : null;
        }
    }

    /// <summary>取（必要时创建）该通道的 TCP 网关。</summary>
    public AgentSessionGateway? GetOrCreate(RdpChannel channel, bool waitForClose = true)
    {
        if (channel is null || !channel.IsConfigured) return null;

        var slug = RdpChannelPaths.Slug(channel.User);
        var port = channel.AgentPort;
        if (port is < RdpConfig.AgentPortStart or > RdpConfig.AgentPortEnd)
        {
            FailureLog.Write("agent-manager.invalid-port", correlation: channel.Id, code: port);
            Log($"通道「{channel.DisplayName}」没有有效的代理端口（agent_port={port}），不监听。", channel.Id, port);
            return null;
        }

        var key = EndpointKey(channel.Host, slug, port);

        AgentSessionGateway? gateway = null;
        GatewayRelease? stale = null;
        GatewayStartFailure? failed = null;
        bool portBusy = false;
        while (true)
        {
            EndpointCloseFence? closing;
            lock (_gate)
            {
                if (_disposed)
                {
                    FailureLog.Write("agent-manager.listener-after-dispose", correlation: channel.Id, code: port);
                    return null;
                }

                closing = FindClosingEndpointLocked(key, port);
                if (closing is null)
                {
                    if (!_gateways.TryGetValue(key, out gateway))
                    {
                        // A different endpoint name cannot own the same loopback listener port.
                        // In particular, do not rewrite a leased old endpoint's key to attempt a new start.
                        if (HasPortOwnerLocked(port))
                        {
                            portBusy = true;
                            break;
                        }
                        var creation = CreateGateway(channel, slug, port);
                        var created = creation.Gateway;
                        if (_disposed || !creation.Started || created is null)
                        {
                            if (creation.Server is not null)
                            {
                                var fence = new EndpointCloseFence(port);
                                _closingEndpoints[key] = fence;
                                failed = new GatewayStartFailure(key, creation, fence);
                            }
                            break;
                        }
                        gateway = created;
                        _gateways[key] = gateway;
                    }
                    stale = TrackChannelEndpointLocked(channel, key);
                    break;
                }
            }
            if (!waitForClose)
            {
                FailureLog.Write("agent-manager.endpoint-close-pending", correlation: channel.Id, code: port,
                    level: FailureLog.Level.Warning);
                return null;
            }
            var wait = closing.Wait(250);
            if (wait is EndpointCloseFence.WaitResult.Cancelled or EndpointCloseFence.WaitResult.Reentrant)
                return null;
        }

        if (portBusy)
        {
            FailureLog.Write("agent-manager.port-owned-by-other-endpoint", correlation: channel.Id, code: port);
            Log($"通道「{channel.DisplayName}」的代理端口 {port} 仍由另一个端点使用，本次未监听。", channel.Id, port);
            return null;
        }
        if (failed is not null)
        {
            CloseFailedStart(failed);
            return null;
        }
        if (gateway is null) return null;
        if (stale is not null)
        {
            QueueCloseReleased(stale);
            Log($"通道「{channel.DisplayName}」端点已变更，正在关闭旧监听 {stale.Gateway.Port}。", channel.Id, stale.Gateway.Port);
        }
        return gateway;
    }

    private EndpointCloseFence? FindClosingEndpointLocked(string endpointKey, int port)
    {
        if (_closingEndpoints.TryGetValue(endpointKey, out var exact)) return exact;
        // The physical listener is shared by port, even when Host/slug change.
        foreach (var fence in _closingEndpoints.Values)
        {
            if (fence.Port == port) return fence;
        }
        return null;
    }

    private bool HasPortOwnerLocked(int port)
    {
        foreach (var gateway in _gateways.Values)
        {
            if (gateway.Port == port) return true;
        }
        return false;
    }

    private GatewayCreation CreateGateway(RdpChannel channel, string slug, int port)
        => ChannelGatewayFactory.CreateGateway(channel, slug, port, EnsureKey, _log, Log, NotifyTimelineArtifactsChanged);

    private void CloseFailedStart(GatewayStartFailure failure)
    {
        failure.Fence.BeginClose();
        try { CloseFailedStartResources(failure.Creation); }
        finally
        {
            lock (_gate)
            {
                if (_closingEndpoints.TryGetValue(failure.EndpointKey, out var current) &&
                    ReferenceEquals(current, failure.Fence))
                {
                    _closingEndpoints.Remove(failure.EndpointKey);
                }
            }
            failure.Fence.Complete();
        }
    }

    private static void CloseFailedStartResources(GatewayCreation creation)
    {
        var gateway = creation.Gateway;
        if (gateway is not null) ChannelSessionRelease.Close(gateway);
        else
        {
            var server = creation.Server;
            if (server is not null) ChannelSessionRelease.CloseListener(server);
        }
    }

    private GatewayRelease? TrackChannelEndpointLocked(RdpChannel channel, string newKey)
    {
        if (string.IsNullOrWhiteSpace(channel.Id)) return null;
        _channelEndpoints.TryGetValue(channel.Id, out var prevKey);
        _channelEndpoints[channel.Id] = newKey;
        _pendingCloseEndpoints.Remove(newKey);
        if (prevKey is null || string.Equals(prevKey, newKey, StringComparison.OrdinalIgnoreCase)) return null;
        return ReleaseEndpointLocked(prevKey);
    }

    private GatewayRelease? ReleaseEndpointLocked(string endpointKey, AgentSessionGateway? expectedGateway = null)
    {
        _pendingCloseEndpoints.Remove(endpointKey);
        foreach (var mapped in _channelEndpoints.Values)
        {
            if (string.Equals(mapped, endpointKey, StringComparison.OrdinalIgnoreCase)) return null;
        }
        if (_activeLeaseCounts.TryGetValue(endpointKey, out var activeLeases) && activeLeases > 0)
        {
            if (_gateways.ContainsKey(endpointKey)) _pendingCloseEndpoints.Add(endpointKey);
            return null;
        }
        if (!_gateways.TryGetValue(endpointKey, out var gateway) ||
            (expectedGateway is not null && !ReferenceEquals(gateway, expectedGateway)) ||
            _closingEndpoints.ContainsKey(endpointKey)) return null;
        var fence = new EndpointCloseFence(gateway.Port);
        _closingEndpoints[endpointKey] = fence;
        if (!_gateways.TryRemove(endpointKey, out var removed))
        {
            _closingEndpoints.Remove(endpointKey);
            return null;
        }
        return new GatewayRelease(endpointKey, removed, fence);
    }

    internal AgentSessionLease? TryAcquireLease(RdpChannel channel, AgentSessionGateway expectedGateway)
    {
        if (string.IsNullOrWhiteSpace(channel.Id) || TryEndpointKey(channel) is not { } expectedKey) return null;
        var id = channel.Id.Trim();
        lock (_gate)
        {
            if (_disposed || !_channelEndpoints.TryGetValue(id, out var endpointKey) ||
                !_gateways.TryGetValue(endpointKey, out var gateway) ||
                _closingEndpoints.ContainsKey(endpointKey)) return null;
            if (!string.Equals(endpointKey, expectedKey, StringComparison.OrdinalIgnoreCase) ||
                !ReferenceEquals(gateway, expectedGateway)) return null;
            var lease = new AgentSessionLease(this, ++_nextLeaseId, id, endpointKey, gateway);
            _activeLeases.Add(lease);
            _activeLeaseCounts[endpointKey] = _activeLeaseCounts.TryGetValue(endpointKey, out var count)
                ? count + 1
                : 1;
            return lease;
        }
    }

    internal bool ReleaseLease(AgentSessionLease lease)
    {
        GatewayRelease? released;
        lock (_gate)
        {
            if (!_activeLeases.Remove(lease)) return false;
            var endpointKey = lease.EndpointKey;
            if (_activeLeaseCounts.TryGetValue(endpointKey, out var count))
            {
                if (count > 1) _activeLeaseCounts[endpointKey] = count - 1;
                else _activeLeaseCounts.Remove(endpointKey);
            }
            released = ReleaseEndpointLocked(endpointKey, lease.Gateway);
        }
        if (released is not null) QueueCloseReleased(released);
        return true;
    }

    // Reload is passive: remove only stale bindings, never open a listener or rewrite credentials.
    internal void ReconcileBindings(IEnumerable<RdpChannel> configured, RdpChannel settingsChannel)
    {
        var desired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Include(RdpChannel channel)
        {
            if (channel.IsConfigured && !string.IsNullOrWhiteSpace(channel.Id) && TryEndpointKey(channel) is { } key)
                desired[channel.Id] = key;
        }
        Include(settingsChannel);
        foreach (var candidate in configured) Include(candidate);

        var releases = new List<GatewayRelease>();
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var binding in new List<KeyValuePair<string, string>>(_channelEndpoints))
            {
                if ((!desired.TryGetValue(binding.Key, out var expected) ||
                     !string.Equals(expected, binding.Value, StringComparison.OrdinalIgnoreCase)) &&
                    UnbindChannelLocked(binding.Key, binding.Value, out var released) && released is not null)
                    releases.Add(released);
            }
        }
        // Every removed gateway already has a close fence. Keep potentially slow listener/model
        // shutdown off the save/reload UI path, without allowing the endpoint to reopen early.
        foreach (var release in releases) QueueCloseReleased(release);
    }

    internal bool UnbindChannel(string? channelId, string? expectedKey = null)
    {
        if (string.IsNullOrWhiteSpace(channelId)) return false;
        var id = channelId.Trim();
        GatewayRelease? released;
        lock (_gate)
        {
            if (!UnbindChannelLocked(id, expectedKey, out released)) return false;
        }
        if (released is not null) CloseReleased(released);
        return true;
    }

    private bool UnbindChannelLocked(string id, string? expectedKey, out GatewayRelease? released)
    {
        released = null;
        if (expectedKey is not null && (!_channelEndpoints.TryGetValue(id, out var current) ||
            !string.Equals(current, expectedKey, StringComparison.OrdinalIgnoreCase))) return false;
        if (!_channelEndpoints.Remove(id, out var endpointKey)) return false;
        released = ReleaseEndpointLocked(endpointKey);
        return true;
    }

    private void QueueCloseReleased(GatewayRelease release)
    {
        void FinishClose()
        {
            try { CloseReleased(release); }
            catch (Exception error) { FailureLog.Write("agent-manager.close-reconciled", error, release.Gateway.Server.ChannelId, release.Gateway.Port); }
        }

        try
        {
            if (ThreadPool.QueueUserWorkItem(_ => FinishClose())) return;
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-manager.queue-reconciled-close", error, release.Gateway.Server.ChannelId, release.Gateway.Port);
        }

        FinishClose();
    }

    /// <summary>
    /// 保存 RDP 密码成功后立即刷新 agent.key（协议 3.3.2）。服务端每次握手都重读 key，
    /// 所以写盘成功后代理下次重连自动用新密码，无需重启主控或重新部署。
    /// </summary>
    public bool RefreshKey(RdpChannel channel, string password)
    {
        if (channel is null || string.IsNullOrEmpty(password))
        {
            FailureLog.Write("agent-manager.key-refresh-invalid-input", correlation: channel?.Id);
            return false;
        }

        var port = channel.AgentPort;
        bool changed;
        bool startListener;
        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    FailureLog.Write("agent-manager.key-refresh-after-dispose", correlation: channel.Id, code: port);
                    return false;
                }

                var slug = RdpChannelPaths.Slug(channel.User);
                var keyPath = Path.Combine(RdpChannelPaths.AgentBridgeDir(slug), "agent.key");
                if (!EnsureKey(channel, slug, keyPath, password, out changed, out var error))
                {
                    FailureLog.Write("agent-manager.key-refresh-rejected", correlation: channel.Id, code: port);
                    Log($"通道「{channel.DisplayName}」更新代理密钥失败：{error}", channel.Id, port);
                    return false;
                }
                var key = TryEndpointKey(channel);
                startListener = channel.IsConfigured && key is not null && !_gateways.ContainsKey(key);
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("agent-manager.key-refresh", ex, channel.Id, port);
            return false;
        }

        if (changed) Log($"通道「{channel.DisplayName}」的代理密钥已随密码更新，代理下次重连生效。", channel.Id, port);
        if (startListener) GetOrCreate(channel, waitForClose: false);
        return true;
    }

    private bool EnsureKey(RdpChannel channel, string slug, string path, string password, out bool changed, out string error)
    {
        var derived = AgentKeyStore.DeriveKey(password, slug);
        changed = !string.Equals(AgentKeyStore.ReadKey(path, channel.Id), derived, StringComparison.Ordinal);
        error = string.Empty;
        if (!changed) return true;

        // The on-disk bridge key is shared by slug even when the logical endpoints differ by
        // host or port. An existing or closing gateway can still authenticate using that file.
        // A matching key requires no write; a different key must not replace another owner's key.
        if (KeyResourceHasOtherOwnerLocked(TryEndpointKey(channel), slug))
        {
            error = "同名账户的另一代理端点仍在使用该密钥，暂不能覆盖。";
            return false;
        }
        return AgentKeyStore.WriteKey(path, password, slug, channel.User,
            RdpTargets.IsLocal(channel.Host, channel.Id), out error, channel.Id);
    }

    private bool KeyResourceHasOtherOwnerLocked(string? endpointKey, string slug)
    {
        var prefix = slug + ":";
        foreach (var existing in _gateways.Keys)
        {
            if (existing.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(existing, endpointKey, StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (var closing in _closingEndpoints.Keys)
        {
            if (closing.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>该通道当前是否在线（没建过监听就是离线）。</summary>
    public bool IsOnline(RdpChannel channel)
    {
        var key = TryEndpointKey(channel);
        return key is not null && _gateways.TryGetValue(key, out var gateway) && gateway.IsOnline;
    }

    internal bool IsBusyForDailyPlan(RdpChannel channel)
    {
        var key = TryEndpointKey(channel);
        return key is not null && _gateways.TryGetValue(key, out var gateway) && gateway.IsOnline &&
            gateway.LastStatusPhase is "running" or "paused" or "stopping" or "starting";
    }

    /// <summary>
    /// 该账户通道「最后看到的 phase」（会话断开也保留，没有网关就是空串）。
    ///
    /// <para>只给 R14 的残留提示用：代理进程消失后，"它当时在不在跑任务"决定了
    /// 要不要提醒用户手动收尾。日志、界面都不该拿它当实时状态。</para>
    /// </summary>
    public string LastPhaseOf(string? user)
    {
        var prefix = RdpChannelPaths.Slug(user) + ":";
        var fallback = string.Empty;
        foreach (var pair in _gateways)
        {
            if (!pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var phase = pair.Value.LastStatusPhase;
            if (string.IsNullOrEmpty(phase))
            {
                continue;
            }

            if (pair.Value.IsOnline)
            {
                return phase;
            }

            if (fallback.Length == 0)
            {
                fallback = phase;
            }
        }

        return fallback;
    }

    /// <summary>
    /// 取该通道**已有**的服务端（不新建监听）。
    ///
    /// <para>给"显示代理版本/实现/完整性"这类只读查询用：真正的 <see cref="GetOrCreate"/>
    /// 会在没有网关时开监听、写 agent.key，放在界面刷新路径上是不可接受的副作用。</para>
    /// </summary>
    public AgentSessionServer? TryGetServer(RdpChannel? channel)
    {
        var key = TryEndpointKey(channel);
        return key is not null && _gateways.TryGetValue(key, out var gateway) ? gateway.Server : null;
    }



    private void CloseReleased(GatewayRelease release)
    {
        release.Fence.BeginClose();
        try { ChannelSessionRelease.Close(release.Gateway); }
        finally
        {
            lock (_gate)
            {
                if (_closingEndpoints.TryGetValue(release.EndpointKey, out var current) &&
                    ReferenceEquals(current, release.Fence))
                {
                    _closingEndpoints.Remove(release.EndpointKey);
                }
            }
            release.Fence.Complete();
        }
    }



    private void Log(string message, string? correlation, int port)
    {
        try { _log(message); }
        catch (Exception error) { FailureLog.Write("agent-manager.log-callback", error, correlation, port); }
    }

    private void NotifyTimelineArtifactsChanged(string stage, string? id, int port)
    {
        var observers = TimelineArtifactsChanged;
        if (observers is null) return;
        foreach (Action<string?> observer in observers.GetInvocationList())
        {
            try { observer(id); }
            catch (Exception error) { FailureLog.Write(stage, error, id, port); }
        }
    }

    public void Dispose()
    {
        List<AgentSessionGateway> gateways;
        List<EndpointCloseFence> closing;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            gateways = new List<AgentSessionGateway>(_gateways.Values);
            closing = new List<EndpointCloseFence>(_closingEndpoints.Values);
            _gateways.Clear();
            _channelEndpoints.Clear();
            _activeLeases.Clear();
            _activeLeaseCounts.Clear();
            _pendingCloseEndpoints.Clear();
        }
        foreach (var fence in closing) fence.CancelWaiters();
        foreach (var gateway in gateways) ChannelSessionRelease.Close(gateway);
        foreach (var fence in closing)
        {
            while (fence.WaitForCompletion(250) == EndpointCloseFence.WaitResult.Pending)
            {
            }
        }
    }
}
