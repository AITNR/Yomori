using System.Diagnostics;
using Yomori.Host;
using Yomori.Transport;
using Yomori.WebCapture;

// Synthetic windows only. No production selector creation, user32 calls or desktop access.
internal sealed class Fixture : ITargetInputPort, IDisposable
{
    internal readonly TestClock Clock = new();
    internal readonly CancellationTokenSource SelectionLost = new(), StreamLost = new();
    internal readonly Guid Agent = Guid.NewGuid(), Observation = Guid.NewGuid();
    internal readonly SelectedObservationWindow Window;
    internal readonly TargetWindowSelection Selection;
    internal readonly FrameOpen Open;
    internal readonly TargetInputFrames Frames;
    internal readonly TargetInputExecutor Executor;
    internal readonly TargetInputGrant Grant;
    internal readonly List<InputHostSignal> Delivered = [];
    internal readonly InputHostSurface Original = new(7, 144, -1280, -100, 960, 640, -1272, -69, 944, 601);
    internal InputHostSurface Surface;
    internal InputHostFrame Frame;
    internal bool Focused = true, OriginalLive = true, Unlocked = true, PickerCurrent = true;
    internal Func<InputHostSignal, bool>? OnSignal;
    internal Func<InputHostSignal, bool>? HitTest;
    internal int Lost;
    private ulong _sequence;

    internal Fixture(int mode = 1, bool shift = false)
    {
        int pid = Environment.ProcessId;
        var d = new ObservationDisplay(Guid.NewGuid(), Guid.NewGuid(), "A", "version", Guid.NewGuid(), Guid.NewGuid(),
            3, 1920, 1080, pid + 4, Agent.ToString("N"), 5);
        var w = Window = new(d, 1, Guid.NewGuid(), Guid.NewGuid(), 300, pid + 3, 456, "Synthetic", 960, 640,
            true, SelectionLost.Token, pid + 2);
        var generation = Guid.NewGuid();
        var offer = new SelectionOffer(new(d.Workspace, d.Channel, d.SessionId, pid, w.SelectorPid, LocalPipe.Build),
            d.Epoch, d.GraphicsInstance, generation);
        var choice = new SelectionConfirmation(offer, w.SelectionGeneration, new(w.WindowGeneration, w.Hwnd, w.ProcessId,
            w.ProcessCreatedUtcTicks, w.Title, Original.Left, Original.Top, w.Width, w.Height, 11, "SyntheticWindow"));
        var target = new DedicatedWindowCaptureRequest(d.Workspace, d.Epoch, d.GraphicsInstance, d.Channel, w.Title,
            w.Hwnd, w.ProcessId, d.SessionId, w.ProcessCreatedUtcTicks, generation, w.Width, w.Height, true, SelectionLost.Token);
        Selection = new(target, _ => new(PickerCurrent), choice);
        Open = new(FrameOpen.Protocol, LocalPipe.Build, pid, pid + 1, new(d.Workspace, d.Epoch, d.Channel, w.Project(generation)),
            new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(25)));
        Frames = new(Open.Binding);
        Surface = Original;
        Grant = new(Guid.NewGuid(), Guid.NewGuid(), Agent, new(mode, mode == 1 ? 65 : 0, shift));
        Frame = Publish();
        Executor = new(this, Surface, Frames, Agent, Clock, StreamLost.Token, () => Interlocked.Increment(ref Lost));
    }

    internal InputHostFrame Publish(int advance = 0)
    {
        Clock.Advance(advance);
        long now = Clock.GetTimestamp();
        Frames.Published(new(Open.Binding.Window.TargetGeneration, ++_sequence, now, Stopwatch.Frequency,
            Surface.Width, Surface.Height, true, 10));
        return Frame = new(Observation, (long)_sequence, now, now);
    }

    internal WebInputVerification Verification(WebInputEvidence e)
    {
        var w = Window;
        var d = w.Display;
        return new(e, new(Grant.Proof, d.ProfileVersion, "LOCAL", "TEST", d.SessionId, Agent, w.ProcessId,
            w.ProcessCreatedUtcTicks, w.Hwnd, d.ViewerPid, 42, d.GraphicsInstance, Guid.NewGuid(), d.Binding, Original),
            Grant.Operation, Grant.Intent);
    }

    public InputHostSurface? Inspect(bool cleanup) => OriginalLive && !SelectionLost.IsCancellationRequested &&
        (cleanup || Focused && Unlocked) ? Surface : null;
    public bool Deliver(InputHostSurface original, InputHostIntent intent, InputHostSignal signal, Func<bool> begin)
    {
        if (original != Original || !OriginalLive) throw new InvalidOperationException("misdelivery");
        if (HitTest?.Invoke(signal) == false || !begin()) return false;
        Delivered.Add(signal);
        return OnSignal?.Invoke(signal) ?? true;
    }

    internal TargetInputCall Call(int kind, long sequence = 1, int x = 0, int y = 0) => new(Guid.NewGuid(),
        kind >= 4 ? "release" : "submit", Grant, new(sequence, kind, x, y), kind >= 4 ? null : Frame);
    internal TargetInputCall Pulse => new(Guid.NewGuid(), "pulse", Grant, null, Frame);
    internal TargetInputCall Verify => new(Guid.NewGuid(), "verify", Grant, null, null);
    internal bool Send(int kind, long sequence = 1, int x = 0, int y = 0) => Executor.Execute(Call(kind, sequence, x, y));
    internal bool Order(params int[] signals) => Delivered.Select(s => s.Kind).SequenceEqual(signals);
    public void Dispose()
    {
        Executor.Dispose();
        SelectionLost.Dispose();
        StreamLost.Dispose();
    }
}
