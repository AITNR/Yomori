using System.Diagnostics;
using System.Globalization;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private static readonly Version DesktopSnapshotAgentVersion = new(3, 2, 11);

    private async Task<McpReplyFrame> CaptureDesktopSnapshotAsync(string channelId, AgentSessionServer server, int[]? crop, int maxWidth, bool excludeCursor = false)
    {
        if (!Version.TryParse(server.AgentVersion, out var version) || version < DesktopSnapshotAgentVersion)
            throw new InvalidOperationException("MCP_DESKTOP_SNAPSHOT_AGENT_UPGRADE_REQUIRED");
        CancellationToken lifetime;
        lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? throw new InvalidOperationException("MCP 已关闭");

        // One short-lived, read-only snapshot counts toward the same system-wide
        // cap as GPU streams. CaptureGpuAsync also serializes operations per agent.
        if (!await _frameLimit.WaitAsync(TimeSpan.FromSeconds(2), lifetime).ConfigureAwait(false))
            throw new InvalidOperationException("显存订阅数量已达上限");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var token = deadline.Token;
            var generation = server.CurrentGeneration ?? throw new InvalidOperationException("MCP_DESKTOP_SESSION_CHANGED");
            var epoch = server.CaptureEpoch(generation) ?? throw new InvalidOperationException("MCP_DESKTOP_SESSION_CHANGED");
            using var host = Process.GetCurrentProcess();
            var (initial, _) = await ResolveExactChannelAsync(channelId).ConfigureAwait(false);
            var user = initial?.User;
            var session = server.CurrentWindowsSession(generation);
            if (initial == null || session == null || session == host.SessionId)
                throw new InvalidOperationException("MCP_DESKTOP_SESSION_CHANGED");

            async Task VerifyAsync()
            {
                token.ThrowIfCancellationRequested();
                var (current, active) = await ResolveExactChannelAsync(channelId).ConfigureAwait(false);
                if (current == null || active != server || current.User != user || !RdpTargets.IsLocal(current.Host) ||
                    !await WindowConnectedAsync(channelId, server).ConfigureAwait(false) ||
                    server.CaptureEpoch(generation) != epoch || server.CurrentWindowsSession(generation) != session ||
                    RdpSessionService.FindSession(user) is not { IsActive: true } live || live.Id != (uint)session.Value)
                    throw new InvalidOperationException("MCP_DESKTOP_SESSION_CHANGED");
                token.ThrowIfCancellationRequested();
            }

            await VerifyAsync().ConfigureAwait(false);
            long adapter = 0;
            var (info, _, _) = await server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_desktop_snapshot_info" },
                generation, token, epoch, validateReply: reply => adapter = FrameReplyValidation.CheckDesktopSnapshotProbe(reply)).ConfigureAwait(false);
            await VerifyAsync().ConfigureAwait(false);
            using var slot = new DirectFrameSlot(adapter, info.Width, info.Height, initial.User, "png", crop, channelId);
            var (frame, _, _) = await server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_desktop_snapshot_png",
                Text = slot.Target, Key = adapter.ToString(CultureInfo.InvariantCulture), Width = info.Width, Height = info.Height,
                ExcludeCursor = excludeCursor },
                generation, token, epoch, validateReply: reply =>
                {
                    FrameReplyValidation.CheckCapture(reply, info.Width, info.Height, 0, null, allowMissingBinding: false);
                    CheckAge(reply);
                }).ConfigureAwait(false);
            await VerifyAsync().ConfigureAwait(false);
            frame.Data = slot.Deliver(frame.FrameSeq, maxWidth);
            (frame.Width, frame.Height) = slot.Layout.Scaled(maxWidth);
            await VerifyAsync().ConfigureAwait(false);
            CheckAge(frame);
            return frame;
        }
        finally { _frameLimit.Release(); }
    }
}
