using System;
using Vortice.Direct3D11;

namespace Yomori.Services;

internal interface IPreviewStallStateSink
{
    void SetPreviewStallState(RdpPreviewStallTap source, SurfaceStallState state);
}

internal enum PreviewStallRoute { Dirty, Software, Avc444, DirectGpu }

// A single best-effort observation request from an existing RdpView. Never a frame consumer.
internal sealed class RdpPreviewStallTap(string channelId)
{
    private object? _owner, _view;
    private PreviewStallRoute _route;
    private long _epoch;
    private long _ticket;
    private long _requestMs;
    private long _requestUptimeMs;
    private int? _paintFloor;
    private ulong? _directFloor;
    private int _directDrained;
    private PreviewStallSample? _ready;
    private PreviewStallTextureProbe? _gpu;
    private ID3D11DeviceContext? _context;
    private Func<bool>? _ownsDirectBuffer;
    private bool _committedGpu;
    internal int Revision { get; private set; }

    internal void Request(object owner, long now)
    {
        CancelCore();
        _owner = owner;
        _requestMs = now;
        _requestUptimeMs = Environment.TickCount64;
        if (++_ticket <= 0) _ticket = 1;
    }

    internal bool HasDemand => _owner is not null && _ready is null &&
        PreviewStallDetector.NowMs() - _requestMs < PreviewStallDetector.RequestTimeoutMs;

    internal long Ticket => HasDemand ? _ticket : 0;

    internal void Bind(object view, PreviewStallRoute route, long epoch)
    {
        if (ReferenceEquals(_view, view) && _route == route && _epoch == epoch) return;
        ReportState(Revision, SurfaceStallState.Unknown);
        _view = view;
        _route = route;
        _epoch = epoch;
        Revision++;
        _ready = null;
        DropGpu();
        _paintFloor = null;
        _directFloor = null;
        _directDrained = 0;
    }

    internal void Invalidate(object view)
    {
        if (!ReferenceEquals(_view, view)) return;
        ReportState(Revision, SurfaceStallState.Unknown);
        _view = null;
        Revision++;
        CancelCore();
    }

    internal long FreshPaintSource(int sequence, int presentedSequence, long arrivalUptime)
    {
        if (!HasDemand) return 0;
        if (_paintFloor is not { } floor)
        {
            _paintFloor = sequence;
            return 0;
        }
        // A cached first-frame repaint does not advance the end_paint stamp.
        var age = Environment.TickCount64 - arrivalUptime;
        if (!PreviewStallDetector.IsFreshPaint(sequence, floor, presentedSequence,
            arrivalUptime, _requestUptimeMs, age)) return 0;
        var source = PreviewStallDetector.NowMs() - age;
        return PreviewStallDetector.IsFresh(source, _requestMs, PreviewStallDetector.NowMs()) ? source : 0;
    }

    internal bool IsFreshDirect(ulong published)
    {
        if (!HasDemand) return false;
        if (_directFloor is not { } floor)
        {
            _directFloor = published;
            _directDrained = 0;
            return false;
        }
        if (published < floor)
        {
            _directFloor = published;
            _directDrained = 0;
            return false;
        }
        // Drain ready slots and any pre-request frames in the two-entry source pool.
        // A heartbeat or repaint is not a publication; require four actual presents too.
        return _context is null && PreviewStallDetector.IsFreshDirectSlot(floor, published, _directDrained);
    }

    internal void NoteDirectPresent()
    {
        if (HasDemand && _directDrained < 4) _directDrained++;
    }

    internal bool QueueGpu(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D texture,
        long sourceMs, Func<bool>? ownsDirectBuffer = null)
    {
        if (!HasDemand || _context is not null || sourceMs == 0) return false;
        var probe = _gpu ??= new(channelId);
        probe.Request(this, Revision, _requestMs);
        if (!probe.QueueTexture(device, context, texture, sourceMs, Revision)) return false;
        _context = context;
        _ownsDirectBuffer = ownsDirectBuffer;
        return true;
    }

    internal void CommitGpu() => _committedGpu = true;

    internal void DropGpu()
    {
        _gpu?.Cancel(this);
        _context = null;
        _ownsDirectBuffer = null;
        _committedGpu = false;
    }

    internal void CollectGpu(object view)
    {
        if (!ReferenceEquals(view, _view) || !_committedGpu || _context is not { } context) return;
        if (!HasDemand || context.NativePointer == IntPtr.Zero || _ownsDirectBuffer?.Invoke() == false)
        {
            DropGpu();
            return;
        }
        if (_gpu?.TryTake(this, context, Revision, PreviewStallDetector.NowMs()) is { } sample)
        {
            _ready = sample;
            DropGpu();
        }
    }

    internal long NativeRequestAfter => HasDemand ? _requestUptimeMs : 0;

    internal void DeliverNative(long ticket, long uptime, int width, int height, byte[] luma)
    {
        var age = Environment.TickCount64 - uptime;
        if (uptime <= _requestUptimeMs || age < 0 || age > PreviewStallDetector.MaxSourceLagMs) return;
        DeliverCpu(ticket, new(Revision, width, height, PreviewStallDetector.NowMs() - age, luma));
    }

    internal void DeliverCpu(long ticket, PreviewStallSample sample)
    {
        if (!HasDemand || ticket != _ticket || sample.Revision != Revision ||
            !PreviewStallDetector.IsFresh(sample.SourceMs, _requestMs, PreviewStallDetector.NowMs())) return;
        _ready = sample;
    }

    internal PreviewStallSample? Take(object owner, long now)
    {
        if (!ReferenceEquals(owner, _owner) || _ready is not { } sample) return null;
        var valid = sample.Revision == Revision && PreviewStallDetector.IsFresh(sample.SourceMs, _requestMs, now);
        CancelCore();
        return valid ? sample : null;
    }

    internal void ReportState(int revision, SurfaceStallState state)
    {
        if (revision == Revision && _view is IPreviewStallStateSink sink)
            sink.SetPreviewStallState(this, state);
    }

    internal void Cancel(object owner)
    {
        if (ReferenceEquals(owner, _owner)) CancelCore();
    }

    private void CancelCore()
    {
        DropGpu();
        _owner = null;
        _ready = null;
        _paintFloor = null;
        _directFloor = null;
        _directDrained = 0;
    }
}
