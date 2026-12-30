using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml.Media;

namespace Yomori.Services;

/// <summary>
/// Static, native-mstscax preview only. A frame may survive page navigation, not
/// a replacement of its connected account/instance/window, nor an older async capture.
/// </summary>
internal sealed class SurfaceFreezeCache
{
    internal sealed record Identity(IMstscaxSurface Surface, long ConnectionInstance, IntPtr ControlHwnd);
    internal sealed record Capture(string ChannelId, Identity Source, long Sequence);
    internal sealed record Frame(Capture Captured, ImageSource Sharp, ImageSource Blurred);

    private readonly object _gate = new();
    private readonly Dictionary<string, Frame> _frames = new(StringComparer.OrdinalIgnoreCase);
    private long _sequence;

    internal Capture? Begin(string channelId, Func<string, Identity?> current)
    {
        lock (_gate)
        {
            var identity = current(channelId);
            PruneLocked(channelId, identity);
            return identity is null ? null : new Capture(channelId, identity, ++_sequence);
        }
    }

    internal bool Publish(Capture capture, ImageSource sharp, ImageSource blurred, Func<string, Identity?> current)
    {
        lock (_gate)
        {
            var identity = current(capture.ChannelId);
            PruneLocked(capture.ChannelId, identity);
            if (!SameSource(identity, capture.Source)) return false;
            if (_frames.TryGetValue(capture.ChannelId, out var previous) &&
                previous.Captured.Sequence >= capture.Sequence) return false;
            _frames[capture.ChannelId] = new Frame(capture, sharp, blurred);
            return true;
        }
    }

    internal bool TryRead(string channelId, Func<string, Identity?> current, out Frame frame)
    {
        lock (_gate)
        {
            PruneLocked(channelId, current(channelId));
            return _frames.TryGetValue(channelId, out frame!);
        }
    }

    internal void Forget(string channelId)
    {
        lock (_gate) _frames.Remove(channelId);
    }

    internal void Prune(string channelId, Func<string, Identity?> current)
    {
        lock (_gate) PruneLocked(channelId, current(channelId));
    }

    internal static bool SameSource(Identity? left, Identity? right)
    {
        return left is not null && right is not null && ReferenceEquals(left.Surface, right.Surface) &&
            left.ConnectionInstance == right.ConnectionInstance && left.ControlHwnd == right.ControlHwnd;
    }

    private void PruneLocked(string channelId, Identity? current)
    {
        if (_frames.TryGetValue(channelId, out var previous) && !SameSource(previous.Captured.Source, current))
            _frames.Remove(channelId);
    }
}
