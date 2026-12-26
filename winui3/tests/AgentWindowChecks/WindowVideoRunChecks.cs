using System.Diagnostics;

namespace Yomori.Services;

// Exercise #51 directly: no subscription image reader or model is involved.
internal static class WindowVideoRunChecks
{
    internal static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Window video contract failed");
    }

    internal static async Task Run(AgentSessionServer server, FakeAgent peer, string generation, CancellationToken ct)
    {
        const string exe = "sample.exe";
        var reference = new string('w', 32);
        var binding = new string('z', 32);
        int epoch = server.CaptureEpoch(generation)!.Value;
        var source = new ReadOnlyFrameBuffer.Source("channel", generation, server.VideoEpoch(generation)!.Value, binding, 123, 800, 450);
        var video = new WindowVideoRun(server, source, exe, new DirectFrameSlot(), "sid", () => 30, () => false);
        var initial = video.NextAsync(ct);
        var start = peer.Expect("gpu_video_start_v1");
        Check(start.Key == binding && start.Text == "mock-0|mock-1" && start.WindowInput == null);
        var control = WindowVideoControlBlock.Current!;
        var releaseSlot = control.Post(Now(), ct);
        peer.Reply(start, true, "window_publisher_v1");
        Check(!(await initial).IsIdle && control.Held);
        video.Publish(() => Check(control.Held));
        await releaseSlot;
        Check(!control.Held && control.Releases == 1);
        var other = new WindowVideoRun(server, source, exe, new DirectFrameSlot(), "sid", () => 30, () => false);
        try { await other.NextAsync(ct); throw new Exception("Second publisher started"); }
        catch (WindowVideoRun.SourceBusyException) { await other.StopAsync(); }
        var closing = video.StopAsync();
        var stop = peer.Expect("gpu_video_stop");
        Check(stop.Text == "mock-0" && stop.Key == binding && !closing.IsCompleted);
        peer.Reply(stop, true, "stopped");
        await closing.WaitAsync(ct);
        await video.StopAsync();
        // The caller has already stopped waiting. A late successful probe must
        // release exactly its reservation on the same connection, not start video.
        int lateCalls = 0;
        var late = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_video_info", Button = "observe",
            Text = reference, ProcessExe = exe, Key = "123" }, generation, ct, epoch,
            validateReply: _ => lateCalls++, drainObservation: true);
        var timedOut = peer.Expect("gpu_video_info");
        try { await late; throw new Exception("Missing video timeout"); }
        catch (AgentSessionServer.CaptureUnconfirmedException) { }
        peer.Reply(timedOut, true, "123", binding: binding);
        var lateRelease = peer.Expect("gpu_video_release");
        Check(lateRelease.Key == binding && lateCalls == 0);
        peer.Reply(lateRelease, true, "released");
        peer.ConfirmReady();
        Console.WriteLine("PASS Window video: timed-out probe is release-only");
        Console.WriteLine("PASS Window video: keyed slot release, publisher contention, single stop");
    }

    private static long Now() => (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
}

internal sealed class DirectFrameSlot
{
    private bool _borrowed;
    internal sealed class BufferedPair(DirectFrameSlot owner, string sid) : IDisposable
    {
        internal string Resource(int index) => "mock-" + index;
        internal void Consume(int index, Action publish)
        {
            WindowVideoRunChecks.Check(!owner._borrowed && sid == "sid");
            owner._borrowed = true;
            try { publish(); } finally { owner._borrowed = false; }
        }
        public void Dispose() { }
    }
}
internal sealed class WindowVideoControlBlock : IDisposable
{
    internal static WindowVideoControlBlock? Current;
    internal readonly ReadOnlyFrameBuffer.Source Source;
    private readonly AutoResetEvent _signal = new(false);
    private TaskCompletionSource? _ready;
    private long _ticks;
    internal bool Held;
    internal int Releases;
    internal WindowVideoControlBlock(string name, string sid, ReadOnlyFrameBuffer.Source source, int fps)
    {
        WindowVideoRunChecks.Check(name == "mock-0" && sid == "sid" && fps == 30);
        Source = source;
        Current = this;
    }
    internal Task Post(long ticks, CancellationToken ct)
    {
        lock (this)
        {
            WindowVideoRunChecks.Check(_ready == null);
            _ticks = ticks;
            _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _signal.Set();
            return _ready.Task.WaitAsync(ct);
        }
    }
    internal long Published { get { lock (this) return Releases + (_ready == null ? 0 : 1); } }
    internal long Busy => 0;
    internal long Consumed => Published;
    internal WaitHandle Signal => _signal;
    internal void Check(int fps) => WindowVideoRunChecks.Check(fps == 30);
    internal (int Index, long Ticks, long Utc)? TakeLatest(Action<int> discard)
    {
        lock (this)
        {
            if (_ready == null) return null;
            Held = true;
            return (Releases % 2, _ticks, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
    }
    internal void Release(int index)
    {
        lock (this)
        {
            WindowVideoRunChecks.Check(Held && index == Releases % 2);
            Held = false;
            Releases++;
            _ready!.SetResult();
            _ready = null;
        }
    }
    internal void Stop() { }
    public void Dispose() => _signal.Dispose();
}
