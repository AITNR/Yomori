using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Services;

internal static class MasComponentTransportChecks
{
    private const string Sid = "S-1-5-21-1";
    private const string CommandId = "cmd-mas-regression";
    private const string Generation = "generation-regression";
    private const string Name = "auto-mas-probe";
    private static readonly string Hash = new('c', 64);

    internal static async Task RunAsync()
    {
        await CheckChunkWindowAndSequenceAsync();
        await CheckStaleAndSizeFailuresAsync();
        await CheckEarlyFailureResultAsync();
        await CheckEarlySuccessResultAsync();
        await CheckStaleResultRejectedAsync();
        await CheckDisconnectCancellationAsync();
        Console.WriteLine("MAS component transport regression checks passed.");
    }

    private static AgentMasAssetUpload CreateUpload(long bytes,
        Func<AgentFrame, CancellationToken, Task<bool>> sendAsync,
        Action<AgentMasAssetUpload> release)
    {
        return new AgentMasAssetUpload(Generation, CommandId, MasRemoteTransport.NewExecutionId(), Sid,
            Name, Hash, bytes, sendAsync, release);
    }

    private static byte[] Payload(int size)
    {
        var payload = new byte[size];
        for (var index = 0; index < payload.Length; index++) payload[index] = (byte)(index * 31 + 7);
        return payload;
    }

    private static MasComponentAckFrame Ack(AgentMasAssetUpload upload, long seq) =>
        new() { Id = CommandId, ExecutionId = upload.ExecutionId, Name = upload.Name, Seq = seq };

    private static MasComponentResultFrame Result(AgentMasAssetUpload upload, bool ok, string error = "") =>
        new() { Id = CommandId, ExecutionId = upload.ExecutionId, Name = upload.Name, Ok = ok, Error = error };

    private static async Task CheckChunkWindowAndSequenceAsync()
    {
        var chunk = AgentProtocol.MasChunkBytes;
        var payload = Payload(chunk * 6 + 17);
        var frames = new List<AgentFrame>();
        var released = 0;
        AgentMasAssetUpload? upload = null;
        upload = CreateUpload(payload.Length, (frame, token) =>
        {
            lock (frames)
            {
                frames.Add(frame);
                if (frame is MasComponentDataFrame { Seq: 7 })
                    Require(upload!.TryAcceptResult(Result(upload!, ok: true), out var error), "result: " + error);
            }
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref released));

        await upload.SendBeginAsync(CancellationToken.None);
        var uploadTask = upload.UploadAsync(new MemoryStream(payload), CancellationToken.None);
        await WaitUntil(() => DataFrames(frames).Count >= 4, "initial window");
        await Task.Delay(50);
        Require(DataFrames(frames).Count == 4, "Upload exceeded the in-flight window without an ack.");
        Require(DataFrames(frames).Select((frame, index) => frame.Seq == index + 1).All(ok => ok),
            "Initial component sequence is not 1..4.");

        Require(upload.TryAcceptAck(Ack(upload, 2), out var cumulativeError), "cumulative ack: " + cumulativeError);
        await WaitUntil(() => DataFrames(frames).Count >= 6, "released window");
        await Task.Delay(50);
        Require(DataFrames(frames).Count == 6, "Upload exceeded the credits released by the cumulative ack.");
        Require(upload.TryAcceptAck(Ack(upload, 6), out var finalError), "final ack: " + finalError);
        await uploadTask.WaitAsync(TimeSpan.FromSeconds(3));

        var chunks = DataFrames(frames);
        Require(chunks.Count == 7 && chunks.Select((frame, index) => frame.Seq == index + 1).All(ok => ok),
            "Component chunk count or sequence mismatch.");
        var decoded = chunks.Select(frame => Convert.FromBase64String(frame.Data)).ToList();
        Require(decoded.Take(6).All(bytes => bytes.Length == chunk) && decoded[6].Length == 17,
            "Component chunk sizes do not match the 64 KiB transport contract.");
        Require(decoded.SelectMany(bytes => bytes).SequenceEqual(payload), "Component payload reassembly mismatch.");
        Require(Volatile.Read(ref released) == 1, "Completed upload was not released exactly once.");

        var exactFrames = new List<AgentFrame>();
        var exactReleased = 0;
        AgentMasAssetUpload? exact = null;
        exact = CreateUpload(chunk, (frame, token) =>
        {
            lock (exactFrames)
            {
                exactFrames.Add(frame);
                if (frame is MasComponentDataFrame { Seq: 1 })
                    Require(exact!.TryAcceptResult(Result(exact!, ok: true), out var error), "exact result: " + error);
            }
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref exactReleased));
        await exact.SendBeginAsync(CancellationToken.None);
        await exact.UploadAsync(new MemoryStream(Payload(chunk)), CancellationToken.None);
        Require(DataFrames(exactFrames) is [var only] && Convert.FromBase64String(only.Data).Length == chunk,
            "Exact 64 KiB chunk was not sent intact.");
        Require(Volatile.Read(ref exactReleased) == 1, "Exact-chunk upload release count mismatch.");
    }

