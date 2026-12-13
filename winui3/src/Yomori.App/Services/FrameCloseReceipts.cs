using System;
using System.Collections.Generic;

namespace Yomori.Services;

// A failed acquire can dispose the stream before the client's finally calls close.
// Keep only IDs, never references to slots, leases or connections.
internal sealed class FrameCloseReceipts
{
    internal const int Capacity = 64;
    private readonly Queue<string> _recent = new(Capacity);

    internal void DisposeAndRemember(string id, Action dispose)
    {
        dispose();
        lock (_recent)
        {
            if (_recent.Count == Capacity) _recent.Dequeue();
            _recent.Enqueue(id);
        }
    }

    internal bool Confirms(string? action, string id)
    {
        if (action != "close" || id.Length != 32) return false;
        lock (_recent) return _recent.Contains(id);
    }
}
