using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal sealed record ConnectedSurfaceTarget(string Host, string User, object Connection, long ConnectStartedAt);

    private readonly ConcurrentDictionary<string, ConnectedSurfaceTarget> _mstscaxTargets =
        new(StringComparer.OrdinalIgnoreCase);

    private bool _surfaceLogoffInProgress;

    internal nint GetMultiViewMstscWindow(string channelId, bool reportUnavailable = false)
    {
        if (_channelMstsc.TryGetValue(channelId, out var entry))
            return MstscWindowPreview.FindWindow(entry.Client, channelId, reportUnavailable);
        if (reportUnavailable) FailureLog.Write("mstsc-window.channel-not-registered", correlation: channelId, level: FailureLog.Level.Warning);
        return 0;
    }

    internal ConnectedSurfaceTarget? GetConnectedSurfaceTarget(string channelId)
    {
        if (UsesMstscaxMode)
        {
            var surface = GetMstscaxSurface(channelId);
            return surface?.State == MstscaxSurfaceState.Connected &&
                _mstscaxTargets.TryGetValue(channelId, out var target) && ReferenceEquals(surface, target.Connection)
                ? target : null;
        }

        if (IsEmbeddedMode)
        {
            return _embeds.TryGetValue(channelId, out var entry) && entry.Client is { State: RdpClientState.Connected } client
                ? new(entry.LastHost, entry.User, client, entry.ConnectStartedAt) : null;
        }

        return _channelMstsc.TryGetValue(channelId, out var external) && MstscWindowPreview.FindWindow(external.Client, channelId) != 0
            ? new(external.Host, external.User, external.Client, external.ConnectStartedAt) : null;
    }

    internal async Task LogoffConnectedSurfacesAsync(IReadOnlyList<(string Id, ConnectedSurfaceTarget Target)> targets)
    {
        if (_surfaceLogoffInProgress) return;
        _surfaceLogoffInProgress = true;
        var selectedAt = DateTime.UtcNow.ToFileTimeUtc();
        try
        {
            // 先标记本批所有内嵌客户端，避免同一 Windows 会话的其它画面在注销时自动重连。
            var embeddedTargets = targets.Select(x =>
            {
                var connection = _embeds.TryGetValue(x.Id, out var embedded) && ReferenceEquals(embedded.Client, x.Target.Connection)
                    ? embedded : null;
                return (x.Id, x.Target, Connection: connection, WasUserDisconnect: connection?.UserDisconnect ?? false);
            }).ToArray();
            foreach (var (_, _, connection, _) in embeddedTargets)
            {
                if (connection is not null) connection.UserDisconnect = true;
            }

            foreach (var (id, target, connection, wasUserDisconnect) in embeddedTargets)
            {
                var success = false;
                try
                {
                    if (GetConnectedSurfaceTarget(id) != target)
                    {
                        FailureLog.Write("rdp-session.logoff-surface-changed", correlation: id, level: FailureLog.Level.Warning);
                        AppendLog($"[通道：{ChannelDisplayName(id)}] 连接已变更，请重新选择要注销的会话。");
                        continue;
                    }
                    string message;
                    (success, message) = await Task.Run(() =>
                        RdpSessionService.LogoffConnectedAccount(target.Host, target.User, target.ConnectStartedAt, selectedAt, id));
                    AppendLog($"[通道：{ChannelDisplayName(id)}] {message}");
                    if (!success) continue;

                    if (connection is not null && ReferenceEquals(connection.Client, target.Connection))
                        DisposeSurface(id, "会话已注销");
                    else if (target.Connection is IMstscaxSurface surface && ReferenceEquals(GetMstscaxSurface(id), surface))
                        CloseMstscaxChannel(id);
                    else if (target.Connection is MstscClientIdentity identity &&
                        _channelMstsc.TryGetValue(id, out var external) && external.Client == identity)
                        _channelMstsc.Remove(id);
                    if (RdpTargets.IsLocal(target.Host)) await CodexSessions.RecheckAfterLogoffAsync();
                }
                catch (Exception ex)
                {
                    FailureLog.Write("rdp-session.logoff-surface", ex, id);
                    AppendLog($"[通道：{ChannelDisplayName(id)}] 注销操作失败：{ex.Message}");
                }
                finally
                {
                    if (!success && connection is not null && ReferenceEquals(connection.Client, target.Connection))
                        connection.UserDisconnect = wasUserDisconnect;
                }
            }
        }
        finally
        {
            _surfaceLogoffInProgress = false;
            RequestSurfaceRefresh();
        }
    }
}