    private static async Task CheckStaleAndSizeFailuresAsync()
    {
        var chunk = AgentProtocol.MasChunkBytes;
        var frames = new List<AgentFrame>();
        var released = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentMasAssetUpload? upload = null;
        upload = CreateUpload(chunk * 4, (frame, token) =>
        {
            lock (frames) frames.Add(frame);
            if (frame is MasComponentDataFrame { Seq: 1 }) return gate.Task;
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref released));
        await upload.SendBeginAsync(CancellationToken.None);
        var uploadTask = upload.UploadAsync(new MemoryStream(Payload(chunk * 4)), CancellationToken.None);
        await WaitUntil(() => DataFrames(frames).Count >= 1, "first data frame");
        Require(upload.TryAcceptAck(Ack(upload, 1), out var ackError), "first ack: " + ackError);
        Require(!upload.TryAcceptAck(Ack(upload, 1), out var duplicateError) &&
            duplicateError.Contains("确认序号无效", StringComparison.Ordinal),
            "Duplicate ack was accepted: " + duplicateError);
        gate.TrySetResult(true);
        await ExpectFaultAsync(uploadTask);
        await WaitUntil(() => frames.OfType<MasComponentAbortFrame>().Any(), "duplicate ack abort");
        Require(frames.OfType<MasComponentAbortFrame>().Single().Reason == "protocol-error",
            "Duplicate ack did not send a protocol-error abort.");
        Require(Volatile.Read(ref released) == 1, "Duplicate-ack upload release count mismatch.");

        var aheadFrames = new List<AgentFrame>();
        var aheadReleased = 0;
        var ahead = CreateUpload(8, (frame, token) =>
        {
            lock (aheadFrames) aheadFrames.Add(frame);
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref aheadReleased));
        await ahead.SendBeginAsync(CancellationToken.None);
        Require(!ahead.TryAcceptAck(Ack(ahead, 1), out var aheadError) &&
            aheadError.Contains("确认序号无效", StringComparison.Ordinal),
            "Ack ahead of sent data was accepted: " + aheadError);
        Require(Volatile.Read(ref aheadReleased) == 1, "Ahead-ack upload release count mismatch.");

        var overFrames = new List<AgentFrame>();
        var overReleased = 0;
        var over = CreateUpload(8, (frame, token) =>
        {
            lock (overFrames) overFrames.Add(frame);
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref overReleased));
        await over.SendBeginAsync(CancellationToken.None);
        await RequireExceptionAsync<InvalidDataException>(
            () => over.UploadAsync(new MemoryStream(new byte[16]), CancellationToken.None), "Oversized payload accepted.");
        Require(Volatile.Read(ref overReleased) == 1, "Oversized upload release count mismatch.");

        var underFrames = new List<AgentFrame>();
        var underReleased = 0;
        var under = CreateUpload(16, (frame, token) =>
        {
            lock (underFrames) underFrames.Add(frame);
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref underReleased));
        await under.SendBeginAsync(CancellationToken.None);
        await RequireExceptionAsync<InvalidDataException>(
            () => under.UploadAsync(new MemoryStream(new byte[8]), CancellationToken.None), "Short payload accepted.");
        Require(Volatile.Read(ref underReleased) == 1, "Short upload release count mismatch.");
    }

