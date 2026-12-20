using Yomori.Models;
using Yomori.Services;

static class MasRemoteTransportChecks
{
    private const string Sid = "S-1-5-21-3623811015-3361044348-30300820-1013";
    private const string CommandId = "cmd-mas-1";
    private const string Generation = "generation-1";

    public static async Task Run()
    {
        var executionId = MasRemoteTransport.NewExecutionId();
        Require(MasRemoteTransport.IsExecutionId(executionId), "Execution id shape");
        Require(MasRemoteTransport.IsAccountSid(Sid) && !MasRemoteTransport.IsAccountSid("S-2-5-21-1") &&
            !MasRemoteTransport.IsAccountSid("s-1-5-21-1") && !MasRemoteTransport.IsAccountSid(""), "Account SID validation");

        var runtimeHash = new string('a', 64);
        var pluginHash = new string('b', 64);
        var arguments = MasRemoteTransport.BuildRemoteArguments(
            "auto-mas-bettergi-adapter", "bettergi_adapter", runtimeHash, pluginHash, executionId);
        var tokens = arguments.Split(' ');
        Require(tokens.Length == 11 && tokens[0] == "--mas-remote" && tokens[2] == "auto-mas-bettergi-adapter" &&
            tokens[4] == "bettergi_adapter" && tokens[6] == runtimeHash && tokens[8] == pluginHash &&
            tokens[10] == executionId, "Remote MAS launch descriptor");
        RequireThrows(() => MasRemoteTransport.BuildRemoteArguments(
            "auto-mas-bettergi-adapter", "bettergi adapter", runtimeHash, pluginHash, executionId), "Module whitespace");
        RequireThrows(() => MasRemoteTransport.BuildRemoteArguments(
            "auto-mas-bettergi-adapter", "bettergi_adapter", runtimeHash.ToUpperInvariant(), pluginHash, executionId), "Digest case");

        var source = new TaskConfig
        {
            MasProfileJson = "encrypted-profile",
            ScriptPath = @"C:\secret\profile.json",
            UseArgs = false,
            Args = "old-args",
            WaitMode = "Normal",
        };
        var prepared = MasRemoteTransport.PrepareRemoteTask(
            source, "auto-mas-bettergi-adapter", "bettergi_adapter", runtimeHash, pluginHash, executionId);
        Require(prepared.MasProfileJson is null && prepared.ScriptPath.Length == 0 && prepared.UseArgs &&
            prepared.Args == arguments && prepared.WaitMode == "DirectProcess", "Remote task preparation");
        Require(source.MasProfileJson == "encrypted-profile" && source.Args == "old-args" &&
            source.WaitMode == "Normal", "Source task mutated");

        var hello = AgentProtocol.Serialize(new HelloFrame { MasExecutor = 2, AccountSid = Sid });
        Require(hello.Contains("\"masExecutor\":2") && hello.Contains("\"accountSid\":\"" + Sid + "\""), "Hello MAS fields");
        Require(AgentProtocol.Deserialize(hello) is HelloFrame { MasExecutor: 2 } parsedHello && parsedHello.AccountSid == Sid,
            "Hello MAS round-trip");

        var dataLine = AgentProtocol.Serialize(new MasDataFrame
        {
            Id = CommandId, ExecutionId = executionId, Seq = 2, Data = "AQID",
        });
        Require(dataLine == "{\"type\":\"mas_data\",\"id\":\"" + CommandId + "\",\"executionId\":\"" + executionId +
            "\",\"seq\":2,\"data\":\"AQID\"}", "MAS data wire shape");
        Require(AgentProtocol.Deserialize(dataLine) is MasDataFrame { Seq: 2, Data: "AQID" } data, "MAS data round-trip");
        var ackLine = AgentProtocol.Serialize(new MasAckFrame { Id = CommandId, ExecutionId = executionId, Seq = 2 });
        Require(AgentProtocol.Deserialize(ackLine) is MasAckFrame { Seq: 2 }, "MAS ack round-trip");
        var readyLine = AgentProtocol.Serialize(new MasReadyFrame { Id = CommandId, ExecutionId = executionId, Pid = 42 });
        Require(AgentProtocol.Deserialize(readyLine) is MasReadyFrame { Pid: 42 }, "MAS ready round-trip");
        var closedLine = AgentProtocol.Serialize(new MasClosedFrame
        {
            Id = CommandId, ExecutionId = executionId, Reason = "eof",
        });
        Require(AgentProtocol.Deserialize(closedLine) is MasClosedFrame { Reason: "eof" }, "MAS closed round-trip");

        await CheckBoundedStreamAsync(executionId);
        await CheckInboundSequenceAsync(executionId);
        await CheckCancellationAndCompletionAsync(executionId);
        Console.WriteLine("MAS remote transport checks passed.");
    }

