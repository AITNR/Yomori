using System.IO.Pipes;
using Yomori.Services;
using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

internal static class LocalFramePipeChecks
{
    internal static async Task Run()
    {
        var pid = Environment.ProcessId;
        long started = LocalFramePipe.VerifyPeer(pid);
        var source = new Buffer.Source("channel", "generation", 1, "binding", 1, 320, 180);
        var journal = Directory.CreateTempSubdirectory("yomori-frame-pipe-check-").FullName;
        FailureLog.Configure(journal, journal);
        try
        {
            await CheckModesAsync(pid, started, source, journal);
            await CheckReaderFailureLogsAsync(source, journal);
            await CheckCancellationCleanupAsync(source, journal);
        }
        finally
        {
            FailureLog.Configure(null);
            Directory.Delete(journal, recursive: true);
        }
        Console.WriteLine("Local read-only frame pipe checks passed.");
    }

    private static async Task CheckReaderFailureLogsAsync(Buffer.Source source, string journal)
    {
        const string failedReader = "278f81a3845c";
        const string healthyReader = "3f15c23eebfb";
        const string privateMessage = "private-frame-copy-and-release-fixture";
        var key = new WindowFrameFanout.Key(source, "sid", "test.exe");
        using var fanout = new WindowFrameFanout(key, TimeProvider.System);
        var failed = fanout.Join(key, (_, _) => throw new IOException(privateMessage), failedReader);
        var healthy = fanout.Join(key, (_, _) => { }, healthyReader);
        var frame = new Buffer.Frame(source, 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (await fanout.TickAsync(_ => Task.FromResult(frame), () => key, default) != 1 ||
            failed.Reason != Buffer.Failure.Transfer || healthy.Borrow(source)?.Image != frame)
            throw new InvalidOperationException("A failed texture copy stopped another reader");

        await using var producer = new WindowFrameProducer(key, TimeProvider.System, default, () => key,
            _ => Task.FromResult(frame), publish => publish());
        var released = 0;
        var releaseFailure = new IOException(privateMessage);
        var pump = new ReadOnlyFramePump(producer, (_, _) => { }, _ => { }, () =>
        {
            Interlocked.Increment(ref released);
            return Task.FromException(releaseFailure);
        }, failedReader);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await pump.DisposeAsync();
                throw new InvalidOperationException("Reader shutdown lost the release failure");
            }
            catch (IOException error) when (ReferenceEquals(error, releaseFailure)) { }
        }
        if (released != 1 || producer.Completion.IsCompleted)
            throw new InvalidOperationException("Reader shutdown duplicated release or stopped the shared capture");

