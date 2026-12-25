using Yomori.Services;
using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

internal static class WindowFrameFanoutChecks
{
    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Window fanout invariant failed");
    }

    internal static async Task Run()
    {
        var src = new Buffer.Source("channel", "generation", 1, "binding", 17, 1920, 1080);
        var key = new WindowFrameFanout.Key(src, "sid", "test.exe");
        using var group = new WindowFrameFanout(key, TimeProvider.System);
        int captures = 0, copies = 0;
        Buffer.Frame Next() => new(src, ++captures, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Task<int> Tick() => group.TickAsync(_ => Task.FromResult(Next()), () => key, default);
        void Copy(int _, bool __) => copies++;
        void Reject(WindowFrameFanout.Key other)
        {
            try { group.Join(other, Copy); }
            catch (InvalidOperationException) { return; }
            throw new Exception("Unsafe join");
        }
        Check(await Tick() == 0 && captures == 0);
        Reject(key with { UserSid = "another" });
        Reject(key with { Executable = "other.exe" });
        foreach (var changed in new[] { src with { Channel = "other" }, src with { Generation = "new" },
            src with { Epoch = 2 }, src with { Binding = "other" }, src with { Width = 1280 },
            src with { Height = 720 }, src with { AdapterLuid = -17 } }) Reject(key with { Source = changed });
        var slow = group.Join(key, Copy);
        var pending = new TaskCompletionSource<Buffer.Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tick = group.TickAsync(_ => pending.Task, () => key, default);
        var fast = group.Join(key, Copy);
        pending.SetResult(Next());
        Check(await tick == 1 && fast.Borrow(src) == null);
        var held = slow.Borrow(src)!;
        Check(held.Image.Sequence == 1);
        for (int i = 2; i <= 301; i++)
        {
            Check(await Tick() == 2);
            var ticket = fast.Borrow(src)!;
            Check(ticket.Image.Sequence == i && !slow.Return(ticket, _ => src));
            Check(fast.Return(ticket, _ => src));
        }
        Check(captures == 301 && copies == 601 && slow.Dropped == 299 && fast.Dropped == 0);
        Check(slow.Return(held, _ => src) && slow.Borrow(src)!.Image.Sequence == 301);
        await group.LeaveAsync(slow);
        var broken = group.Join(key, (_, _) => throw new IOException());
        var healthy = group.Join(key, Copy);
        Check(await Tick() == 2 && broken.Reason == Buffer.Failure.Transfer && healthy.Borrow(src) != null);
        await group.LeaveAsync(healthy);
        var extra = Enumerable.Range(0, 7).Select(_ => group.Join(key, Copy)).ToArray();
        Reject(key);
        foreach (var reader in extra) await group.LeaveAsync(reader);
        var changedDuringCapture = key;
        try
        {
            await group.TickAsync(_ => { changedDuringCapture = key with { UserSid = "other" }; return Task.FromResult(Next()); },
                () => changedDuringCapture, default);
            throw new Exception("Accepted a replaced source");
        }
        catch (InvalidOperationException) { Check(fast.Reason != null && fast.Borrow(src) == null); }
        Reject(key);
        using var concurrent = new WindowFrameFanout(key, TimeProvider.System);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var leaving = concurrent.Join(key, (_, _) => { entered.Set(); Check(resume.Wait(5000)); });
        var survivor = concurrent.Join(key, Copy);
        var running = Task.Run(() => concurrent.TickAsync(_ => Task.FromResult(Next()), () => key, default));
        Check(entered.Wait(5000));
        var drained = concurrent.LeaveAsync(leaving);
        Check(!drained.IsCompleted);
        resume.Set();
        Check(await running == 1 && survivor.Borrow(src) != null);
        await drained.WaitAsync(TimeSpan.FromSeconds(5));
        using var timeout = new CancellationTokenSource(5000);
        var requests = System.Threading.Channels.Channel.CreateUnbounded<int>();
        var frames = System.Threading.Channels.Channel.CreateUnbounded<Buffer.Frame>();
        int count = 0, locked = 0, released = 0;
        async Task<Buffer.Frame> Capture(CancellationToken token)
        {
            requests.Writer.TryWrite(++count);
            return await frames.Reader.ReadAsync(token);
        }
        await using var producer = new WindowFrameProducer(key, TimeProvider.System, timeout.Token,
            () => key, Capture, action => { locked++; action(); });
        Task Release() { Interlocked.Increment(ref released); return Task.CompletedTask; }
        await using var a = new ReadOnlyFramePump(producer, Copy, _ => { }, Release);
        await using var b = new ReadOnlyFramePump(producer, Copy, _ => { }, Release);
        Check(count == 0);
        var first = a.BorrowAsync(timeout.Token);
        Check(await requests.Reader.ReadAsync(timeout.Token) == 1);
        var late = b.BorrowAsync(timeout.Token);
        frames.Writer.TryWrite(Next());
        a.Return(await first);
        Check(await requests.Reader.ReadAsync(timeout.Token) == 2 && !late.IsCompleted);
        var same = a.BorrowAsync(timeout.Token);
        frames.Writer.TryWrite(Next());
        var left = await same;
        var right = await late;
        Check(left.Image == right.Image && locked == 2);
        b.Return(right);
        await a.DisposeAsync();
        Check(released == 1 && !producer.Completion.IsCompleted);
        var after = b.BorrowAsync(timeout.Token);
        frames.Writer.TryWrite(Next());
        b.Return(await after);
        await b.DisposeAsync();
        Check(released == 2 && locked == 3);
        Console.WriteLine("Shared producer and reader retirement checks passed.");
        await CheckContinuous(key);
        Console.WriteLine("Window fanout checks passed.");
    }

    private static async Task CheckContinuous(WindowFrameFanout.Key key)
    {
        using var deadline = new CancellationTokenSource(5000);
        using var video = new CancellationTokenSource();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        Check(VideoLayout.Magic == 0x31564d59 && VideoLayout.Bytes == 192 && VideoLayout.Version == 1 &&
            VideoLayout.Slot(0) * 8 == 128 && VideoLayout.Slot(1) * 8 == 160 && VideoLayout.Published == 11 && VideoLayout.End == 13);
        Check(VideoLayout.Latest(0, 0, 0) == -1 && VideoLayout.Latest(2, 1, 1) == 0 &&
            VideoLayout.Latest(3, 4, 2) == 1 && VideoLayout.Latest(4, 0, 4) == -1);
        using (var fanout = new WindowFrameFanout(key, TimeProvider.System))
        {
            var reader = fanout.JoinReader(key, (_, _) => true, null, 20);
            Task<int> Send(long ticks) => fanout.TickAsync(_ => Task.FromResult(new Buffer.Frame(key.Source, ticks,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())), () => key, deadline.Token);
            Check(await Send(19) == 0 && await Send(20) == 0 && reader.Borrow(key.Source) == null);
            var arriving = new TaskCompletionSource<Buffer.Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = fanout.TickAsync(_ => arriving.Task, () => key, deadline.Token);
            var justInTime = fanout.JoinReader(key, (_, _) => true, null, 20);
            var tooLate = fanout.JoinReader(key, (_, _) => true, null, 21);
            arriving.SetResult(new Buffer.Frame(key.Source, 21, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            Check(await pending == 2 && reader.Borrow(key.Source)!.Image.Sequence == 21);
            Check(justInTime.Borrow(key.Source)!.Image.Sequence == 21 && tooLate.Borrow(key.Source) == null);
            Console.WriteLine("Continuous join during pending publication passed.");
        }
        async Task<Buffer.Frame> Capture(CancellationToken token)
        {
            await Task.Delay(8, token);
            if (Interlocked.Increment(ref count) == 1) return Buffer.Frame.Idle(key.Source);
            long ticks = (long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 10_000_000 /
                System.Diagnostics.Stopwatch.Frequency);
            return new Buffer.Frame(key.Source, ticks, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        await using var producer = new WindowFrameProducer(key, TimeProvider.System, deadline.Token,
            () => key, Capture, publish => publish(), video.Token, new VideoCounters(() => 30),
            () => { stopped.TrySetResult(); return Task.CompletedTask; });
        Task Release() => Task.CompletedTask;
        await using var reserved = new ReadOnlyFramePump(producer, (_, _) => { }, _ => { }, Release);
        int attempts = 0;
        bool TryCopy(int index, bool reclaim)
        {
            if (++attempts == 1) return false;
            if (attempts == 2) Check(!reclaim);
            return true;
        }
        await using var active = new ReadOnlyFramePump(producer, TryCopy, _ => { }, Release, "video");
        Check(count == 0);
        var first = await active.BorrowAsync(deadline.Token);
        Check(count >= 3 && active.Dropped >= 1 && active.VideoStatus != null);
        active.Return(first);
        await active.DisposeAsync();
        await stopped.Task.WaitAsync(deadline.Token);
        Check(!reserved.Completion.IsCompleted);
        var second = await reserved.BorrowAsync(deadline.Token);
        Check(second.Image.Sequence > first.Image.Sequence);
        reserved.Return(second);
        video.Cancel();
        await reserved.Completion.WaitAsync(deadline.Token);
        Check(producer.CaptureFailure == null);
        Console.WriteLine("Continuous window demand, busy slot and cancellation checks passed.");
    }
}
