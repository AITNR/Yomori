// -*- coding: utf-8 -*-
// 主控侧 TCP 会话的生命周期管理（P0.5d）。
//
// 每路通道端点 (slug, port) 一条监听：端口存在通道配置里（agent_port），与按通道注册的
// 登录自启任务和代理单实例互斥锁保持同一身份规则；密钥从该通道已保存的 RDP 密码派生，
// 写到代理账户也能读的 %ProgramData%\Yomori\rdp\<slug>\agent.key。
// 监听必须在用户点「开始执行」之前就开好 —— 代理由目标账户登录时拉起，
// 主控晚于代理启动是常态，靠客户端重连兜底。

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Yomori.Models;

namespace Yomori.Services;

public sealed class AgentSessionManager : IDisposable
{
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, AgentSessionGateway> _gateways =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _channelEndpoints =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal static string EndpointKey(string slug, int port) => $"{slug}:{port}";

    private static string? TryEndpointKey(RdpChannel? channel)
    {
        if (channel is null || channel.AgentPort is < RdpConfig.AgentPortStart or > RdpConfig.AgentPortEnd)
        {
            return null;
        }

        return EndpointKey(RdpChannelPaths.Slug(channel.User), channel.AgentPort);
    }

    public AgentSessionManager(Action<string> log) => _log = log;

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
    public AgentSessionGateway? GetOrCreate(RdpChannel channel)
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

        var key = EndpointKey(slug, port);

        AgentSessionGateway? gateway;
        AgentSessionGateway? stale;
        lock (_gate)
        {
            if (_disposed)
            {
                FailureLog.Write("agent-manager.listener-after-dispose", correlation: channel.Id, code: port);
                return null;
            }

            if (!_gateways.TryGetValue(key, out gateway))
            {
                gateway = CreateGateway(channel, slug, port);
                if (gateway is null) return null;
                _gateways[key] = gateway;
            }
            stale = TrackChannelEndpointLocked(channel, key);
        }

        if (stale is not null)
        {
            Log($"通道「{channel.DisplayName}」端点已变更，关闭旧监听 {stale.Port}。", channel.Id, stale.Port);
            Close(stale);
        }
        return gateway;
    }

    private AgentSessionGateway? CreateGateway(RdpChannel channel, string slug, int port)
    {
        AgentSessionServer? server = null;
        AgentSessionGateway? gateway = null;
        var stage = "agent-manager.read-credential";
        try
        {
            var password = RdpSessionService.ResolvePassword(channel.Host, channel.User);
            if (string.IsNullOrEmpty(password))
            {
                FailureLog.Write("agent-manager.credential-missing", correlation: channel.Id, code: port);
                Log($"通道「{channel.DisplayName}」读不到已保存的 RDP 密码，不生成 agent.key、不监听 {port}。", channel.Id, port);
                return null;
            }

            stage = "agent-manager.prepare-key";
            var bridgeDir = RdpChannelPaths.AgentBridgeDir(slug);
            var keyPath = Path.Combine(bridgeDir, "agent.key");
            if (!EnsureKey(channel, slug, keyPath, password, out _, out var error))
            {
                FailureLog.Write("agent-manager.key-write-rejected", correlation: channel.Id, code: port);
                Log($"通道「{channel.DisplayName}」写入 agent.key 失败：{error}", channel.Id, port);
                return null;
            }

            stage = "agent-manager.create-projector";
            var logProjector = new AgentLogProjector(
                view: null,
                baseDirectory: AppPaths.BaseDir,
                correlation: channel.Id);

            stage = "agent-manager.create-gateway";
            server = new AgentSessionServer(port, slug, keyPath, _log, channel.Id);
            gateway = new AgentSessionGateway(
                server,
                $"127.0.0.1:{port}",
                port,
                stats =>
                {
                    var written = AgentArtifactSink.PublishStats(bridgeDir, stats, message => Log(message, stats.Id, port));
                    if (written.HasVisibleChanges) NotifyTimelineArtifactsChanged("agent-artifact.stats-timeline-callback", stats.Id, port);
                },
                shot =>
                {
                    if (AgentArtifactSink.SaveShot(bridgeDir, shot, message => Log(message, shot.Id, port)) is not null)
                        NotifyTimelineArtifactsChanged("agent-artifact.shot-timeline-callback", shot.Id, port);
                },
                logProjector) { CaptureHost = channel.Host };
            stage = "agent-manager.start-listener";
            server.Start();
            return gateway;
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, channel.Id, port);
            if (gateway is not null) Close(gateway);
            else if (server is not null) CloseListener(server);
            var detail = stage == "agent-manager.start-listener" ? ex.Message : $"{ex.GetType().Name}（0x{ex.HResult:X8}）";
            Log($"通道「{channel.DisplayName}」启动代理监听 {port} 失败：{detail}", channel.Id, port);
            return null;
        }
    }

    private AgentSessionGateway? TrackChannelEndpointLocked(RdpChannel channel, string newKey)
    {
        if (string.IsNullOrWhiteSpace(channel.Id)) return null;
        _channelEndpoints.TryGetValue(channel.Id, out var prevKey);
        _channelEndpoints[channel.Id] = newKey;
        if (prevKey is null || string.Equals(prevKey, newKey, StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var mapped in _channelEndpoints.Values)
        {
            if (string.Equals(mapped, prevKey, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return _gateways.TryRemove(prevKey, out var stale) ? stale : null;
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
        if (startListener) GetOrCreate(channel);
        return true;
    }

    private static bool EnsureKey(RdpChannel channel, string slug, string path, string password, out bool changed, out string error)
    {
        var derived = AgentKeyStore.DeriveKey(password, slug);
        changed = !string.Equals(AgentKeyStore.ReadKey(path, channel.Id), derived, StringComparison.Ordinal);
        error = string.Empty;
        return !changed || AgentKeyStore.WriteKey(path, password, slug, channel.User,
            RdpTargets.IsLocal(channel.Host, channel.Id), out error, channel.Id);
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

    private static void Close(AgentSessionGateway gateway)
    {
        CloseListener(gateway.Server);
        try { gateway.Dispose(); }
        catch (Exception error) { FailureLog.Write("agent-manager.close-gateway", error, gateway.Server.ChannelId, gateway.Port); }
    }

    private static void CloseListener(AgentSessionServer server)
    {
        try { server.Dispose(); }
        catch (Exception error) { FailureLog.Write("agent-manager.close-listener", error, server.ChannelId, server.BoundPort); }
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
        ICollection<AgentSessionGateway> gateways;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            gateways = _gateways.Values;
            _gateways.Clear();
            _channelEndpoints.Clear();
        }
        foreach (var gateway in gateways) Close(gateway);
    }
}