    private static async Task CheckEarlyFailureResultAsync()
    {
        var chunk = AgentProtocol.MasChunkBytes;

        var earlyFrames = new List<AgentFrame>();
        var earlyReleased = 0;
        AgentMasAssetUpload? early = null;
        early = CreateUpload(chunk * 6, (frame, token) =>
        {
            lock (earlyFrames)
            {
                earlyFrames.Add(frame);
                if (frame is MasComponentDataFrame { Seq: 1 })
                    Require(early!.TryAcceptResult(Result(early!, ok: false, "目标校验失败"), out var error),
                        "early failure result: " + error);
            }
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref earlyReleased));
        await early.SendBeginAsync(CancellationToken.None);
        await RequireMessageAsync(() => early.UploadAsync(new MemoryStream(Payload(chunk * 6)), CancellationToken.None),
            "目标校验失败", "Early failure result did not surface the real error.");
        Require(DataFrames(earlyFrames).Count == 1, "Failure result did not stop the upload promptly.");
        Require(Volatile.Read(ref earlyReleased) == 1, "Early-failure upload release count mismatch.");

        var blockedFrames = new List<AgentFrame>();
        var blockedReleased = 0;
        AgentMasAssetUpload? blocked = null;
        blocked = CreateUpload(chunk * 6, (frame, token) =>
        {
            lock (blockedFrames)
            {
                blockedFrames.Add(frame);
                if (frame is MasComponentDataFrame { Seq: 4 })
                    Require(blocked!.TryAcceptResult(Result(blocked!, ok: false, "窗口阻塞时失败"), out var error),
                        "blocked failure result: " + error);
            }
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref blockedReleased));
        await blocked.SendBeginAsync(CancellationToken.None);
        await RequireMessageAsync(() => blocked.UploadAsync(new MemoryStream(Payload(chunk * 6)), CancellationToken.None),
            "窗口阻塞时失败", "Failure result did not wake a blocked upload window.");
        Require(DataFrames(blockedFrames).Count == 4, "Blocked failure result sent unexpected extra chunks.");
        Require(Volatile.Read(ref blockedReleased) == 1, "Blocked-failure upload release count mismatch.");

        var rejectedFrames = new List<AgentFrame>();
        var rejectedReleased = 0;
        var rejected = CreateUpload(chunk * 3, (frame, token) =>
        {
            lock (rejectedFrames) rejectedFrames.Add(frame);
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref rejectedReleased));
        await rejected.SendBeginAsync(CancellationToken.None);
        Require(rejected.TryAcceptResult(Result(rejected, ok: false, "begin rejected"), out var rejectedError),
            "begin rejection result: " + rejectedError);
        await RequireMessageAsync(() => rejected.UploadAsync(new MemoryStream(Payload(chunk * 3)), CancellationToken.None),
            "begin rejected", "Begin rejection did not return its real error.");
        Require(DataFrames(rejectedFrames).Count == 0, "Begin rejection still sent data chunks.");
        Require(Volatile.Read(ref rejectedReleased) == 1, "Begin-rejection upload release count mismatch.");
    }

