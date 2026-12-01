// -*- coding: utf-8 -*-
// 主控侧 TCP 会话的生命周期管理（P0.5d）。
//
// 一个账户一条监听：端口存在通道配置里（agent_port），密钥从该通道已保存的 RDP 密码派生，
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

    public AgentSessionManager(Action<string> log) => _log = log;

    /// <summary>启动时给所有配置完整的通道开户；失败的写日志但不影响界面启动。</summary>
    public void StartListeners(IEnumerable<RdpChannel> channels)
    {
        foreach (var channel in channels)
        {
            if (channel is null || !channel.IsConfigured) continue;
            GetOrCreate(channel);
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
            _log($"通道「{channel.DisplayName}」没有有效的代理端口（agent_port={port}），不监听。");
            return null;
        }

        lock (_gate)
        {
            if (_gateways.TryGetValue(slug, out var existing))
            {
                if (existing.Port == port) return existing;
                _log($"通道「{channel.DisplayName}」端口从 {existing.Port} 改为 {port}，重建监听。");
                Close(existing);
                _gateways.TryRemove(slug, out _);
            }

            var password = RdpSessionService.ResolvePassword(channel.Host, channel.User);
            if (string.IsNullOrEmpty(password))
            {
                _log($"通道「{channel.DisplayName}」读不到已保存的 RDP 密码，不生成 agent.key、不监听 {port}。");
                return null;
            }

            var keyPath = Path.Combine(RdpChannelPaths.AgentBridgeDir(slug), "agent.key");
            var derived = AgentKeyStore.DeriveKey(password, slug);
            if (!string.Equals(AgentKeyStore.ReadKey(keyPath), derived, StringComparison.Ordinal))
            {
                if (!AgentKeyStore.WriteKey(keyPath, password, slug, channel.User, out var error))
                {
                    _log($"通道「{channel.DisplayName}」写入 agent.key 失败：{error}");
                    return null;
                }
            }

            AgentSessionServer server;
            try
            {
                server = new AgentSessionServer(port, slug, keyPath, _log);
                server.Start();
            }
            catch (Exception ex)
            {
                _log($"通道「{channel.DisplayName}」监听 {port} 失败：{ex.GetType().Name}: {ex.Message}");
                return null;
            }

            var bridgeDir = RdpChannelPaths.AgentBridgeDir(slug);
            var gateway = new AgentSessionGateway(
                server,
                $"127.0.0.1:{port}",
                port,
                // 统计与截图由主控落盘（决策 10）：代理只管发，落哪儿是主控的事。
                stats => AgentArtifactSink.SaveStats(bridgeDir, stats, _log),
                shot => AgentArtifactSink.SaveShot(bridgeDir, shot, _log));
            _gateways[slug] = gateway;
            return gateway;
        }
    }

    /// <summary>
    /// 保存 RDP 密码成功后立即刷新 agent.key（协议 3.3.2）。服务端每次握手都重读 key，
    /// 所以写盘成功后代理下次重连自动用新密码，无需重启主控或重新部署。
    /// </summary>
    public bool RefreshKey(RdpChannel channel, string password)
    {
        if (channel is null || string.IsNullOrEmpty(password)) return false;

        var slug = RdpChannelPaths.Slug(channel.User);
        var keyPath = Path.Combine(RdpChannelPaths.AgentBridgeDir(slug), "agent.key");
        var derived = AgentKeyStore.DeriveKey(password, slug);
        if (string.Equals(AgentKeyStore.ReadKey(keyPath), derived, StringComparison.Ordinal))
        {
            return true;
        }

        if (!AgentKeyStore.WriteKey(keyPath, password, slug, channel.User, out var error))
        {
            _log($"通道「{channel.DisplayName}」更新代理密钥失败：{error}");
            return false;
        }

        _log($"通道「{channel.DisplayName}」的代理密钥已随密码更新，代理下次重连生效。");
        return true;
    }

    /// <summary>该通道当前是否在线（没建过监听就是离线）。</summary>
    public bool IsOnline(RdpChannel channel)
    {
        var slug = RdpChannelPaths.Slug(channel?.User);
        return _gateways.TryGetValue(slug, out var gateway) && gateway.IsOnline;
    }

    private static void Close(AgentSessionGateway gateway)
    {
        try { gateway.Dispose(); } catch { /* 忽略 */ }
        try { gateway.Server.Dispose(); } catch { /* 忽略 */ }
    }

    public void Dispose()
    {
        foreach (var gateway in _gateways.Values)
        {
            Close(gateway);
        }
        _gateways.Clear();
    }
}
