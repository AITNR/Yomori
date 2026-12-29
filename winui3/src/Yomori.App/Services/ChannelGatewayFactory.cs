using System;
using System.IO;
using Yomori.Models;

namespace Yomori.Services;

internal sealed class GatewayCreation
{
    internal GatewayCreation(AgentSessionGateway? gateway, AgentSessionServer? server, bool started = false)
    {
        Gateway = gateway;
        Server = server;
        Started = started;
    }

    internal bool Started { get; }
    internal AgentSessionGateway? Gateway { get; }
    internal AgentSessionServer? Server { get; }
}

// One listener/gateway construction attempt. The registry owns the publication transaction,
// key ownership, failed-resource cleanup and close fence. This factory never publishes a
// listener or retries a failed start, and the key preparation callback runs under that transaction.
internal static class ChannelGatewayFactory
{
    internal delegate bool KeyPreparation(RdpChannel channel, string slug, string path, string password,
        out bool changed, out string error);

    internal static GatewayCreation CreateGateway(RdpChannel channel, string slug, int port,
        KeyPreparation EnsureKey, Action<string> logCallback, Action<string, string?, int> Log,
        Action<string, string?, int> NotifyTimelineArtifactsChanged)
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
                return new GatewayCreation(null, null);
            }

            stage = "agent-manager.prepare-key";
            var bridgeDir = RdpChannelPaths.AgentBridgeDir(slug);
            var keyPath = Path.Combine(bridgeDir, "agent.key");
            if (!EnsureKey(channel, slug, keyPath, password, out _, out var error))
            {
                FailureLog.Write("agent-manager.key-write-rejected", correlation: channel.Id, code: port);
                Log($"通道「{channel.DisplayName}」写入 agent.key 失败：{error}", channel.Id, port);
                return new GatewayCreation(null, null);
            }

            stage = "agent-manager.create-projector";
            var logProjector = new AgentLogProjector(
                view: null,
                baseDirectory: AppPaths.BaseDir,
                correlation: channel.Id);

            stage = "agent-manager.create-gateway";
            server = new AgentSessionServer(port, slug, keyPath, logCallback, channel.Id,
                        ExternalLogStore.RootDir, ExternalLogStore.SanitizeTag(channel.Id));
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
            return new GatewayCreation(gateway, server, started: true);
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, channel.Id, port);
            var detail = stage == "agent-manager.start-listener" ? ex.Message : $"{ex.GetType().Name}（0x{ex.HResult:X8}）";
            Log($"通道「{channel.DisplayName}」启动代理监听 {port} 失败：{detail}", channel.Id, port);
            return new GatewayCreation(gateway, server);
        }
    }
}
