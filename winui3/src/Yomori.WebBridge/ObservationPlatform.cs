using System.Net;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebCapture;
using Yomori.WebMedia;

namespace Yomori.WebBridge;

// Factories create inert objects. Only the approved session may open a target-session source.
// A HWND in a different Windows session must never be reopened on the controller desktop.
internal sealed record ObservationComponents(
    Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureFrameSource> Frames,
    Func<Guid, IPAddress, IPAddress, IWebMediaSender> Media)
{
    // This provider must authenticate the target-session capture host, including its choice of
    // window and encoder. Only encoded frames cross that boundary. No texture handles or pointers.
    internal static ObservationComponents? ForTargetSession(
        Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureFrameSource>? frames) =>
        frames == null || !WebMediaSender.IsAvailable ? null :
            new(frames, (id, local, peer) => new WebMediaSender(id, local, peer));
}

internal sealed class ObservationPlatform(LanEndpointOptions endpoint, IObservationHost host,
    ObservationComponents components, LanObservationApproval approval) : IWebObservationPlatform, IWebObservationApproval
{
    private readonly object _gate = new();
    private HostObservationWindow? _original;
    private Guid _review;

    // The negotiated Constrained Baseline level 3.1 permits 3600 macroblocks per picture,
    // with at most floor(sqrt(8 * 3600)) blocks on either axis. Never downscale the target.
    private static bool FitsLevel31(int width, int height)
    {
        int columns = (width + 15) / 16, rows = (height + 15) / 16;
        return columns <= 169 && rows <= 169 && columns * rows <= 3600;
    }

    private static DedicatedWindowCaptureRequest Capture(HostObservationWindow w) =>
        new(w.Workspace, w.Epoch, w.GraphicsInstance, w.Channel, w.Title, w.Hwnd, w.ProcessId, w.SessionId,
            w.ProcessCreatedUtcTicks, w.TargetGeneration, w.Width, w.Height, w.DedicatedWindow, w.Invalidated);

    public WebObservationWindow? Inspect(string channel)
    {
        if (!ObservationWire.Channel(channel)) return null;
        lock (_gate)
        {
            if (_review == Guid.Empty && _original?.Invalidated.IsCancellationRequested == true) _original = null;
            if (_original != null && _original.Channel != channel) return null;
            // Recheck the entire identity even though the desktop only sees a safe projection.
            // A same-title replacement must never inherit an outstanding approval.
            var current = host.Inspect(channel);
            if (current == null || (_original != null && current != _original)) return null;
            if (current.Workspace != endpoint.Workspace || current.Epoch != endpoint.Epoch || current.Channel != channel ||
                current.SessionId <= 0 || current.ProcessCreatedUtcTicks > DateTime.MaxValue.Ticks || !Capture(current).IsValid ||
                !FitsLevel31(current.Width, current.Height))
            {
                if (_original == null) host.Release(current.TargetGeneration);
                return null;
            }
            _original = current;
            return new(current.Workspace, current.Epoch, channel, current.TargetGeneration, current.Title,
                current.Width, current.Height, current.DedicatedWindow, current.Invalidated);
        }
    }

    // Called outside the input gate. Do not open a new watch or resolve a replacement window.
    internal HostObservationWindow? Original(WebObservationFrame frame)
    {
        lock (_gate)
            return _review == frame.ObservationId && _original is { } window &&
                window.TargetGeneration == frame.Target.TargetGeneration && window.Channel == frame.Target.Channel &&
                window.Workspace == frame.Target.Workspace && window.Epoch == frame.Target.Epoch &&
                !window.Invalidated.IsCancellationRequested ? window : null;
    }

    public Task<bool> ApproveAsync(WebObservationPrompt prompt, CancellationToken stopped)
    {
        lock (_gate)
        {
            if (_review != Guid.Empty || _original is not { } current || current.TargetGeneration != prompt.TargetGeneration ||
                current.Channel != prompt.Channel || current.Title != prompt.WindowTitle || current.Invalidated.IsCancellationRequested)
                return Task.FromResult(false);
            _review = prompt.ObservationId;
        }
        return approval.ApproveAsync(prompt, stopped);
    }

    // Only the session which claimed the lease calls Complete, including on denial or a late open.
    // Release the Host watch after the sender and capture source, before another channel can bind.
    public void Complete(Guid observationId, bool released)
    {
        try
        {
            lock (_gate)
            {
                if (_review != Guid.Empty && _review != observationId) throw new InvalidOperationException();
                if (_original != null) host.Release(_original.TargetGeneration);
                _original = null;
                _review = Guid.Empty;
            }
        }
        catch { approval.Complete(observationId, false); throw; }
        approval.Complete(observationId, released);
    }

    public IWebObservationSource CreateSource(WebObservationWindow window, TimeProvider clock)
    {
        lock (_gate)
        {
            if (_review == Guid.Empty || Inspect(window.Channel) != window || _original == null)
                throw new InvalidOperationException();
            var target = Capture(_original);
            var captureClock = new WebCaptureClock(clock);
            return new ObservationCaptureSource(target, captureClock, components.Frames(target, captureClock));
        }
    }

    public IWebObservationSender CreateSender(Guid observationId, IPAddress local, IPAddress peer)
    {
        lock (_gate)
        {
            if (observationId == Guid.Empty || observationId != _review || _original == null ||
                _original.Invalidated.IsCancellationRequested || local.ToString() != endpoint.Address ||
                !LanEndpoint.Allows(local, endpoint.PrefixLength, local, peer)) throw new InvalidOperationException();
            return new ObservationMediaSender(components.Media(observationId, local, peer));
        }
    }
}
