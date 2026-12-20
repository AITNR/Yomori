using System;
using System.Collections.Generic;
using System.Linq;

namespace Yomori.Services;

/// <summary>
/// 跨任务、跨脚本共享安装槽的进程内协调器。槽号按目标账户、插件和脚本安装目录分桶；
/// 远端作用域必须带目标代理连接代次，避免相同 SID 的不同主机错误共享；
/// 每个宿主只在账号租约存续期间发布自己计算出的槽号，查询时原子合并分桶内全部占用，
/// 释放租约或宿主退出时立即回收，避免已取消任务继续占槽。
/// </summary>
internal sealed class MasSharedSlots : IDisposable
{
    private static readonly object RegistryGate = new();
    private static readonly Dictionary<string, Bucket> Buckets = new(StringComparer.Ordinal);

    private sealed class Bucket
    {
        internal readonly Dictionary<MasSharedSlots, Dictionary<string, HashSet<int>>> Owners = new();
    }

    private readonly object _gate = new();
    private readonly Bucket _bucket;
    private readonly Dictionary<string, HashSet<int>> _claims = new(StringComparer.Ordinal);
    private bool _disposed;

    internal MasSharedSlots(string scope, string sid, string packageName, string folder)
    {
        if (string.IsNullOrWhiteSpace(scope) || string.IsNullOrWhiteSpace(sid) ||
            string.IsNullOrWhiteSpace(packageName) || string.IsNullOrWhiteSpace(folder))
            throw new ArgumentException("MAS 共享槽作用域无效");
        Key = string.Join('\n', scope.Trim(), sid.Trim(), packageName.Trim(),
            folder.Trim().ToUpperInvariant());
        lock (RegistryGate)
        {
            if (!Buckets.TryGetValue(Key, out var bucket))
            {
                bucket = new Bucket();
                Buckets.Add(Key, bucket);
            }
            _bucket = bucket;
            _bucket.Owners.Add(this, _claims);
        }
    }

    internal string Key { get; }

    /// <summary>更新本宿主为指定账号发布的一组槽号，并返回同桶全部宿主占用槽号的有序并集。</summary>
    internal int[] PublishAndMerge(IReadOnlyCollection<string> uids, IReadOnlyCollection<int> localSlots)
    {
        if (uids.Count == 0 && localSlots.Count > 0)
            throw new ArgumentException("MAS 共享槽缺少归属账号");
        lock (RegistryGate)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (uids.Count == 0)
                {
                    // 没有账号归属的查询只读取现有占用，不把无主槽写入本宿主。
                }
                else
                {
                    var published = localSlots.Count == 0 ? null : new HashSet<int>(localSlots);
                    foreach (var uid in uids)
                    {
                        if (published is null) _claims.Remove(uid);
                        else _claims[uid] = new HashSet<int>(published);
                    }
                }
                var merged = new SortedSet<int>();
                foreach (var owner in _bucket.Owners.Values)
                {
                    foreach (var slots in owner.Values)
                        merged.UnionWith(slots);
                }
                return merged.ToArray();
            }
        }
    }

    internal void ReleaseUser(string uid)
    {
        if (string.IsNullOrEmpty(uid)) return;
        lock (RegistryGate)
        {
            lock (_gate)
            {
                if (!_disposed) _claims.Remove(uid);
            }
        }
    }

    public void Dispose()
    {
        lock (RegistryGate)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _claims.Clear();
            }
            _bucket.Owners.Remove(this);
            if (_bucket.Owners.Count == 0) Buckets.Remove(Key);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(MasSharedSlots));
    }
}