    private static async Task CheckEarlySuccessResultAsync()
    {
        var chunk = AgentProtocol.MasChunkBytes;

        var blockedFrames = new List<AgentFrame>();
        var blockedReleased = 0;
        AgentMasAssetUpload? blocked = null;
        blocked = CreateUpload(chunk * 6, (frame, token) =>
        {
            lock (blockedFrames)
            {
                blockedFrames.Add(frame);
                if (frame is MasComponentDataFrame { Seq: 4 })
                    Require(blocked!.TryAcceptResult(Result(blocked!, ok: true), out var error),
                        "blocked success result: " + error);
            }
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref blockedReleased));
        await blocked.SendBeginAsync(CancellationToken.None);
        await blocked.UploadAsync(new MemoryStream(Payload(chunk * 6)), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Require(DataFrames(blockedFrames).Count == 4, "Early success result did not stop at the exhausted window.");
        Require(Volatile.Read(ref blockedReleased) == 1, "Early-success upload release count mismatch.");

        var alreadyFrames = new List<AgentFrame>();
        var alreadyReleased = 0;
        var already = CreateUpload(chunk * 3, (frame, token) =>
        {
            lock (alreadyFrames) alreadyFrames.Add(frame);
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref alreadyReleased));
        await already.SendBeginAsync(CancellationToken.None);
        Require(already.TryAcceptResult(Result(already, ok: true), out var alreadyError),
            "already-installed result: " + alreadyError);
        await already.UploadAsync(new MemoryStream(Payload(chunk * 3)), CancellationToken.None);
        Require(DataFrames(alreadyFrames).Count == 0, "Already-installed asset still uploaded data.");
        Require(Volatile.Read(ref alreadyReleased) == 1, "Already-installed upload release count mismatch.");

        var availableFrames = new List<AgentFrame>();
        var availableReleased = 0;
        AgentMasAssetUpload? available = null;
        available = CreateUpload(chunk * 2, (frame, token) =>
        {
            lock (availableFrames)
            {
                availableFrames.Add(frame);
                if (frame is MasComponentDataFrame { Seq: 1 })
                {
                    Require(available!.TryAcceptAck(Ack(available!, 1), out var ackError), "early-ok ack: " + ackError);
                    Require(available!.TryAcceptResult(Result(available!, ok: true), out var resultError),
                        "early-ok result: " + resultError);
                }
            }
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref availableReleased));
        await available.SendBeginAsync(CancellationToken.None);
        await available.UploadAsync(new MemoryStream(Payload(chunk * 2)), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Require(DataFrames(availableFrames).Count == 1,
            "Early success result kept sending after the terminal result despite available window credits.");
        Require(Volatile.Read(ref availableReleased) == 1, "Early-success available-window release count mismatch.");
    }

    private static async Task CheckStaleResultRejectedAsync()
    {
        var chunk = AgentProtocol.MasChunkBytes;
        var frames = new List<AgentFrame>();
        var released = 0;
        var cancelled = CreateUpload(chunk, (frame, token) =>
        {
            lock (frames) frames.Add(frame);
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref released));
        await cancelled.SendBeginAsync(CancellationToken.None);
        cancelled.CancelFromServer("会话代理连接已断开", notifyPeer: false);
        Require(Volatile.Read(ref released) == 1, "Cancelled upload release count mismatch.");
        Require(!cancelled.TryAcceptResult(Result(cancelled, ok: true), out var staleError) &&
            staleError.Contains("已关闭", StringComparison.Ordinal),
            "Stale result was accepted after cancellation: " + staleError);
        Require(!cancelled.TryAcceptAck(Ack(cancelled, 1), out var staleAckError) &&
            staleAckError.Contains("已关闭", StringComparison.Ordinal),
            "Stale ack was accepted after cancellation: " + staleAckError);

        var duplicateFrames = new List<AgentFrame>();
        var duplicateReleased = 0;
        var duplicate = CreateUpload(chunk, (frame, token) =>
        {
            lock (duplicateFrames) duplicateFrames.Add(frame);
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref duplicateReleased));
        await duplicate.SendBeginAsync(CancellationToken.None);
        Require(duplicate.TryAcceptResult(Result(duplicate, ok: true), out var firstError), "first result: " + firstError);
        Require(!duplicate.TryAcceptResult(Result(duplicate, ok: true), out var duplicateError) &&
            duplicateError.Contains("重复", StringComparison.Ordinal),
            "Duplicate result was accepted: " + duplicateError);
        await duplicate.UploadAsync(new MemoryStream(Payload(chunk)), CancellationToken.None);
        Require(!duplicate.TryAcceptResult(Result(duplicate, ok: true), out var lateError) &&
            lateError.Contains("已关闭", StringComparison.Ordinal),
            "Result was accepted after a completed upload: " + lateError);
        Require(Volatile.Read(ref duplicateReleased) == 1, "Duplicate-result upload release count mismatch.");
    }

    private static async Task CheckDisconnectCancellationAsync()
    {
        var chunk = AgentProtocol.MasChunkBytes;

        var windowFrames = new List<AgentFrame>();
        var windowReleased = 0;
        var windowUpload = CreateUpload(chunk * 6, (frame, token) =>
        {
            lock (windowFrames) windowFrames.Add(frame);
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref windowReleased));
        await windowUpload.SendBeginAsync(CancellationToken.None);
        var windowTask = windowUpload.UploadAsync(new MemoryStream(Payload(chunk * 6)), CancellationToken.None);
        await WaitUntil(() => DataFrames(windowFrames).Count >= 4, "blocked window");
        await Task.Delay(50);
        windowUpload.CancelFromServer("会话代理连接已断开", notifyPeer: false);
        await ExpectFaultAsync(windowTask);
        Require(Volatile.Read(ref windowReleased) == 1, "Disconnected window upload release count mismatch.");
        Require(!windowFrames.OfType<MasComponentAbortFrame>().Any(),
            "Session disconnect sent an abort frame despite notifyPeer=false.");

        var resultFrames = new List<AgentFrame>();
        var resultReleased = 0;
        AgentMasAssetUpload? resultUpload = null;
        resultUpload = CreateUpload(chunk, (frame, token) =>
        {
            lock (resultFrames)
            {
                resultFrames.Add(frame);
                if (frame is MasComponentDataFrame data)
                    Require(resultUpload!.TryAcceptAck(Ack(resultUpload!, data.Seq), out var ackError),
                        "result wait ack: " + ackError);
            }
            return Task.FromResult(true);
        }, _ => Interlocked.Increment(ref resultReleased));
        await resultUpload.SendBeginAsync(CancellationToken.None);
        var resultTask = resultUpload.UploadAsync(new MemoryStream(Payload(chunk)), CancellationToken.None);
        await WaitUntil(() => DataFrames(resultFrames).Count == 1, "data before result wait");
        await Task.Delay(50);
        Require(!resultTask.IsCompleted, "Upload did not wait for the component result.");
        resultUpload.CancelFromServer("会话代理连接已断开", notifyPeer: false);
        await ExpectFaultAsync(resultTask);
        Require(Volatile.Read(ref resultReleased) == 1, "Disconnected result upload release count mismatch.");

        var sendFrames = new List<AgentFrame>();
        var sendReleased = 0;
        var sendGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendUpload = CreateUpload(chunk * 2, async (frame, token) =>
        {
            lock (sendFrames) sendFrames.Add(frame);
            if (frame is MasComponentDataFrame)
            {
                sendGate.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, token);
            }
            return true;
        }, _ => Interlocked.Increment(ref sendReleased));
        await sendUpload.SendBeginAsync(CancellationToken.None);
        var sendTask = sendUpload.UploadAsync(new MemoryStream(Payload(chunk * 2)), CancellationToken.None);
        await sendGate.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sendUpload.CancelFromServer("会话代理连接已断开", notifyPeer: false);
        await ExpectFaultAsync(sendTask);
        Require(Volatile.Read(ref sendReleased) == 1, "Blocked-send upload release count mismatch.");
    }

    private static List<MasComponentDataFrame> DataFrames(List<AgentFrame> frames)
    {
        lock (frames) return frames.OfType<MasComponentDataFrame>().ToList();
    }

    private static async Task WaitUntil(Func<bool> condition, string message, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new InvalidOperationException("Timed out waiting for " + message + ".");
            await Task.Delay(10);
        }
    }

    private static async Task ExpectFaultAsync(Task task, int timeoutMs = 3000)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }
        catch (OperationCanceledException) { return; }
        catch (IOException) { return; }
        catch (ObjectDisposedException) { return; }
        catch (InvalidOperationException) { return; }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Expected the component upload to fault.");
    }

    private static async Task RequireExceptionAsync<T>(Func<Task> action, string message) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception error)
        {
            throw new InvalidOperationException(message + " Observed " + error.GetType().Name + ".");
        }
        throw new InvalidOperationException(message);
    }

    private static async Task RequireMessageAsync(Func<Task> action, string fragment, string message)
    {
        try
        {
            await action().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception error) when (error.Message.Contains(fragment, StringComparison.Ordinal))
        {
            return;
        }
        catch (Exception error)
        {
            throw new InvalidOperationException(message + " Observed " + error.GetType().Name + ": " + error.Message + ".");
        }
        throw new InvalidOperationException(message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
