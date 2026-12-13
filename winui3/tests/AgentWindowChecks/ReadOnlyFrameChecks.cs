using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

internal static class ReadOnlyFrameChecks
{
    internal static Yomori.Services.ReadOnlyFramePump Single(Buffer.Source src, TimeProvider clock, CancellationToken token,
        Func<Buffer.Source> current, Func<CancellationToken, Task<Buffer.Frame>> capture,
        Action<int, bool> copy, Action<int> returned, Action release)
    {
        var key = new Yomori.Services.WindowFrameFanout.Key(src, "sid", "test.exe");
        var producer = new Yomori.Services.WindowFrameProducer(key, clock, token, () => key with { Source = current() }, capture, publish => publish());
        return new(producer, copy, returned, async () => { await producer.DisposeAsync(); release(); });
    }
    private sealed class Clock : TimeProvider
    {
        public long Millis;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Millis;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(100000 + Millis);
    }

    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    internal static async Task Run()
    {
        var clock = new Clock();
        var src = new Buffer.Source("one", "generation", 3, "window", -17, 2560, 1440);
        Buffer.Frame Frame(long seq) => new(src, seq, clock.GetUtcNow().ToUnixTimeMilliseconds());
        Buffer.Source Copy(int slot, bool reclaim) => src;
        var buf = new Buffer(src, clock);
        var keys = new bool[2];
        int held = -1;
        Buffer.Source Write(int slot, bool reclaim)
        {
            Check(slot != held && keys[slot] == reclaim, "Overwrote borrow or took wrong key");
            keys[slot] = true;
            return src;
        }
        Buffer.Source Release(int slot)
        {
            Check(held == slot && keys[slot], "Wrong slot returned");
            keys[slot] = false;
            held = -1;
            return src;
        }
        var wait = buf.WaitAsync(default);
        Check(!wait.IsCompleted, "Spurious wakeup");
        for (int i = 1; i <= 20; i++) Check(buf.Publish(Frame(i), Write), "Unborrowed rotation");
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
        var first = buf.Borrow(src)!;
        held = first.Index;
        Check(first.Image.Sequence == 20 && buf.Borrow(src) == null, "Latest-only delivery");
        for (int i = 21; i <= 320; i++) Check(buf.Publish(Frame(i), Write), "Slow reader stalled producer");
        Check(buf.Dropped == 318 && buf.Return(first, Release), "Drop count or release");
        var second = buf.Borrow(src)!;
        held = second.Index;
        Check(second.Image.Sequence == 320 && !buf.Return(first, Release), "Old ticket accepted");
        Check(buf.Return(second, Release) && !buf.Return(second, Release), "Duplicate return");
        Check(buf.Publish(Frame(321), Write), "Reuse failed");
        var next = buf.Borrow(src)!;
        held = next.Index;
        Check(next.Version > second.Version && !buf.Return(next with { }, Release), "Forged ticket");
        Check(buf.Return(next, Release), "Release after forgery");
        var wake = buf.WaitAsync(default);
        buf.Close(); buf.Close();
        await Task.WhenAll(wake, buf.Drained).WaitAsync(TimeSpan.FromSeconds(2));
        Check(!buf.Publish(Frame(322), Write) && buf.Borrow(src) == null, "Reopened after stop");

        foreach (var other in new[] { src with { Channel = "two" }, src with { Generation = "new" },
            src with { Epoch = 4 }, src with { Binding = "other" }, src with { AdapterLuid = 42 },
            src with { Width = 1920 }, src with { Height = 1080 } })
        {
            var b = new Buffer(src, clock);
            Check(!b.Publish(Frame(1), (_, _) => other) && b.Reason == Buffer.Failure.SourceChanged, "Rebind during copy");
            b = new(src, clock);
            Check(b.Publish(Frame(1), Copy) && b.Borrow(other) == null && b.Drained.IsCompleted, "Borrow crossed source");
            b = new(src, clock);
            Check(b.Publish(Frame(1), Copy) && !b.Return(b.Borrow(src)!, _ => other), "Return crossed source");
        }
        var stale = new Buffer(src, clock);
        Check(stale.Publish(Frame(1), Copy) && !stale.Publish(Frame(1), Copy) && stale.Borrow(src) == null, "Sequence replay");
        foreach (var delta in new[] { -5000, 1 })
            Check(!new Buffer(src, clock).Publish(Frame(1) with { CapturedAtMs = 100000 + delta }, Copy), "Stale/future time");
        var late = new Buffer(src, clock);
        late.Publish(Frame(1), Copy);
        var borrowed = late.Borrow(src)!;
        clock.Millis += 5000;
        Check(!late.Return(borrowed, _ => throw new Exception()) && late.Reason == Buffer.Failure.BorrowTimeout, "Late return");
        var idle = new Buffer(src, clock);
        clock.Millis += 29000;
        idle.Publish(Frame(1), Copy);
        clock.Millis += 1000;
        try { await idle.WaitAsync(default); throw new Exception("Expired stream revived"); }
        catch (InvalidOperationException) { Check(idle.Reason == Buffer.Failure.Idle, "Wrong expiry"); }
        var broken = new Buffer(src, clock);
        broken.Publish(Frame(1), Copy);
        try { broken.Publish(Frame(2), (_, _) => throw new IOException()); throw new Exception("Failure hidden"); }
        catch (IOException) { Check(broken.Borrow(src) == null && broken.Reason == Buffer.Failure.Transfer, "Old-frame fallback"); }

        foreach (var returning in new[] { false, true })
        {
            var b = new Buffer(src, clock);
            using var entered = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            Buffer.Source Pending(int slot)
            {
                entered.Set();
                if (!resume.Wait(3000)) throw new TimeoutException();
                return src;
            }
            b.Publish(Frame(1), Copy);
            var operation = Task.Run(() => returning ? b.Return(b.Borrow(src)!, Pending) : b.Publish(Frame(2), (i, _) => Pending(i)));
            Check(entered.Wait(2000), "Operation not started");
            b.Close();
            Check(!b.Drained.IsCompleted && b.Borrow(src) == null, "Premature disposal");
            resume.Set();
            Check(!await operation && b.Drained.IsCompleted, "Post-close publication or missed cleanup");
        }
        var feed = System.Threading.Channels.Channel.CreateUnbounded<Buffer.Frame>();
        var checkpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0, disposed = 0;
        async Task<Buffer.Frame> Capture(CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) == 5) checkpoint.TrySetResult();
            return await feed.Reader.ReadAsync(token);
        }
        using var lifetime = new CancellationTokenSource();
        Array.Clear(keys);
        var pump = Single(src, clock, lifetime.Token, () => src,
            Capture, (i, reclaim) => Write(i, reclaim), i => Release(i), () => Interlocked.Increment(ref disposed));
        Check(calls == 0, "Production before demand");
        var pending = pump.BorrowAsync(default);
        feed.Writer.TryWrite(Frame(1));
        var one = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        held = one.Index;
        for (int n = 2; n <= 4; n++) feed.Writer.TryWrite(Frame(n));
        await checkpoint.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(pump.Dropped == 2 && disposed == 0, "Slow consumer stopped production");
        pump.Return(one);
        var latest = await pump.BorrowAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
        held = latest.Index;
        Check(latest.Image.Sequence == 4 && latest.Index != one.Index, "Wrong newest slot");
        pump.Return(latest);
        var waiting = pump.BorrowAsync(default);
        lifetime.Cancel();
        await pump.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        try { await waiting; throw new Exception("Delivered after cancellation"); }
        catch (InvalidOperationException) { }
        await pump.DisposeAsync();
        await pump.DisposeAsync();
        Check(disposed == 1, "Pump release count");
        var fault = Single(src, clock, default, () => src,
            _ => Task.FromException<Buffer.Frame>(new IOException()), (_, _) => throw new Exception(),
            _ => throw new Exception(), () => Interlocked.Increment(ref disposed));
        try { await fault.BorrowAsync(default); throw new Exception("Failure hidden"); }
        catch (InvalidOperationException) { }
        await fault.DisposeAsync();
        Check(disposed == 2, "Capture failure leaked stream");
        Console.WriteLine("Read-only continuous pump checks passed.");
        Console.WriteLine("Read-only double-buffer checks passed.");
    }
}
