using System.Diagnostics;

namespace Yomori.Services;

// Link the production reader, publication lifecycle, guard and TCP server. Only the
// renderer, Windows account lookup, GPU/control mapping and image payload are fake.
internal static class SubscriptionVideoChecks
{
    internal static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Subscription frame contract failed");
    }

    internal static async Task Run(AgentSessionServer server, FakeAgent peer, string generation, CancellationToken ct)
    {
        var target = new CodexTarget(server, generation, server.CaptureEpoch(generation)!.Value);
        var window = new CodexWindow(target, "sample.exe", new string('w', 32));
        var binding = new string('z', 32);
        using var grant = CodexObservationGuard.TryObserve(new("channel", "user", 73, server))!;
        var opening = SubscriptionVideo.OpenAsync(window, 30, grant, ct);
        var probe = peer.Expect("gpu_video_info");
        Check(probe.Button == "observe" && probe.Text == window.Reference && probe.ProcessExe == window.Exe);
        peer.Reply(probe, new McpReplyFrame { Ok = true, Data = "123", WindowBinding = binding,
            Width = 800, Height = 450, SourceWidth = 800, SourceHeight = 450 });
        var video = await opening;
        Check(!video.Invalid && WindowGpuCapture.Limit.CurrentCount == 7);
        var preview = video.ReadAsync(ct);
        var start = peer.Expect("gpu_video_start_v1");
        Check(start.Key == binding && start.Text == "mock-0|mock-1" && start.WindowInput == null);
        peer.Reply(start, true, "window_publisher_v1");
        var control = WindowVideoControlBlock.Current!;
        await control.Post(1, ct); // published now, captured before request
        Check(!preview.IsCompleted && DirectFrameSlot.Encoded == 0);
        await control.Post(Now(), ct);
        Check((await preview).Number == 1);
        await control.Post(Now(), ct); // no demand, must release without encoding
        Check(DirectFrameSlot.Encoded == 1);
        var other = new WindowVideoRun(server, control.Source, window.Exe, new DirectFrameSlot(123, 800, 450,
            "user", "publisher-png", null, "channel"), "sid", () => 30, () => false);
        try { await other.NextAsync(ct); throw new Exception("Second publisher started"); }
        catch (WindowVideoRun.SourceBusyException) { await other.StopAsync(); }
        var firstImage = video.ReadAsync(ct);
        await control.Post(Now() + 1, ct);
        Check((await firstImage).Number == 2 && control.Releases == 4);
        var closing = video.DisposeAsync().AsTask();
        var again = video.DisposeAsync().AsTask();
        var stop = peer.Expect("gpu_video_stop");
        Check(stop.Text == "mock-0" && stop.Key == binding && !closing.IsCompleted && !again.IsCompleted);
        peer.Reply(stop, true, "stopped");
        var release = peer.Expect("gpu_video_release");
        Check(release.Key == binding && !closing.IsCompleted);
        peer.Reply(release, true, "released");
        await Task.WhenAll(closing, again).WaitAsync(ct);
        Check(WindowGpuCapture.Limit.CurrentCount == 8 && grant.Token.IsCancellationRequested);
        // The caller has already stopped waiting. A late successful probe must
        // release exactly its reservation on the same connection, not start video.
        int lateCalls = 0;
        var late = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_video_info", Button = "observe",
            Text = window.Reference, ProcessExe = window.Exe, Key = "123" }, generation, ct, target.Epoch,
            validateReply: _ => lateCalls++, drainObservation: true);
        var timedOut = peer.Expect("gpu_video_info");
        try { await late; throw new Exception("Missing video timeout"); }
        catch (AgentSessionServer.CaptureUnconfirmedException) { }
        peer.Reply(timedOut, true, "123", binding: binding);
        var lateRelease = peer.Expect("gpu_video_release");
        Check(lateRelease.Key == binding && lateCalls == 0);
        peer.Reply(lateRelease, true, "released");
        peer.ConfirmReady();
        Console.WriteLine("PASS Skydive continuous: timed-out probe is release-only");
        Console.WriteLine("PASS Skydive continuous: request floor, discard, post-release encode, contention, one stop and release");
    }

    private static long Now() => (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
}

internal sealed record CodexTarget(AgentSessionServer Server, string Generation, int Epoch)
{
    internal long Luid => 123;
    internal string Channel => "channel";
    internal string User => "user";
    internal bool Current => Server.CaptureEpoch(Generation) == Epoch;
    internal void Verify() => SubscriptionVideoChecks.Check(Current);
}
internal sealed record CodexWindow(CodexTarget Target, string Exe, string Reference)
{
    internal bool ReferenceExpired => false;
}
internal enum CodexIssue { Target = 401, Cleanup = 402, Timeout = 304 }
internal sealed class CodexFailure(string message, CodexIssue issue) : Exception(message)
{
    internal CodexIssue Issue => issue;
}
internal sealed record CodexFrame(int Number)
{
    internal void RequireFresh() { }
}
internal static class WindowGpuCapture
{
    internal static readonly SemaphoreSlim Limit = new(8, 8);
    internal static CodexFrame CheckedImage(DirectFrameLayout layout, Func<int, string> encode, long capturedAt) =>
        new(int.Parse(encode(layout.Width)));
}
internal static class DirectGpuControlBlock
{
    internal static string TryResolveUserSid(string user, string channel) => "sid";
}
internal sealed class DirectFrameSlot(long adapter, int width, int height, string user, string format, int[]? crop, string channel) : IDisposable
{
    internal static int Encoded;
    internal DirectFrameLayout Layout { get; } = DirectFrameLayout.Create(width, height, "png", crop);
    private bool _borrowed, _staged;
    internal void StagePublishedImage()
    {
        SubscriptionVideoChecks.Check(_borrowed && !_staged && adapter == 123 && user == "user" && channel == "channel" && format == "publisher-png");
        _staged = true;
    }
    internal string EncodePublishedImage(int widthLimit)
    {
        SubscriptionVideoChecks.Check(!_borrowed && _staged && widthLimit == Layout.Width && !WindowVideoControlBlock.Current!.Held);
        _staged = false;
        return (++Encoded).ToString();
    }
    public void Dispose() { }
    internal sealed class BufferedPair(DirectFrameSlot owner, string sid) : IDisposable
    {
        internal string Resource(int index) => "mock-" + index;
        internal void Consume(int index, Action publish)
        {
            SubscriptionVideoChecks.Check(!owner._borrowed && sid == "sid");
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
        SubscriptionVideoChecks.Check(name == "mock-0" && sid == "sid" && fps == 30);
        Source = source;
        Current = this;
    }
    internal Task Post(long ticks, CancellationToken ct)
    {
        lock (this)
        {
            SubscriptionVideoChecks.Check(_ready == null);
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
    internal void Check(int fps) => SubscriptionVideoChecks.Check(fps == 30);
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
            SubscriptionVideoChecks.Check(Held && index == Releases % 2);
            Held = false;
            Releases++;
            _ready!.SetResult();
            _ready = null;
        }
    }
    internal void Stop() { }
    public void Dispose() => _signal.Dispose();
}
