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
        }
        finally
        {
            FailureLog.Configure(null);
            Directory.Delete(journal, recursive: true);
        }
        Console.WriteLine("Local read-only frame pipe checks passed.");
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