        var rows = Directory.EnumerateFiles(Path.Combine(journal, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        if (rows.Count(row => row.Contains(" frame-pipe.copy-to-reader ") && row.Contains($" {failedReader} 0 error")) != 1 ||
            rows.Count(row => row.Contains(" frame-pipe.release-reader ") && row.Contains($" {failedReader} ")) != 1 ||
            rows.Any(row => row.Contains(privateMessage) || row.Contains($" {healthyReader} ")))
            throw new InvalidOperationException("Reader diagnostics lost the identifier or exposed fixture details");
    }

    private static async Task CheckCancellationCleanupAsync(Buffer.Source source, string journal)
    {
        const string channel = "61f839f2";
        source = source with { Channel = channel };
        var key = new WindowFrameFanout.Key(source, "sid", "test.exe");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFailure = new IOException("private-frame-cancellation-fixture");
        async Task<Buffer.Frame> Capture(CancellationToken token)
        {
            _ = token.Register(() => throw callbackFailure);
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Capture continued without cancellation");
        }

        using var deadline = new CancellationTokenSource(5000);
        var producer = new WindowFrameProducer(key, TimeProvider.System, default, () => key, Capture, publish => publish());
        var reader = producer.Start((_, _) => { }, channel);
        await entered.Task.WaitAsync(deadline.Token);
        try
        {
            await producer.DisposeAsync().AsTask().WaitAsync(deadline.Token);
            throw new InvalidOperationException("Producer shutdown lost the cancellation callback failure");
        }
        catch (AggregateException error) when (error.InnerExceptions.Contains(callbackFailure)) { }
        if (!producer.Completion.IsCompletedSuccessfully || !reader.Drained.IsCompletedSuccessfully)
            throw new InvalidOperationException("The producer and reader must finish even if cancellation callbacks fail");
        var rows = Directory.EnumerateFiles(Path.Combine(journal, "failures"), "failures-*.log").SelectMany(File.ReadAllLines);
        if (!rows.Any(row => row.Contains(" frame-pipe.cancel-capture-worker ") && row.Contains($" {channel} ")))
            throw new InvalidOperationException("The cancellation callback failure lost its channel identifier");
    }

    private static async Task CheckModesAsync(int pid, long started, Buffer.Source source, string journal)
    {
        foreach (var mode in new[] { "ok", "peer", "stamp", "key", "replay", "invalid", "cancel", "disconnect", "timeout" })
        {
            int released = 0, returned = 0, seq = 0;
            using var limit = new CancellationTokenSource(6000);
            var pump = ReadOnlyFrameChecks.Single(source, TimeProvider.System, limit.Token, () => source,
                async ct => { await Task.Delay(3, ct); return new(source, ++seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); },
                (_, _) => { }, _ => returned++, () => released++);
            var expectedPid = mode == "peer" ? pid + 1 : pid;
            var pipe = new LocalFramePipe(expectedPid, mode == "stamp" ? started - 1 : started,
                pump, limit.Token, handshakeTimeoutMs: mode == "timeout" ? 80 : 5000);
            var proof = Convert.FromHexString(pipe.Secret);
            string Slot() => @"Local\YomoriRead_" + Guid.NewGuid().ToString("N");
            var run = pipe.RunAsync(Slot(), Slot());
            using var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
            if (mode == "cancel") pipe.Stop();
            else if (mode != "timeout")
            {
                await client.ConnectAsync(2000, limit.Token);
                if (mode is not ("peer" or "stamp"))
                {
                    if (mode == "key") proof[0] ^= 1;
                    await client.WriteAsync(proof, limit.Token);
                    if (mode != "key")
                    {
                        await client.ReadExactlyAsync(new byte[64], limit.Token);
                        if (mode == "disconnect") client.Dispose();
                        else if (mode == "invalid") await client.WriteAsync(new byte[] { 2 }, limit.Token);
                        else
                        {
                            byte[]? prior = null;
                            for (int i = 0; i < 2; i++)
                            {
                                await client.WriteAsync(new byte[] { 1 }, limit.Token);
                                var frame = new byte[25];
                                await client.ReadExactlyAsync(frame, limit.Token);
                                if (frame[0] > 1 || BitConverter.ToInt64(frame, 9) <= 0) throw new Exception("Bad wire frame");
                                await client.WriteAsync(prior ?? frame, limit.Token);
                                if (prior != null) break;
                                var ack = new byte[1];
                                await client.ReadExactlyAsync(ack, limit.Token);
                                if (ack[0] != 1) throw new Exception("Missing return");
                                if (mode == "replay") prior = frame;
                            }
                            if (mode == "ok") pipe.Stop();
                        }
                    }
                }
            }
            await run.WaitAsync(limit.Token);
            await pipe.Completion;
            if (released != 1 || pipe.Connected || returned != (mode == "ok" ? 2 : mode == "replay" ? 1 : 0) ||
                pipe.Returned != returned || (mode is "peer" or "stamp" or "key" && (pipe.Result != "peer" || seq != 0)) ||
                (mode is "invalid" or "replay" && pipe.Result != "protocol")) throw new Exception($"Pipe {mode}: {pipe.Result}");
            var expected = mode switch
            {
                "peer" => "verify-peer-pid-peer",
                "stamp" => "verify-peer-identity-peer",
                "key" => "verify-proof-peer",
                "replay" => "validate-return-receipt-protocol",
                "invalid" => "validate-command-protocol",
                "cancel" => "wait-for-peer-stopped",
                "disconnect" => "read-command-disconnected",
                "timeout" => "wait-for-peer-timeout",
                _ => null,
            };
            if (expected == null) continue;
            var rows = Directory.EnumerateFiles(Path.Combine(journal, "failures"), "failures-*.log")
                .SelectMany(File.ReadAllLines).ToArray();
            var level = mode == "cancel" ? "info" : "warning";
            if (!rows.Any(row => row.Contains($"[failure-v1] frame-pipe.{expected} ", StringComparison.Ordinal) &&
                row.Contains($" {pipe.DiagnosticId} {expectedPid} {level}", StringComparison.Ordinal)))
                throw new Exception($"Missing frame-pipe diagnostic for {mode}");
            if (rows.Any(row => row.Contains(pipe.Name, StringComparison.Ordinal) ||
                row.Contains(Convert.ToHexString(proof), StringComparison.Ordinal)))
                throw new Exception("Frame-pipe diagnostics exposed handshake data");
            if (mode == "timeout" && pipe.Result != "timeout") throw new Exception("Handshake deadline was reported as normal close");
        }
    }
}
