using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Yomori.Services;

static class MasRemoteDownloadChecks
{
    private const string Sid = "S-1-5-21-3623811015-3361044348-30300820-1013";
    private const string CommandId = "cmd-mas-1";
    private const string Generation = "generation-1";

    public static async Task Run()
    {
        CheckWireAndValidation();
        var root = Path.Combine(Path.GetTempPath(), "yomori-mas-download-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var payload = new byte[AgentProtocol.MasChunkBytes * 5 + 17];
            for (var index = 0; index < payload.Length; ++index) payload[index] = (byte)(index * 29);
            var source = Path.Combine(root, "package.bin");
            await File.WriteAllBytesAsync(source, payload);
            var hash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            var snapshot = Snapshot(source);
            await CheckProjectionAndReuseAsync(root, source, payload, hash, snapshot);
            await CheckFailureAndDisconnectAsync(root, source, payload, hash, snapshot);
            await CheckNoProgressTimeoutAsync(source, snapshot);
            await CheckAckResetsProgressTimeoutAsync(root, source, snapshot);
            await CheckEarlySuccessRejectedAsync(snapshot);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine("MAS remote download checks passed.");
    }

    private static void CheckWireAndValidation()
    {
        var executionId = MasRemoteTransport.NewExecutionId();
        var hash = new string('b', 64);
        var begin = new MasDownloadBeginFrame
        {
            Id = CommandId, ExecutionId = executionId, TransferId = executionId, AccountSid = Sid,
            Name = "package.bin", Hash = hash, Bytes = 1234,
        };
        var beginLine = AgentProtocol.Serialize(begin);
        Require(beginLine.Contains("\"type\":\"mas_download_begin\"") &&
                beginLine.Contains("\"transferId\":\"" + executionId + "\"") &&
                beginLine.Contains("\"accountSid\":\"" + Sid + "\"") &&
                beginLine.Contains("\"bytes\":1234"), "Download begin wire shape");
        Require(AgentProtocol.Deserialize(beginLine) is MasDownloadBeginFrame parsedBegin &&
                parsedBegin.TransferId == executionId && parsedBegin.Bytes == 1234, "Download begin round-trip");
        var data = new MasDownloadDataFrame
        {
            Id = CommandId, ExecutionId = executionId, TransferId = executionId, Seq = 2, Data = "AQID",
        };
        Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(data)) is MasDownloadDataFrame { Seq: 2, Data: "AQID" },
            "Download data round-trip");
        var ack = new MasDownloadAckFrame { Id = CommandId, ExecutionId = executionId, TransferId = executionId, Seq = 2 };
        Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(ack)) is MasDownloadAckFrame { Seq: 2 },
            "Download ack round-trip");
        var abort = new MasDownloadAbortFrame { Id = CommandId, ExecutionId = executionId, TransferId = executionId, Reason = "cancelled" };
        Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(abort)) is MasDownloadAbortFrame { Reason: "cancelled" },
            "Download abort round-trip");
        var result = new MasDownloadResultFrame { Id = CommandId, ExecutionId = executionId, TransferId = executionId, Ok = true, Path = @"C:\safe\package.bin" };
        Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(result)) is MasDownloadResultFrame { Ok: true } parsedResult &&
                parsedResult.Path == @"C:\safe\package.bin", "Download result round-trip");

        foreach (var good in new[] { "package", "mod-1.2.3.zip", "auto-mas-main" })
            Require(MasRemoteDownloads.IsSafeFileName(good), "Safe filename rejected: " + good);
        foreach (var bad in new[] { "", "../evil", "a/b", "a\\b", ".hidden", "CON", "nul.txt", "COM1", "lpt9.log",
                     "bad name", "a.", "a\u0001b", new string('a', 97) })
            Require(!MasRemoteDownloads.IsSafeFileName(bad), "Unsafe filename accepted: " + bad.Replace("\u0001", "\\u0001"));
        Require(MasRemoteDownloads.IsValidTargetPath(@"C:\Users\target\AppData\Local\Yomori\MAS\downloads\remote\package.bin"),
            "Absolute target path rejected");
        Require(!MasRemoteDownloads.IsValidTargetPath(@"relative\package.bin") &&
                !MasRemoteDownloads.IsValidTargetPath("C:\\bad\\" + '\n' + "name"), "Unsafe target path accepted");
    }

    private static async Task CheckProjectionAndReuseAsync(string root, string source, byte[] payload, string hash,
        JsonObject snapshot)
    {
        var executionId = MasRemoteTransport.NewExecutionId();
        var target = Path.Combine(root, "target-package.bin");
        var expectedChunks = (payload.Length + AgentProtocol.MasChunkBytes - 1) / AgentProtocol.MasChunkBytes;
        var frames = new List<AgentFrame>();
        var chunks = new List<byte>();
        string? transferId = null;
        var dataCount = 0;
        var duplicateResultRejected = false;
        AgentMasDuplexStream? stream = null;
        stream = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, _) =>
            {
                lock (frames) frames.Add(frame);
                if (frame is MasDownloadBeginFrame begin)
                {
                    transferId = begin.TransferId;
                    Require(begin.Bytes == payload.Length && begin.Hash == hash && begin.Name == "package.bin" &&
                            begin.ExecutionId == executionId && begin.Id == CommandId && begin.AccountSid == Sid,
                        "Download begin binding");
                }
                else if (frame is MasDownloadDataFrame data)
                {
                    Require(data.TransferId == transferId && data.ExecutionId == executionId && data.Id == CommandId,
                        "Download data binding");
                    var bytes = Convert.FromBase64String(data.Data);
                    lock (chunks) chunks.AddRange(bytes);
                    ++dataCount;
                    Require(stream!.TryAcceptDownloadAck(new MasDownloadAckFrame
                    {
                        Id = data.Id, ExecutionId = data.ExecutionId, TransferId = data.TransferId, Seq = data.Seq,
                    }, out var ackError), "Download ack rejected: " + ackError);
                    if (dataCount == expectedChunks)
                    {
                        Require(stream.TryAcceptDownloadResult(new MasDownloadResultFrame
                        {
                            Id = CommandId, ExecutionId = executionId, TransferId = data.TransferId,
                            Ok = true, Path = target,
                        }, out var resultError), "Download result rejected: " + resultError);
                        duplicateResultRejected = !stream.TryAcceptDownloadResult(new MasDownloadResultFrame
                        {
                            Id = CommandId, ExecutionId = executionId, TransferId = data.TransferId,
                            Ok = true, Path = target,
                        }, out var duplicateError) && duplicateError.Contains("重复", StringComparison.Ordinal);
                    }
                }
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);

        var projected = await MasRemoteDownloads.ProjectAsync(stream, snapshot, CancellationToken.None);
        Require((string?)projected["path"] == target && (string?)snapshot["path"] == source,
            "Projected path or source snapshot mutated");
        Require(CopyList(chunks).SequenceEqual(payload), "Projected payload reassembly");
        Require(dataCount == expectedChunks && CopyList(frames).OfType<MasDownloadBeginFrame>().Count() == 1,
            "Projected chunk count");
        Require(duplicateResultRejected, "Duplicate download result was accepted");
        var framesAfterFirst = CopyList(frames).Count;

        var reused = await MasRemoteDownloads.ProjectOnStreamAsync(stream, snapshot, CancellationToken.None);
        Require((string?)reused["path"] == target && CopyList(frames).Count == framesAfterFirst &&
                dataCount == expectedChunks,
            "Same execution generation was transferred twice");

        var secondState = (JsonObject)snapshot.DeepClone();
        secondState["state"] = "failed";
        secondState["path"] = source;
        var second = await MasRemoteDownloads.ProjectOnStreamAsync(stream, secondState, CancellationToken.None);
        Require((string?)second["state"] == "failed" && (string?)second["path"] == source &&
                CopyList(frames).Count == framesAfterFirst,
            "Non-successful snapshot was modified or transferred");

        var oldExecution = MasRemoteTransport.NewExecutionId();
        using var oldStream = new AgentMasDuplexStream(Generation, CommandId, oldExecution, Sid,
            (_, _) => Task.FromResult(true), _ => { }, masExecutor: 2);
        await RequireExceptionAsync<NotSupportedException>(
            () => MasRemoteDownloads.ProjectOnStreamAsync(oldStream, snapshot, CancellationToken.None),
            "Old MAS executor accepted downloads");
        var unconfirmed = (JsonObject)snapshot.DeepClone();
        unconfirmed["writer_unconfirmed"] = true;
        await RequireExceptionAsync<InvalidOperationException>(
            () => MasRemoteDownloads.ProjectOnStreamAsync(stream, unconfirmed, CancellationToken.None),
            "Unconfirmed writer download was accepted");

        var otherExecution = MasRemoteTransport.NewExecutionId();
        var otherFrames = new List<AgentFrame>();
        var otherChunks = 0;
        AgentMasDuplexStream? otherStream = null;
        otherStream = new AgentMasDuplexStream(Generation, CommandId, otherExecution, Sid,
            (frame, cancellationToken) =>
            {
                lock (otherFrames) otherFrames.Add(frame);
                if (frame is MasDownloadDataFrame data)
                {
                    ++otherChunks;
                    otherStream!.TryAcceptDownloadAck(new MasDownloadAckFrame
                    {
                        Id = data.Id, ExecutionId = data.ExecutionId, TransferId = data.TransferId, Seq = data.Seq,
                    }, out _);
                    if (otherChunks == expectedChunks)
                    {
                        otherStream.TryAcceptDownloadResult(new MasDownloadResultFrame
                        {
                            Id = CommandId, ExecutionId = otherExecution, TransferId = data.TransferId,
                            Ok = true, Path = target,
                        }, out _);
                    }
                }
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);
        var other = await MasRemoteDownloads.ProjectOnStreamAsync(otherStream, snapshot, CancellationToken.None);
        Require((string?)other["path"] == target &&
                CopyList(otherFrames).OfType<MasDownloadBeginFrame>().Count() == 1,
            "New execution did not transfer its own download result");
        otherStream.Dispose();
        stream.Dispose();
    }

    private static async Task CheckFailureAndDisconnectAsync(string root, string source, byte[] payload, string hash,
        JsonObject snapshot)
    {
        var executionId = MasRemoteTransport.NewExecutionId();
        var expectedChunks = (payload.Length + AgentProtocol.MasChunkBytes - 1) / AgentProtocol.MasChunkBytes;
        var frames = new List<AgentFrame>();
        var chunks = 0;
        AgentMasDuplexStream? failedStream = null;
        failedStream = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, cancellationToken) =>
            {
                lock (frames) frames.Add(frame);
                if (frame is MasDownloadDataFrame data)
                {
                    ++chunks;
                    Require(failedStream!.TryAcceptDownloadAck(new MasDownloadAckFrame
                    {
                        Id = data.Id, ExecutionId = data.ExecutionId, TransferId = data.TransferId, Seq = data.Seq,
                    }, out _), "Failure test ack rejected");
                    if (chunks == expectedChunks)
                    {
                        Require(failedStream.TryAcceptDownloadResult(new MasDownloadResultFrame
                        {
                            Id = CommandId, ExecutionId = executionId, TransferId = data.TransferId,
                            Ok = false, Error = "目标写入失败",
                        }, out _), "Failure result rejected");
                    }
                }
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);
        await RequireExceptionAsync<IOException>(
            () => MasRemoteDownloads.ProjectOnStreamAsync(failedStream, snapshot, CancellationToken.None),
            "Target download failure was not propagated");
        await WaitUntil(() => CopyList(frames).OfType<MasDownloadAbortFrame>().Any(),
            "Failed download did not send abort");
        failedStream.Dispose();

        var duplicateExecution = MasRemoteTransport.NewExecutionId();
        var duplicateFrames = new List<AgentFrame>();
        var duplicateChunks = 0;
        AgentMasDuplexStream? duplicateStream = null;
        duplicateStream = new AgentMasDuplexStream(Generation, CommandId, duplicateExecution, Sid,
            (frame, cancellationToken) =>
            {
                lock (duplicateFrames) duplicateFrames.Add(frame);
                if (frame is MasDownloadDataFrame data)
                {
                    ++duplicateChunks;
                    Require(duplicateStream!.TryAcceptDownloadAck(new MasDownloadAckFrame
                    {
                        Id = data.Id, ExecutionId = data.ExecutionId, TransferId = data.TransferId, Seq = data.Seq,
                    }, out _), "Duplicate ack first acceptance");
                    if (duplicateChunks == 1)
                        Require(!duplicateStream.TryAcceptDownloadAck(new MasDownloadAckFrame
                        {
                            Id = data.Id, ExecutionId = data.ExecutionId, TransferId = data.TransferId, Seq = data.Seq,
                        }, out var duplicateAckError) && duplicateAckError.Contains("确认序号无效", StringComparison.Ordinal),
                            "Duplicate download ack was accepted");
                }
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);
        await RequireExceptionAsync<InvalidDataException>(
            () => MasRemoteDownloads.ProjectOnStreamAsync(duplicateStream, snapshot, CancellationToken.None),
            "Duplicate download ack did not fault the transfer");
        await WaitUntil(() => CopyList(duplicateFrames).OfType<MasDownloadAbortFrame>().Any(),
            "Duplicate ack did not send abort");
        duplicateStream.Dispose();

        var danglingExecution = MasRemoteTransport.NewExecutionId();
        var danglingFrames = new List<AgentFrame>();
        using var danglingStream = new AgentMasDuplexStream(Generation, CommandId, danglingExecution, Sid,
            (frame, _) =>
            {
                lock (danglingFrames) danglingFrames.Add(frame);
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);
        var pending = MasRemoteDownloads.ProjectOnStreamAsync(danglingStream, snapshot, CancellationToken.None);
        await WaitUntil(() => CopyList(danglingFrames).OfType<MasDownloadDataFrame>().Count() >= AgentProtocol.MasWindow,
            "Download did not fill its send window");
        danglingStream.CancelFromServer("disconnect", notifyPeer: false);
        await RequireIOExceptionOrCanceledAsync(pending, "Disconnect did not cancel download");
        Require(CopyList(danglingFrames).OfType<MasDownloadBeginFrame>().Count() == 1,
            "Cancelled download lost begin frame");
    }

    private static async Task CheckNoProgressTimeoutAsync(string source, JsonObject snapshot)
    {
        var expectedChunks = ExpectedChunks(source);
        var executionId = MasRemoteTransport.NewExecutionId();
        var frames = new List<AgentFrame>();
        using (var stream = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, _) =>
            {
                lock (frames) frames.Add(frame);
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3))
        {
            var pending = MasRemoteDownloads.ProjectOnStreamAsync(stream, snapshot, CancellationToken.None,
                TimeSpan.FromMilliseconds(500));
            await RequireExceptionAsync<TimeoutException>(() => pending, "Stalled download did not time out");
            Require(CopyList(frames).OfType<MasDownloadDataFrame>().Count() == AgentProtocol.MasWindow,
                "Timeout occurred before the send window filled");
            await WaitUntil(() => CopyList(frames).OfType<MasDownloadAbortFrame>()
                    .Any(f => f.Reason == "progress-timeout"),
                "Stalled window did not send progress abort");
        }

        var ackedExecution = MasRemoteTransport.NewExecutionId();
        var ackedFrames = new List<AgentFrame>();
        AgentMasDuplexStream? ackedStream = null;
        using var noResultStream = new AgentMasDuplexStream(Generation, CommandId, ackedExecution, Sid,
            (frame, _) =>
            {
                lock (ackedFrames) ackedFrames.Add(frame);
                if (frame is MasDownloadDataFrame data)
                {
                    Require(ackedStream!.TryAcceptDownloadAck(new MasDownloadAckFrame
                    {
                        Id = data.Id, ExecutionId = data.ExecutionId, TransferId = data.TransferId, Seq = data.Seq,
                    }, out var ackError), "No-result download ack rejected: " + ackError);
                }
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);
        ackedStream = noResultStream;
        await RequireExceptionAsync<TimeoutException>(
            () => MasRemoteDownloads.ProjectOnStreamAsync(noResultStream, snapshot, CancellationToken.None,
                TimeSpan.FromMilliseconds(500)),
            "Download without a terminal result did not time out");
        Require(CopyList(ackedFrames).OfType<MasDownloadDataFrame>().Count() == expectedChunks,
            "No-result test did not send every chunk");
        await WaitUntil(() => CopyList(ackedFrames).OfType<MasDownloadAbortFrame>()
                .Any(f => f.Reason == "progress-timeout"),
            "Missing terminal result did not send progress abort");

        var cancelExecution = MasRemoteTransport.NewExecutionId();
        var cancelFrames = new List<AgentFrame>();
        using var cancelStream = new AgentMasDuplexStream(Generation, CommandId, cancelExecution, Sid,
            (frame, _) =>
            {
                lock (cancelFrames) cancelFrames.Add(frame);
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);
        using var external = new CancellationTokenSource();
        var cancelPending = MasRemoteDownloads.ProjectOnStreamAsync(cancelStream, snapshot, external.Token,
            TimeSpan.FromSeconds(5));
        await WaitUntil(() => CopyList(cancelFrames).OfType<MasDownloadDataFrame>().Count() >= AgentProtocol.MasWindow,
            "External cancellation test did not fill its send window");
        external.Cancel();
        await RequireExceptionAsync<OperationCanceledException>(() => cancelPending,
            "External cancellation was not distinguished from progress timeout");
        await WaitUntil(() => CopyList(cancelFrames).OfType<MasDownloadAbortFrame>()
                .Any(f => f.Reason == "cancelled"),
            "External cancellation did not send its own abort reason");
    }

    private static async Task CheckAckResetsProgressTimeoutAsync(string root, string source, JsonObject snapshot)
    {
        var executionId = MasRemoteTransport.NewExecutionId();
        var expectedChunks = ExpectedChunks(source);
        var target = Path.Combine(root, "acked-package.bin");
        var errors = new List<string>();
        var chainGate = new object();
        Task ackChain = Task.CompletedTask;
        AgentMasDuplexStream? stream = null;

        Task WaitAndAckAsync(Task previous, MasDownloadDataFrame data) => Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try
            {
                var resetStream = stream!;
                await Task.Delay(100).ConfigureAwait(false);
                if (!resetStream.TryAcceptDownloadAck(new MasDownloadAckFrame
                {
                    Id = data.Id, ExecutionId = data.ExecutionId, TransferId = data.TransferId, Seq = data.Seq,
                }, out var ackError))
                {
                    lock (errors) errors.Add(ackError);
                    return;
                }
                if (data.Seq == expectedChunks &&
                    !resetStream.TryAcceptDownloadResult(new MasDownloadResultFrame
                    {
                        Id = CommandId, ExecutionId = executionId, TransferId = data.TransferId,
                        Ok = true, Path = target,
                    }, out var resultError))
                    lock (errors) errors.Add(resultError);
            }
            catch (Exception error)
            {
                lock (errors) errors.Add(error.Message);
            }
        });

        var activeStream = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, _) =>
            {
                if (frame is MasDownloadDataFrame data)
                    lock (chainGate) ackChain = WaitAndAckAsync(ackChain, data);
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);
        stream = activeStream;
        using var active = activeStream;
        var projected = await MasRemoteDownloads.ProjectOnStreamAsync(activeStream, snapshot, CancellationToken.None,
            TimeSpan.FromMilliseconds(1000));
        await ackChain;
        Require(errors.Count == 0, "Ack reset test reported: " + string.Join("; ", errors));
        Require((string?)projected["path"] == target, "Ack reset test did not project the target path");
    }

    private static async Task CheckEarlySuccessRejectedAsync(JsonObject snapshot)
    {
        var executionId = MasRemoteTransport.NewExecutionId();
        var frames = new List<AgentFrame>();
        var accepted = true;
        var rejection = string.Empty;
        AgentMasDuplexStream? stream = null;
        var early = new AgentMasDuplexStream(Generation, CommandId, executionId, Sid,
            (frame, _) =>
            {
                lock (frames) frames.Add(frame);
                if (frame is MasDownloadBeginFrame begin)
                    accepted = stream!.TryAcceptDownloadResult(new MasDownloadResultFrame
                    {
                        Id = CommandId, ExecutionId = executionId, TransferId = begin.TransferId,
                        Ok = true, Path = Path.Combine(Path.GetTempPath(), "yomori-early-success.bin"),
                    }, out rejection);
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);
        stream = early;
        using var earlyScope = early;
        await RequireExceptionAsync<InvalidDataException>(
            () => MasRemoteDownloads.ProjectOnStreamAsync(early, snapshot, CancellationToken.None,
                TimeSpan.FromSeconds(5)),
            "Success before the first data packet did not fault the transfer");
        Require(!accepted && rejection.Contains("发送完下载数据", StringComparison.Ordinal),
            "Success before the first data packet was accepted");
        Require(CopyList(frames).OfType<MasDownloadDataFrame>().Count() == 0,
            "Rejected early success still sent data frames");
        await WaitUntil(() => CopyList(frames).OfType<MasDownloadAbortFrame>()
                .Any(f => f.Reason == "early-success"),
            "Early success before first packet did not send abort");

        var partialExecution = MasRemoteTransport.NewExecutionId();
        var partialFrames = new List<AgentFrame>();
        var partialAccepted = true;
        var partialRejection = string.Empty;
        AgentMasDuplexStream? partialStream = null;
        using var active = new AgentMasDuplexStream(Generation, CommandId, partialExecution, Sid,
            (frame, _) =>
            {
                lock (partialFrames) partialFrames.Add(frame);
                if (frame is MasDownloadDataFrame data && data.Seq == 1)
                    partialAccepted = partialStream!.TryAcceptDownloadResult(new MasDownloadResultFrame
                    {
                        Id = CommandId, ExecutionId = partialExecution, TransferId = data.TransferId,
                        Ok = true, Path = Path.Combine(Path.GetTempPath(), "yomori-early-success.bin"),
                    }, out partialRejection);
                return Task.FromResult(true);
            }, _ => { }, masExecutor: 3);
        partialStream = active;
        await RequireExceptionAsync<InvalidDataException>(
            () => MasRemoteDownloads.ProjectOnStreamAsync(active, snapshot, CancellationToken.None,
                TimeSpan.FromSeconds(5)),
            "Success before all bytes were sent did not fault the transfer");
        Require(!partialAccepted && partialRejection.Contains("发送完下载数据", StringComparison.Ordinal),
            "Success before all bytes were sent was accepted");
        Require(CopyList(partialFrames).OfType<MasDownloadDataFrame>().Count() == 1,
            "Transfer continued after rejecting a partial-success frame");
        await WaitUntil(() => CopyList(partialFrames).OfType<MasDownloadAbortFrame>()
                .Any(f => f.Reason == "early-success"),
            "Partial early success did not send abort");
    }

    private static int ExpectedChunks(string path) =>
        (int)((new FileInfo(path).Length + AgentProtocol.MasChunkBytes - 1) / AgentProtocol.MasChunkBytes);

    private static JsonObject Snapshot(string path) => new()
    {
        ["generation"] = Generation,
        ["state"] = "succeeded",
        ["path"] = path,
        ["writer_unconfirmed"] = false,
        ["downloaded"] = 1,
    };

    private static List<T> CopyList<T>(List<T> items)
    {
        lock (items) return new List<T>(items);
    }

    private static async Task WaitUntil(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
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
        catch (Exception error) { throw new InvalidOperationException($"{message}: {error.GetType().Name}", error); }
        throw new InvalidOperationException(message);
    }

    private static async Task RequireIOExceptionOrCanceledAsync(Task task, string message)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }
        catch (IOException) { return; }
        catch (Exception error) { throw new InvalidOperationException($"{message}: {error.GetType().Name}", error); }
        throw new InvalidOperationException(message);
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
