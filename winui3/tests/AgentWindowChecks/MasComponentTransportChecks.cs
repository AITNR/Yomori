using Yomori.Services;

static class MasComponentTransportChecks
{
    private const string Sid = "S-1-5-21-3623811015-3361044348-30300820-1013";
    private const string CommandId = "cmd-mas-1";
    private const string Generation = "generation-1";
    private const string Name = "auto-mas-bettergi-adapter";

    public static async Task Run()
    {
        var executionId = MasRemoteTransport.NewExecutionId();
        var hash = new string('c', 64);
        var beginLine = AgentProtocol.Serialize(new MasComponentBeginFrame
        {
            Id = CommandId, ExecutionId = executionId, Name = Name, Hash = hash, Bytes = 1234,
        });
        Require(beginLine == "{\"type\":\"mas_component_begin\",\"id\":\"" + CommandId +
            "\",\"executionId\":\"" + executionId + "\",\"name\":\"" + Name + "\",\"hash\":\"" + hash +
            "\",\"bytes\":1234}", "Component begin wire shape");
        Require(AgentProtocol.Deserialize(beginLine) is MasComponentBeginFrame { Bytes: 1234 } begin &&
            begin.Hash == hash && begin.Name == Name, "Component begin round-trip");
        var dataLine = AgentProtocol.Serialize(new MasComponentDataFrame
        {
            Id = CommandId, ExecutionId = executionId, Name = Name, Seq = 2, Data = "AQID",
        });
        Require(AgentProtocol.Deserialize(dataLine) is MasComponentDataFrame { Seq: 2, Data: "AQID" }, "Component data round-trip");
        Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(new MasComponentAckFrame
            { Id = CommandId, ExecutionId = executionId, Name = Name, Seq = 2 })) is MasComponentAckFrame { Seq: 2 }, "Component ack round-trip");
        Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(new MasComponentAbortFrame
            { Id = CommandId, ExecutionId = executionId, Name = Name, Reason = "cancelled" })) is MasComponentAbortFrame { Reason: "cancelled" }, "Component abort round-trip");
        Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(new MasComponentResultFrame
            { Id = CommandId, ExecutionId = executionId, Name = Name, Ok = false, Error = "校验失败" })) is MasComponentResultFrame
            { Ok: false, Error: "校验失败" }, "Component result round-trip");

        RequireThrows<ArgumentException>(() => CreateUpload(executionId, "mas-runtime/../evil", hash, 16, (_, _) => Task.FromResult(true), _ => { }), "Invalid component name accepted");
        RequireThrows<ArgumentException>(() => CreateUpload(executionId, "Auto-Mas-BetterGI", hash, 16, (_, _) => Task.FromResult(true), _ => { }), "Uppercase component name accepted");
        RequireThrows<ArgumentException>(() => CreateUpload(executionId, Name, hash.ToUpperInvariant(), 16, (_, _) => Task.FromResult(true), _ => { }), "Uppercase component hash accepted");
        RequireThrows<ArgumentException>(() => CreateUpload(executionId, Name, hash, 0, (_, _) => Task.FromResult(true), _ => { }), "Zero component size accepted");
        RequireThrows<ArgumentException>(() => CreateUpload("not-an-execution", Name, hash, 16, (_, _) => Task.FromResult(true), _ => { }), "Invalid execution id accepted");

        await CheckBeginAndWindowAsync(executionId, hash);
        await CheckFailureAndCancelAsync(executionId, hash);
        await CheckSizeMismatchAsync(executionId, hash);
        Console.WriteLine("MAS component transport checks passed.");
    }

    private static async Task CheckBeginAndWindowAsync(string executionId, string hash)
    {
        var frames = new List<AgentFrame>();
        var released = 0;
        var chunkBytes = AgentProtocol.MasChunkBytes;
        var payload = new byte[chunkBytes * 6 + 17];
        for (int index = 0; index < payload.Length; ++index) payload[index] = (byte)(index * 31);
        AgentMasAssetUpload? upload = null;
        upload = CreateUpload(executionId, Name, hash, payload.Length,
            (frame, _) =>
            {
                lock (frames) frames.Add(frame);
                if (frame is MasComponentDataFrame data)
                {
                    if (data.Seq > AgentProtocol.MasWindow)
                    {
                        Require(upload!.TryAcceptAck(new MasComponentAckFrame
                        {
                            Id = CommandId, ExecutionId = executionId, Name = Name, Seq = data.Seq,
                        }, out var ackError), "Component ack rejected: " + ackError);
                        if (data.Seq == 6)
                        {
                            Require(upload!.TryAcceptResult(new MasComponentResultFrame
                            {
                                Id = CommandId, ExecutionId = executionId, Name = Name, Ok = true,
                            }, out var resultError), "Component result rejected: " + resultError);
                        }
                    }
                }
                return Task.FromResult(true);
            },
            _ => Interlocked.Increment(ref released));
        await upload.SendBeginAsync(CancellationToken.None);
        Require(frames.Count == 1 && frames[0] is MasComponentBeginFrame begin &&
            begin.ExecutionId == executionId && begin.Name == Name && begin.Hash == hash &&
            begin.Bytes == payload.Length && begin.Id == CommandId, "Component begin frame");
        var uploadTask = upload.UploadAsync(new MemoryStream(payload), CancellationToken.None);
        await WaitUntil(() => frames.Count(frame => frame is MasComponentDataFrame) >= AgentProtocol.MasWindow, "Initial component window");
        var dataBeforeAck = frames.OfType<MasComponentDataFrame>().ToList();
        Require(dataBeforeAck.Count == AgentProtocol.MasWindow &&
            dataBeforeAck.Select((frame, index) => frame.Seq == index + 1 && frame.Name == Name &&
                frame.ExecutionId == executionId && frame.Id == CommandId).All(ok => ok), "Component window sequence");
        Require(!uploadTask.IsCompleted, "Upload advanced beyond window without ack");
        Require(upload.TryAcceptAck(new MasComponentAckFrame
        {
            Id = CommandId, ExecutionId = executionId, Name = Name, Seq = 2,
        }, out var cumulativeError), "Cumulative component ack: " + cumulativeError);
        await uploadTask.WaitAsync(TimeSpan.FromSeconds(3));
        var chunks = frames.OfType<MasComponentDataFrame>().ToList();
        Require(chunks.Count == 7 && chunks.Select((frame, index) => frame.Seq == index + 1).All(ok => ok),
            "Component chunk count after cumulative ack");
        var assembled = new List<byte>();
        foreach (var chunk in chunks) assembled.AddRange(Convert.FromBase64String(chunk.Data));
        Require(assembled.SequenceEqual(payload), "Component payload reassembly");
        upload.CancelFromServer("cleanup", notifyPeer: true);
        RequireVolatile(Volatile.Read(ref released) == 1, "Upload release exactly once");
        Require(!frames.OfType<MasComponentAbortFrame>().Any(), "Completed upload sent abort");
    }

    private static async Task CheckFailureAndCancelAsync(string executionId, string hash)
    {
        var frames = new List<AgentFrame>();
        var released = 0;
        var upload = CreateUpload(executionId, Name, hash, 16,
            (frame, _) =>
            {
                lock (frames) frames.Add(frame);
                return Task.FromResult(true);
            },
            _ => Interlocked.Increment(ref released));
        await upload.SendBeginAsync(CancellationToken.None);
        Require(!upload.TryAcceptAck(new MasComponentAckFrame
        {
            Id = CommandId, ExecutionId = executionId, Name = Name, Seq = 5,
        }, out var error) && error.Contains("确认序号无效"), "Ack beyond sent must fail");
        await WaitUntil(() => frames.OfType<MasComponentAbortFrame>().Any(), "Protocol error abort");
        var abort = frames.OfType<MasComponentAbortFrame>().Single();
        Require(abort.Reason == "protocol-error" && abort.ExecutionId == executionId && abort.Name == Name,
            "Protocol error abort binding");
        RequireVolatile(Volatile.Read(ref released) == 1, "Faulted upload release exactly once");

        var cancelFrames = new List<AgentFrame>();
        var cancelReleased = 0;
        var blocked = CreateUpload(executionId, "mas-runtime", hash, 16,
            (frame, _) =>
            {
                lock (cancelFrames) cancelFrames.Add(frame);
                return Task.FromResult(true);
            },
            _ => Interlocked.Increment(ref cancelReleased));
        await blocked.SendBeginAsync(CancellationToken.None);
        var uploadTask = blocked.UploadAsync(new MemoryStream(new byte[16]), CancellationToken.None);
        await WaitUntil(() => cancelFrames.OfType<MasComponentDataFrame>().Any(), "Component data sent");
        await WaitUntil(() => !uploadTask.IsCompleted, "Upload waits for result");
        blocked.CancelFromServer("round-ended", notifyPeer: true);
        await RequireCancelledAsync(uploadTask, "Cancelled component upload");
        await WaitUntil(() => cancelFrames.OfType<MasComponentAbortFrame>().Any(), "Cancelled upload abort");
        Require(cancelFrames.OfType<MasComponentAbortFrame>().Single().Reason == "round-ended", "Abort reason");
        RequireVolatile(Volatile.Read(ref cancelReleased) == 1, "Cancelled upload release exactly once");

        var failedFrames = new List<AgentFrame>();
        AgentMasAssetUpload? faulty = null;
        faulty = CreateUpload(executionId, Name, hash, 16,
            (frame, _) =>
            {
                lock (failedFrames) failedFrames.Add(frame);
                if (frame is MasComponentDataFrame)
                    faulty!.TryAcceptResult(new MasComponentResultFrame
                    {
                        Id = CommandId, ExecutionId = executionId, Name = Name, Ok = false, Error = "目标校验失败",
                    }, out var resultError);
                return Task.FromResult(true);
            },
            _ => { });
        await faulty.SendBeginAsync(CancellationToken.None);
        await RequireMessageAsync(() => faulty.UploadAsync(new MemoryStream(new byte[16]), CancellationToken.None),
            "目标校验失败", "Failed component result");
    }

    private static async Task CheckSizeMismatchAsync(string executionId, string hash)
    {
        var frames = new List<AgentFrame>();
        var released = 0;
        var upload = CreateUpload(executionId, Name, hash, 8,
            (frame, _) =>
            {
                lock (frames) frames.Add(frame);
                return Task.FromResult(true);
            },
            _ => Interlocked.Increment(ref released));
        await upload.SendBeginAsync(CancellationToken.None);
        await RequireExceptionAsync<InvalidDataException>(() =>
            upload.UploadAsync(new MemoryStream(new byte[16]), CancellationToken.None), "Oversized component payload");
        await WaitUntil(() => frames.OfType<MasComponentAbortFrame>().Any(), "Size mismatch abort");
        RequireVolatile(Volatile.Read(ref released) == 1, "Size mismatch release exactly once");

        var sendFalse = CreateUpload(executionId, Name, hash, 8, (_, _) => Task.FromResult(false), _ => { });
        await RequireExceptionAsync<IOException>(() => sendFalse.SendBeginAsync(CancellationToken.None), "Rejected begin frame");
    }

    private static AgentMasAssetUpload CreateUpload(string executionId, string name, string hash, long bytes,
        Func<AgentFrame, CancellationToken, Task<bool>> sendAsync, Action<AgentMasAssetUpload> release) =>
        new(Generation, CommandId, executionId, Sid, name, hash, bytes, sendAsync, release);

    private static async Task WaitUntil(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new InvalidOperationException(message);
            await Task.Delay(10);
        }
    }

    private static async Task RequireExceptionAsync<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        catch (Exception error) { throw new InvalidOperationException($"{message}: {error.GetType().Name}"); }
        throw new InvalidOperationException(message);
    }

    private static async Task RequireCancelledAsync(Task task, string message)
    {
        try { await task; }
        catch (OperationCanceledException) { return; }
        catch (IOException) { return; }
        catch (Exception error) { throw new InvalidOperationException($"{message}: {error.GetType().Name}"); }
        throw new InvalidOperationException(message);
    }

    private static async Task RequireMessageAsync(Func<Task> action, string fragment, string message)
    {
        try { await action(); }
        catch (Exception error) when (error.Message.Contains(fragment, StringComparison.Ordinal)) { return; }
        catch (Exception error) { throw new InvalidOperationException($"{message}: {error.GetType().Name}"); }
        throw new InvalidOperationException(message);
    }

    private static void RequireThrows<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        catch (Exception error) { throw new InvalidOperationException($"{message}: {error.GetType().Name}"); }
        throw new InvalidOperationException(message);
    }

    private static void RequireVolatile(bool valid, string message) => Require(valid, message);

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
