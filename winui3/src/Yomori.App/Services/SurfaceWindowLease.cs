using System;
using System.Collections.Generic;
using System.Linq;

namespace Yomori.Services;

/// <summary>
/// 弹出窗口占用的唯一拥有者。租约按通道、连接实例和窗口目标核对，
/// 旧连接或旧窗口关闭时不能释放当前连接的窗口，也不能清掉新连接的占用状态。
/// </summary>
internal sealed class SurfaceWindowLease
{
    internal static SurfaceWindowLease Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Dictionary<(string ChannelId, long ConnectionInstance, string WindowTarget), object> _owners = new();

    internal bool TryAcquire(string channelId, long connectionInstance, out object owner)
        => TryAcquire(channelId, connectionInstance, "channel", out owner);

    internal bool TryAcquire(string channelId, long connectionInstance, string windowTarget, out object owner)
    {
        owner = new object();
        if (string.IsNullOrWhiteSpace(channelId) || connectionInstance <= 0 ||
            string.IsNullOrWhiteSpace(windowTarget))
            return false;
        lock (_gate)
        {
            var key = (ChannelId: Normalize(channelId), ConnectionInstance: connectionInstance,
                WindowTarget: windowTarget.Trim());
            if (_owners.ContainsKey(key)) return false;
            if (_owners.Keys.Any(item =>
                    item.ConnectionInstance == key.ConnectionInstance &&
                    string.Equals(item.ChannelId, key.ChannelId, StringComparison.Ordinal)))
                return false;
            _owners.Add(key, owner);
            return true;
        }
    }

    internal bool HasOwner(string channelId, long connectionInstance)
    {
        if (string.IsNullOrWhiteSpace(channelId) || connectionInstance <= 0) return false;
        lock (_gate)
        {
            var channel = Normalize(channelId);
            return _owners.Keys.Any(item =>
                item.ConnectionInstance == connectionInstance &&
                string.Equals(item.ChannelId, channel, StringComparison.Ordinal));
        }
    }

    internal bool HasOwner(string channelId, long connectionInstance, string windowTarget)
    {
        if (string.IsNullOrWhiteSpace(channelId) || connectionInstance <= 0 ||
            string.IsNullOrWhiteSpace(windowTarget))
            return false;
        lock (_gate)
        {
            return _owners.ContainsKey((Normalize(channelId), connectionInstance, windowTarget.Trim()));
        }
    }

    internal bool Release(string channelId, long connectionInstance, object owner, out bool connectionStillOwned)
        => Release(channelId, connectionInstance, "channel", owner, out connectionStillOwned);

    internal bool Release(string channelId, long connectionInstance, string windowTarget, object owner,
        out bool connectionStillOwned)
    {
        connectionStillOwned = false;
        if (string.IsNullOrWhiteSpace(channelId) || connectionInstance <= 0 ||
            string.IsNullOrWhiteSpace(windowTarget))
            return false;
        lock (_gate)
        {
            var key = (ChannelId: Normalize(channelId), ConnectionInstance: connectionInstance,
                WindowTarget: windowTarget.Trim());
            connectionStillOwned = _owners.Keys.Any(item =>
                item.ConnectionInstance == key.ConnectionInstance &&
                string.Equals(item.ChannelId, key.ChannelId, StringComparison.Ordinal));
            if (!_owners.TryGetValue(key, out var current) || !ReferenceEquals(current, owner))
                return false;
            _owners.Remove(key);
            connectionStillOwned = _owners.Keys.Any(item =>
                item.ConnectionInstance == key.ConnectionInstance &&
                string.Equals(item.ChannelId, key.ChannelId, StringComparison.Ordinal));
            return true;
        }
    }

    private static string Normalize(string channelId) => channelId.Trim().ToUpperInvariant();
}
