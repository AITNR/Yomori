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
        foreach (var mode in new[] { "ok", "peer", "stamp", "key", "replay", "invalid", "cancel", "disconnect" })
        {
            int released = 0, returned = 0, seq = 0;
            using var limit = new CancellationTokenSource(6000);
            var pump = ReadOnlyFrameChecks.Single(source, TimeProvider.System, limit.Token, () => source,
                async ct => { await Task.Delay(3, ct); return new(source, ++seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); },
                (_, _) => { }, _ => returned++, () => released++);
            var pipe = new LocalFramePipe(mode == "peer" ? pid + 1 : pid, mode == "stamp" ? started - 1 : started, pump, limit.Token);
            var proof = Convert.FromHexString(pipe.Secret);
            string Slot() => @"Local\YomoriRead_" + Guid.NewGuid().ToString("N");
            var run = pipe.RunAsync(Slot(), Slot());
            using var client = new NamedPipeClientStream(".", pipe.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
            if (mode == "cancel") pipe.Stop();
            else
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
        }
        Console.WriteLine("Local read-only frame pipe checks passed.");
    }
}
