using System;
using System.Collections.Generic;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>主控在 UI 线程登记执行组，按会话实例结算，同一实例只能结算一次。</summary>
internal sealed class RunBatch
{
    private readonly HashSet<RdpChannelSession> _pending = new();
    private readonly List<RunPartResult> _results = new();
    private bool _finalized;

    internal string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    internal int PendingCount => _pending.Count;
    internal IReadOnlyList<RunPartResult> Results => _results;

    internal bool Register(RdpChannelSession session) => !_finalized && !session.CompletionReported && _pending.Add(session);
    internal bool IsPending(RdpChannelSession session) => _pending.Contains(session);

    internal bool TryComplete(RdpChannelSession session, RunPartResult result)
    {
        if (!_pending.Remove(session)) return false;
        _results.Add(result);
        session.MarkCompletionReported();
        return true;
    }

    internal bool TryFinalize()
    {
        if (_pending.Count != 0 || _results.Count == 0 || _finalized) return false;
        _finalized = true;
        return true;
    }
}