    private static async Task CheckBoundedStreamAsync(string executionId)
    {
        var sent = new List<MasDataFrame>();
        var released = 0;
        using var stream = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, _) =>
            {
                if (frame is MasDataFrame data) lock (sent) sent.Add(data);
                return Task.FromResult(true);
            },
            _ => Interlocked.Increment(ref released));

        var payload = new byte[AgentProtocol.MasChunkBytes * 5];
        Array.Fill(payload, (byte)7);
        using var stalled = new CancellationTokenSource();
        _ = stream.WriteAsync(payload, stalled.Token);
        Require(sent.Count == AgentProtocol.MasWindow, "Window allowed too many in-flight chunks");
        Require(!stream.TryAcceptAck(new MasAckFrame { ExecutionId = executionId, Seq = 0 }, out _), "Zero ack accepted");
        Require(!stream.TryAcceptAck(new MasAckFrame { ExecutionId = executionId, Seq = 99 }, out _), "Ack beyond sent accepted");
        Require(released == 1, "Faulted stream was not released");
        stalled.Cancel();

        var cleanSent = new List<MasDataFrame>();
        using var clean = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, _) =>
            {
                if (frame is MasDataFrame data) lock (cleanSent) cleanSent.Add(data);
                return Task.FromResult(true);
            },
            _ => { });
        var cleanPayload = new byte[AgentProtocol.MasChunkBytes * 5];
        var cleanWrite = clean.WriteAsync(cleanPayload, CancellationToken.None);
        Require(cleanSent.Count == AgentProtocol.MasWindow, "Initial window size");
        Require(clean.TryAcceptAck(new MasAckFrame { ExecutionId = executionId, Seq = 1 }, out var ackError),
            "Cumulative ack rejected: " + ackError);
        await cleanWrite.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Require(cleanSent.Count == 5 && cleanSent.Select((frame, index) => frame.Seq == index + 1).All(ok => ok),
            "Chunk sequence after ack");
        Require(clean.TryAcceptAck(new MasAckFrame { ExecutionId = executionId, Seq = 3 }, out _), "Second ack");
        Require(!clean.TryAcceptAck(new MasAckFrame { ExecutionId = executionId, Seq = 3 }, out var duplicateError),
            "Duplicate ack accepted");
        Require(duplicateError.Contains("MAS 确认序号无效"), "Duplicate ack error text");
        Require(!clean.TryAcceptAck(new MasAckFrame { ExecutionId = executionId, Seq = 7 }, out _),
            "Backwards or beyond ack accepted");
    }

    private static async Task CheckInboundSequenceAsync(string executionId)
    {
        var sendClosed = 0;
        var acks = new List<MasAckFrame>();
        using var inbound = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, _) =>
            {
                if (frame is MasClosedFrame) Interlocked.Increment(ref sendClosed);
                if (frame is MasAckFrame ack) lock (acks) acks.Add(ack);
                return Task.FromResult(true);
            },
            _ => { });
        Require(inbound.TryAcceptData(new MasDataFrame
        {
            ExecutionId = executionId, Seq = 1, Data = Convert.ToBase64String(new byte[] { 1, 2, 3 }),
        }, out var firstError), "First inbound chunk rejected: " + firstError);
        Require(inbound.TryAcceptData(new MasDataFrame
        {
            ExecutionId = executionId, Seq = 2, Data = Convert.ToBase64String(new byte[] { 4, 5 }),
        }, out var secondError), "Second inbound chunk rejected: " + secondError);
        Require(acks.Count == 0, "Inbound chunk acknowledged before the host read it");
        var buffer = new byte[8];
        Require(await inbound.ReadAsync(buffer) == 3 && buffer[0] == 1 && buffer[2] == 3, "First inbound read");
        Require(acks.Count == 1 && acks[0].Seq == 1 && acks[0].Id == CommandId && acks[0].ExecutionId == executionId,
            "First inbound ack after host read");
        Require(await inbound.ReadAsync(buffer.AsMemory(0, 1)) == 1 && buffer[0] == 4, "Chunk split first read");
        Require(acks.Count == 2 && acks[1].Seq == 2, "Second inbound ack after host read");
        Require(await inbound.ReadAsync(buffer.AsMemory(0, 1)) == 1 && buffer[0] == 5, "Remaining chunk read");
        Require(acks.Count == 2, "Split chunk was acknowledged twice");
        inbound.OnPeerClosed("eof");
        Require(await inbound.ReadAsync(buffer) == 0, "Peer close did not return EOF");

        using var gap = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (_, _) => Task.FromResult(true), _ => { });
        Require(!gap.TryAcceptData(new MasDataFrame
        {
            ExecutionId = executionId, Seq = 2, Data = Convert.ToBase64String(new byte[] { 1 }),
        }, out var gapError), "Out-of-order inbound sequence accepted");
        Require(gapError.Contains("期望 1"), "Out-of-order error text");
        Require(!gap.TryAcceptData(new MasDataFrame
        {
            ExecutionId = executionId, Seq = 1, Data = Convert.ToBase64String(new byte[] { 1 }),
        }, out _), "Faulted inbound stream accepted data");

        using var empty = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (_, _) => Task.FromResult(true), _ => { });
        Require(!empty.TryAcceptData(new MasDataFrame { ExecutionId = executionId, Seq = 1, Data = "" },
            out var emptyError), "Empty inbound chunk accepted");
        Require(emptyError.Contains("长度无效"), "Empty inbound error text");
        RequireVolatile(sendClosed == 0, "Inbound validation sent a close frame unexpectedly");
    }

    private static async Task CheckCancellationAndCompletionAsync(string executionId)
    {
        var closedSignal = new TaskCompletionSource<MasClosedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, _) =>
            {
                if (frame is MasClosedFrame closed) closedSignal.TrySetResult(closed);
                return Task.FromResult(true);
            },
            _ => { });
        cancelled.CancelFromServer("round-ended", notifyPeer: true);
        var closed = await closedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Require(closed.Id == CommandId && closed.ExecutionId == executionId && closed.Reason == "round-ended",
            "Close frame binding");
        await RequireIOExceptionAsync(() => cancelled.ReadAsync(new byte[1]).AsTask(), "Cancelled stream read");

        var closeCount = 0;
        var completed = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, _) =>
            {
                if (frame is MasClosedFrame) Interlocked.Increment(ref closeCount);
                return Task.FromResult(true);
            },
            _ => { });
        completed.MarkCompleted();
        completed.Dispose();
        await RequireIOExceptionAsync(() => completed.WriteAsync(new byte[1]).AsTask(), "Write after completion");
        RequireVolatile(closeCount == 0, "Completed stream sent a close frame");
    }

    private static async Task RequireIOExceptionAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (IOException) { return; }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException(message);
    }

    private static void RequireThrows(Action action, string message)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException(message);
    }

    private static void RequireVolatile(bool valid, string message) => Require(valid, message);

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
