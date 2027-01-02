using System.Buffers.Binary;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Services;
using Reader = Yomori.Services.WorkspaceFrameReader;
using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

internal static class Program
{
    private const string Prefix = @"Local\YomoriRead_";
    private static string Id() => Guid.NewGuid().ToString("N");
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static long Started => LocalFramePipe.VerifyPeer(Environment.ProcessId);
    private static readonly CancellationTokenSource Limit = new(TimeSpan.FromSeconds(15));
    private static CancellationToken Stop => Limit.Token;
    private static string _case = "setup";

    private static JsonObject Status(string name, string proof) => new()
    {
        ["phase"] = "ready", ["protocol"] = "window_pipe_v1", ["format"] = "d3d11",
        ["stream"] = Id(), ["channelId"] = "test", ["sessionGeneration"] = "generation",
        ["width"] = 640, ["height"] = 360, ["adapterLuid"] = "-42",
        ["forInput"] = false, ["connected"] = false, ["pipe"] = name, ["secret"] = proof,
        ["serverPid"] = Environment.ProcessId, ["serverStarted"] = Started.ToString(CultureInfo.InvariantCulture)
    };

    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Check failed.");
    }

    private static async Task Reject<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) when (!Stop.IsCancellationRequested) { return; }
        throw new Exception("Expected rejection.");
    }

    private static async Task RealServerAsync()
    {
        _case = "production LocalFramePipe";
        var source = new Buffer.Source("test", "generation", 1, Id(), -42, 640, 360);
        var key = new WindowFrameFanout.Key(source, "test", "test.exe");
        int count = 0, returned = 0, released = 0;
        var producer = new WindowFrameProducer(key, TimeProvider.System, Stop, () => key, async ct =>
        {
            await Task.Delay(4, ct);
            return new Buffer.Frame(source, ++count, Now);
        }, publish => publish());
        var pump = new ReadOnlyFramePump(producer, (_, _) => { }, _ => returned++, async () =>
        {
            await producer.DisposeAsync();
            released++;
        });
        var host = new LocalFramePipe(Environment.ProcessId, Started, pump, Stop);
        long lastSequence = 0, lastCapturedAtMs = 0;
        string[] names = [Prefix + Id(), Prefix + Id()];
        var status = Status(host.Name, host.Secret);
        var serve = host.RunAsync(names[0], names[1]);
        try
        {
            using var reader = await Reader.ConnectAsync(JsonSerializer.SerializeToElement(status), Stop);
            Check(reader.Stream == status["stream"]!.GetValue<string>() && reader.ChannelId == source.Channel &&
                reader.SessionGeneration == source.Generation && reader.Width == 640 && reader.Height == 360 && reader.AdapterLuid == -42);
            for (int i = 0; i < 2; i++)
            {
                await reader.ReadAsync(async (frame, ct) =>
                {
                    Check(frame.ResourceName == names[frame.Slot] && frame.Width == 640 && frame.Height == 360 &&
                        frame.AdapterLuid == -42 && frame.CapturedAtMs <= Now && frame.Sequence > 0 && frame.Version > 0);
                    Check(!frame.ToString()!.Contains(frame.ResourceName, StringComparison.Ordinal));
                    lastSequence = frame.Sequence;
                    lastCapturedAtMs = frame.CapturedAtMs;
                    await Task.Delay(8, ct);
                    Check(host.Returned == i);
                }, Stop);
                Check(host.Returned == i + 1 && host.HasReturned(lastSequence, lastCapturedAtMs) &&
                    !host.HasReturned(lastSequence, lastCapturedAtMs + 1));
            }
            host.Stop();
        }
        finally
        {
            host.Stop();
            await serve.WaitAsync(Stop);
            await host.Completion.WaitAsync(Stop);
        }
        Check(returned == 2 && released == 1 && !host.Connected);
    }

    private sealed class Peer : IDisposable
    {
        private readonly byte[] _proof = RandomNumberGenerator.GetBytes(32);
        internal readonly string[] Suffixes = [Id(), Id()];
        internal readonly NamedPipeServerStream Pipe;
        internal readonly JsonObject Ready;

        internal Peer()
        {
            string name = "YomoriFrames_" + Id();
            Pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            Ready = Status(name, Convert.ToHexString(_proof));
        }

        internal Task<Reader> Connect(CancellationToken ct) => Reader.ConnectAsync(JsonSerializer.SerializeToElement(Ready), ct);

        internal async Task ReceiveProofAsync()
        {
            await Pipe.WaitForConnectionAsync(Stop);
            var actual = new byte[32];
            try
            {
                await Pipe.ReadExactlyAsync(actual, Stop);
                Check(CryptographicOperations.FixedTimeEquals(actual, _proof));
            }
            finally { CryptographicOperations.ZeroMemory(actual); }
        }

        internal async Task<Reader> OpenAsync()
        {
            var connect = Connect(Stop);
            await ReceiveProofAsync();
            var names = Encoding.ASCII.GetBytes(string.Concat(Suffixes));
            await Pipe.WriteAsync(names.AsMemory(0, 7), Stop);
            await Pipe.WriteAsync(names.AsMemory(7), Stop);
            return await connect;
        }

        internal async Task ExpectCloseAsync()
        {
            int count;
            try { count = await Pipe.ReadAsync(new byte[1], Stop); }
            catch (IOException) { return; }
            Check(count == 0);
        }

        internal async Task RequestAsync()
        {
            var command = new byte[1];
            await Pipe.ReadExactlyAsync(command, Stop);
            Check(command[0] == 1);
        }

        internal async Task<byte[]> TicketAsync(byte slot = 0, long version = 2, long sequence = 3, long offset = 0)
        {
            await RequestAsync();
            var ticket = new byte[25];
            ticket[0] = slot;
            BinaryPrimitives.WriteInt64LittleEndian(ticket.AsSpan(1), version);
            BinaryPrimitives.WriteInt64LittleEndian(ticket.AsSpan(9), sequence);
            BinaryPrimitives.WriteInt64LittleEndian(ticket.AsSpan(17), Now + offset);
            await Pipe.WriteAsync(ticket.AsMemory(0, 9), Stop);
            await Pipe.WriteAsync(ticket.AsMemory(9), Stop);
            return ticket;
        }

        internal async Task ReceiptAsync(byte[] sent, Task read, byte ack = 1)
        {
            var receipt = new byte[25];
            await Pipe.ReadExactlyAsync(receipt, Stop);
            Check(receipt.SequenceEqual(sent) && !read.IsCompleted);
            await Pipe.WriteAsync(new[] { ack }, Stop);
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_proof);
            Pipe.Dispose();
        }
    }

    private static async Task HandshakeChecksAsync()
    {
        _case = "invalid status";
        using (var peer = new Peer())
        {
            (string key, JsonNode? value)[] invalid =
            [
                ("phase", "streaming"), ("protocol", "unknown"), ("connected", true), ("forInput", true),
                ("format", "bgra8"), ("width", 0), ("height", 8193), ("adapterLuid", "0"), ("serverStarted", "-1"),
                ("stream", ""), ("channelId", null), ("sessionGeneration", " "), ("secret", null),
                ("secret", new string('g', 64)), ("pipe", "YomoriFrames_" + new string('/', 32))
            ];
            foreach (var (key, value) in invalid)
            {
                var original = peer.Ready[key];
                peer.Ready[key] = value;
                await Reject<InvalidDataException>(() => peer.Connect(Stop));
                peer.Ready[key] = original;
            }
            Check(!peer.Pipe.IsConnected);
        }
        foreach (string mode in new[] { "pid", "started" })
        {
            _case = mode;
            using var peer = new Peer();
            if (mode == "pid") peer.Ready["serverPid"] = Environment.ProcessId + 1;
            else peer.Ready["serverStarted"] = (Started - 1).ToString(CultureInfo.InvariantCulture);
            var waiting = peer.Pipe.WaitForConnectionAsync(Stop);
            await Reject<UnauthorizedAccessException>(() => peer.Connect(Stop));
            await waiting;
            await peer.ExpectCloseAsync(); // 校验失败前不得发送证明。
        }
        foreach (string mode in new[] { "duplicate", "bad suffix", "cancel opening", "short names" })
        {
            _case = mode;
            using var peer = new Peer();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Stop);
            var connect = peer.Connect(cancel.Token);
            await peer.ReceiveProofAsync();
            if (mode == "cancel opening")
            {
                cancel.Cancel();
                await Reject<OperationCanceledException>(() => connect);
            }
            else if (mode == "short names")
            {
                await peer.Pipe.WriteAsync(new byte[12], Stop);
                peer.Pipe.Dispose();
                await Reject<IOException>(() => connect);
                continue;
            }
            else
            {
                string second = mode == "duplicate" ? peer.Suffixes[0] : new string('!', 32);
                await peer.Pipe.WriteAsync(Encoding.ASCII.GetBytes(peer.Suffixes[0] + second), Stop);
                await Reject<InvalidDataException>(() => connect);
            }
            await peer.ExpectCloseAsync();
        }
    }

    private static ValueTask Consume(Reader.Frame frame, CancellationToken ct) => ValueTask.CompletedTask;

    private static async Task OrderAsync()
    {
        _case = "asynchronous borrow and acknowledgement";
        using var peer = new Peer();
        using var reader = await peer.OpenAsync();
        foreach (var (slot, version, sequence) in new (byte, long, long)[] { (1, 3, 9), (0, 8, 15), (0, 9, 22) })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var read = reader.ReadAsync(async (frame, ct) =>
            {
                Check(frame.Slot == slot && frame.ResourceName == Prefix + peer.Suffixes[slot] &&
                    frame.Sequence == sequence && frame.Version == version);
                entered.SetResult();
                await release.Task.WaitAsync(ct);
            }, Stop);
            var sent = await peer.TicketAsync(slot, version, sequence);
            await entered.Task.WaitAsync(Stop);
            await Reject<InvalidOperationException>(() => reader.ReadAsync(Consume, Stop));
            var receipt = peer.ReceiptAsync(sent, read);
            Check(!receipt.IsCompleted && !read.IsCompleted);
            release.SetResult();
            await receipt;
            await read;
        }
    }

    private static async Task BadTicketsAsync()
    {
        foreach (string mode in new[] { "slot", "version", "sequence", "old", "future", "partial", "bad ack", "lost ack" })
        {
            _case = mode;
            using var peer = new Peer();
            using var reader = await peer.OpenAsync();
            var initial = reader.ReadAsync(Consume, Stop);
            await peer.ReceiptAsync(await peer.TicketAsync(), initial);
            await initial;
            int consumed = 0;
            var read = reader.ReadAsync((_, _) => { consumed++; return ValueTask.CompletedTask; }, Stop);
            if (mode == "partial")
            {
                await peer.RequestAsync();
                await peer.Pipe.WriteAsync(new byte[14], Stop);
                peer.Pipe.Dispose();
                await Reject<IOException>(() => read);
            }
            else
            {
                var sent = await peer.TicketAsync(mode == "slot" ? (byte)2 : (byte)1, mode == "version" ? 2 : 3,
                    mode == "sequence" ? 2 : 4, mode switch { "old" => -5000, "future" => 10000, _ => 0 });
                if (mode == "lost ack")
                {
                    await peer.Pipe.ReadExactlyAsync(new byte[25], Stop);
                    peer.Pipe.Dispose();
                    await Reject<IOException>(() => read);
                }
                else
                {
                    if (mode == "bad ack") await peer.ReceiptAsync(sent, read, 0);
                    await Reject<InvalidDataException>(() => read);
                    await peer.ExpectCloseAsync();
                }
            }
            Check(consumed == (mode is "bad ack" or "lost ack" ? 1 : 0));
            await Reject<ObjectDisposedException>(() => reader.ReadAsync(Consume, Stop));
        }
    }

    private static async Task AbortAsync()
    {
        foreach (string mode in new[] { "dispose pending read", "cancel pending ack" })
        {
            _case = mode;
            using var peer = new Peer();
            using var reader = await peer.OpenAsync();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Stop);
            var read = reader.ReadAsync(Consume, cancel.Token);
            if (mode == "dispose pending read")
            {
                await peer.RequestAsync();
                await peer.Pipe.WriteAsync(new byte[7], Stop);
                reader.Dispose();
            }
            else
            {
                var sent = await peer.TicketAsync();
                var receipt = new byte[25];
                await peer.Pipe.ReadExactlyAsync(receipt, Stop);
                Check(receipt.SequenceEqual(sent) && !read.IsCompleted);
                cancel.Cancel();
            }
            await Reject<OperationCanceledException>(() => read);
            await peer.ExpectCloseAsync();
            await Reject<ObjectDisposedException>(() => reader.ReadAsync(Consume, Stop));
        }

        foreach (string mode in new[] { "cancel read", "cancel consume", "dispose", "callback error", "timeout" })
        {
            _case = mode;
            using var peer = new Peer();
            using var reader = await peer.OpenAsync();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Stop);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var read = reader.ReadAsync(async (_, ct) =>
            {
                entered.SetResult();
                if (mode == "callback error") throw new InvalidOperationException();
                await Task.Delay(Timeout.Infinite, ct);
            }, cancel.Token);
            if (mode == "cancel read") await peer.RequestAsync();
            else
            {
                await peer.TicketAsync(offset: mode == "timeout" ? -4500 : 0);
                await entered.Task.WaitAsync(Stop);
            }
            if (mode == "callback error") await Reject<InvalidOperationException>(() => read);
            else if (mode == "timeout") await Reject<TimeoutException>(() => read);
            else
            {
                if (mode == "dispose") reader.Dispose();
                else cancel.Cancel();
                await Reject<OperationCanceledException>(() => read);
            }
            await peer.ExpectCloseAsync();
            await Reject<ObjectDisposedException>(() => reader.ReadAsync(Consume, Stop));
        }
    }

    public static async Task<int> Main()
    {
        var logs = Path.Combine(AppContext.BaseDirectory, "isolated-logs");
        FailureLog.Configure(logs, logs);
        try
        {
            await RealServerAsync();
            Console.WriteLine("PASS production handshake, two borrows, cleanup");
            await HandshakeChecksAsync();
            Console.WriteLine("PASS status, identity before proof, slot names, cancelled and truncated handshake");
            await OrderAsync();
            Console.WriteLine("PASS dual slots, skipped frames, callback gate, concurrent rejection, exact receipt and ack");
            await BadTicketsAsync();
            Console.WriteLine("PASS invalid tickets, replay, stale and future frames, truncation, bad and missing ack");
            await AbortAsync();
            Console.WriteLine("PASS read/consume/ack cancellation, disposal, callback error and timeout without false success");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL {_case} ({error.GetType().Name})");
            return 1;
        }
        finally { Limit.Dispose(); }
    }
}
