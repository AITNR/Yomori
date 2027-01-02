using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal sealed class TaskLogModelProcess : IDisposable
{
    private const int StopWaitMs = 2000;
    private const int ErrorDrainWaitMs = 250;
    private const string StatusPrefix = "Yomori GPU log model: ";
    internal static bool InWorkspaceHost { get; set; }
    private const string NativeWorkerFileName = "Yomori.TaskLogWorker.exe";
    private const string NativeModelDirectoryVariable = "YOMORI_TASK_LOG_MODEL_DIR";
    private readonly Process _child;
    private readonly AnonymousPipeServerStream _requests, _responses;
    private readonly string _correlation;
    private readonly int _pid;
    private readonly TaskLogMiniYuanYuanPrompt? _nativePrompt;
    private readonly IDisposable? _verifiedFiles;
    private readonly object _exitGate = new();
    private readonly TaskCompletionSource _stderrEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stderrReading;
    private long _unrecognizedErrorLines;
    private int _aborted;
    private bool _exitReported;
    private int _serial;
    private int _disposed;

    private TaskLogModelProcess(Process child, int pid, AnonymousPipeServerStream requests, AnonymousPipeServerStream responses,
        string correlation, TaskLogMiniYuanYuanPrompt? nativePrompt = null, IDisposable? verifiedFiles = null)
    {
        (_child, _requests, _responses) = (child, requests, responses);
        _correlation = correlation;
        _pid = pid;
        _nativePrompt = nativePrompt;
        _verifiedFiles = verifiedFiles;
        AppDomain.CurrentDomain.ProcessExit += OnExit;
    }

    internal bool IsAlive => Volatile.Read(ref _aborted) == 0 && !_child.HasExited;

    internal static async Task<TaskLogModelProcess> StartAsync(TaskLogModelPackage.Manifest manifest, string correlation,
        CancellationToken stop, Func<ProcessStartInfo, Process?>? launch = null)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var stage = "log-model.worker-cancelled-before-start";
        AnonymousPipeServerStream? requests = null;
        AnonymousPipeServerStream? responses = null;
        Process? child = null;
        int? pid = null;
        TaskLogModelProcess? worker = null;
        IDisposable? verifiedFiles = null;
        TaskLogMiniYuanYuanPrompt? nativePrompt = null;
        var nativeMiniYuanYuan = IsNativeMiniYuanYuanBackend(manifest.Backend);
        try
        {
            stop.ThrowIfCancellationRequested();
            stage = "log-model.worker-create-request-pipe";
            requests = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            stage = "log-model.worker-create-response-pipe";
            responses = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);

            if (nativeMiniYuanYuan)
            {
                stage = "log-model.worker-lock-files";
                verifiedFiles = TaskLogModelPackage.LockVerifiedFiles(manifest);
                stage = "log-model.worker-load-prompt";
                nativePrompt = new TaskLogMiniYuanYuanPrompt(TaskLogModelPackage.DirectoryPath);
            }

            stage = "log-model.worker-cancelled-before-start";
            stop.ThrowIfCancellationRequested();
            stage = "log-model.worker-start";
            ProcessStartInfo start;
            if (nativeMiniYuanYuan)
            {
                var directory = InWorkspaceHost ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")) : AppContext.BaseDirectory;
                var exe = Path.Combine(directory, NativeWorkerFileName);
                if (!File.Exists(exe))
                {
                    stage = "log-model.worker-native-missing";
                    throw new InvalidOperationException("Native GPU worker is missing.");
                }
                start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true };
                start.ArgumentList.Add(requests.GetClientHandleAsString());
                start.ArgumentList.Add(responses.GetClientHandleAsString());
                start.Environment[NativeModelDirectoryVariable] = TaskLogModelPackage.DirectoryPath;
                start.Environment["GGML_VK_DISABLE_ASYNC"] = "1";
                start.Environment["GGML_VK_SUBALLOCATION_BLOCK_SIZE"] = "8388608";
                start.Environment["GGML_VK_DISABLE_COOPMAT2"] = "1";
            }
            else
            {
                var exe = InWorkspaceHost ? Environment.ProcessPath ?? throw new InvalidOperationException("Missing host worker image.") :
                    Path.Combine(AppContext.BaseDirectory, "Yomori.exe");
                start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true };
                start.ArgumentList.Add(TaskLogModelWire.WorkerArgument);
                start.ArgumentList.Add(requests.GetClientHandleAsString());
                start.ArgumentList.Add(responses.GetClientHandleAsString());
                start.ArgumentList.Add(manifest.Sha256);
            }
            start.Environment[TaskLogModelWire.WorkerCorrelationVariable] = correlation;
            child = (launch is null ? Process.Start(start) : launch(start)) ??
                throw new InvalidOperationException("Could not start GPU worker.");
            stage = "log-model.worker-register-process";
            pid = child.Id;
            worker = new TaskLogModelProcess(child, pid.Value, requests, responses, correlation, nativePrompt, verifiedFiles);
            verifiedFiles = null;
            nativePrompt = null;
            FailureLog.Write("log-model.worker-started", correlation: correlation, code: pid,
                level: FailureLog.Level.Info, elapsedMs: Elapsed(startedAt));
            stage = "log-model.worker-bind-request-pipe";
            requests.DisposeLocalCopyOfClientHandle();
            stage = "log-model.worker-bind-response-pipe";
            responses.DisposeLocalCopyOfClientHandle();
            stage = "log-model.worker-monitor";
            child.Exited += worker.OnWorkerExited;
            child.EnableRaisingEvents = true;
            stage = "log-model.worker-start-stderr-reader";
            child.ErrorDataReceived += worker.OnWorkerErrorData;
            child.BeginErrorReadLine();
            worker._stderrReading = true;
            stage = "log-model.worker-start-stdout-reader";
            child.BeginOutputReadLine();
            stage = "log-model.worker-ready-cancelled";
            stop.ThrowIfCancellationRequested();
            stage = "log-model.worker-read-ready";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var startup = Task.Run(() =>
            {
                using var reader = new BinaryReader(responses, System.Text.Encoding.UTF8, leaveOpen: true);
                return reader.ReadInt32();
            });
            int ready;
            try
            {
                ready = await startup.WaitAsync(deadline.Token).ConfigureAwait(false);
                stop.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.task-log-model-process.start-async.d45ab343", handledRoute: true);
                stage = stop.IsCancellationRequested ? "log-model.worker-ready-cancelled" : "log-model.worker-ready-timeout";
                _ = ObserveLateFaultAsync(startup, "log-model.worker-ready-after-cancel", correlation, worker._pid, startedAt);
                throw;
            }
            if (ready != TaskLogModelWire.Ready)
            {
                stage = "log-model.worker-invalid-ready";
                FailureLog.Write("log-model.worker-ready-marker", correlation: correlation, code: ready, observations: pid);
                throw new InvalidDataException("GPU worker was not ready.");
            }
            stage = "log-model.worker-confirm-ready-process";
            if (!worker.IsAlive)
                throw new InvalidDataException("GPU worker exited before its ready state could be confirmed.");
            FailureLog.Write("log-model.worker-ready", correlation: correlation, code: pid,
                level: FailureLog.Level.Info, elapsedMs: Elapsed(startedAt));
            return worker;
        }
        catch (Exception error)
        {
            var level = error is OperationCanceledException && stop.IsCancellationRequested
                ? FailureLog.Level.Info : FailureLog.Level.Error;
            FailureLog.Write(stage, error, correlation, code: pid, level: level, elapsedMs: Elapsed(startedAt));
            if (worker is not null)
                DisposeResource(worker, "log-model.worker-cleanup-after-start-failure", correlation, pid);
            else
            {
                if (child is not null) StopUnregisteredWorker(child, correlation, pid);
                DisposeResource(requests, "log-model.worker-close-request-pipe", correlation, pid);
                DisposeResource(responses, "log-model.worker-close-response-pipe", correlation, pid);
                DisposeResource(verifiedFiles, "log-model.worker-release-model-files", correlation, pid);
            }
            throw;
        }
    }

    private static bool IsNativeMiniYuanYuanBackend(string backend) =>
        backend is "miniyuanyuan-15f-vulkan" or "miniyuanyuan-16e-vulkan";

    private static void StopUnregisteredWorker(Process child, string correlation, int? pid)
    {
        try
        {
            if (!child.HasExited) child.Kill();
            if (!child.WaitForExit(StopWaitMs))
                FailureLog.Write("log-model.worker-stop-unregistered-timeout", correlation: correlation, code: pid, elapsedMs: StopWaitMs);
            else
                FailureLog.Write("log-model.worker-unregistered-exit", correlation: correlation, code: child.ExitCode,
                    level: FailureLog.Level.Info, observations: pid);
        }
        catch (Exception error) { FailureLog.Write("log-model.worker-stop-unregistered", error, correlation, pid); }
        finally { DisposeResource(child, "log-model.worker-dispose-process", correlation, pid); }
    }

    private void OnWorkerErrorData(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null)
        {
            ReportUnrecognizedErrorLines();
            _stderrEnded.TrySetResult();
            return;
        }
        if (e.Data.StartsWith(StatusPrefix, StringComparison.Ordinal)) TaskLogModel.Report(e.Data, _correlation);
        else if (!string.IsNullOrWhiteSpace(e.Data)) Interlocked.Increment(ref _unrecognizedErrorLines);
    }

    private void ReportUnrecognizedErrorLines()
    {
        var unrecognized = Interlocked.Exchange(ref _unrecognizedErrorLines, 0);
        if (unrecognized > 0)
            FailureLog.Write("log-model.worker-stderr-unrecognized", correlation: _correlation, code: _pid,
                level: FailureLog.Level.Warning, observations: (int)Math.Min(unrecognized, int.MaxValue));
    }

    internal async Task<TaskLogModelJudgment?> ScoreAsync(TaskLogModelInput input, CancellationToken deadline,
        CancellationToken sessionStop, CancellationToken callerCancellation)
    {
        deadline.ThrowIfCancellationRequested();
        var id = _serial = _serial == int.MaxValue ? 1 : _serial + 1;
        deadline.ThrowIfCancellationRequested();
        var startedAt = Stopwatch.GetTimestamp();
        var stage = "log-model.exchange-write";
        // Windows anonymous pipes are synchronous. WaitAsync bounds the caller; terminate
        // the worker after a broken exchange instead of reusing a desynchronized pipe.
        Task<TaskLogModelJudgment?> exchange;
        if (_nativePrompt is { } prompt)
        {
            var encoded = prompt.Encode(input);
            var text = input.Text ?? string.Empty;
            exchange = Task.Run(() =>
            {
                using var output = new BinaryWriter(_requests, System.Text.Encoding.UTF8, leaveOpen: true);
                TaskLogMiniYuanYuanWire.WriteRequest(output, id, encoded.Tokens);
                stage = "log-model.exchange-read-native";
                using var reply = new BinaryReader(_responses, System.Text.Encoding.UTF8, leaveOpen: true);
                var logits = TaskLogMiniYuanYuanWire.ReadResponse(reply, id, encoded.Tokens.Length);
                return (TaskLogModelJudgment?)TaskLogMiniYuanYuanOutput.Decode(logits.Sequence, logits.Keywords, encoded, text);
            });
        }
        else
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(input);
            if (bytes.Length > TaskLogModelWire.MaxRequestBytes)
            {
                FailureLog.Write("log-model.request-too-large", correlation: _correlation, code: bytes.Length);
                return null;
            }
            exchange = Task.Run(() =>
            {
                using var output = new BinaryWriter(_requests, System.Text.Encoding.UTF8, leaveOpen: true);
                output.Write(id); output.Write(bytes.Length); output.Write(bytes); output.Flush();
                stage = "log-model.exchange-read-sequence";
                using var reply = new BinaryReader(_responses, System.Text.Encoding.UTF8, leaveOpen: true);
                var replyId = reply.ReadInt32();
                if (replyId != id)
                {
                    stage = "log-model.exchange-invalid-sequence";
                    FailureLog.Write("log-model.response-sequence-value", correlation: _correlation, code: replyId, observations: id);
                    throw new InvalidDataException("Invalid GPU response sequence.");
                }
                stage = "log-model.exchange-read-label";
                return (TaskLogModelJudgment?)TaskLogModelWire.ReadResponsePayload(reply, input.Text ?? string.Empty);
            });
        }
        try { return await exchange.WaitAsync(deadline).ConfigureAwait(false); }
        catch (Exception ex) when (IsRuntimeFailure(ex))
        {
            if (ex is OperationCanceledException)
            {
                _ = ObserveLateFaultAsync(exchange, "log-model.exchange-after-cancel", _correlation, id, startedAt);
                if (!sessionStop.IsCancellationRequested)
                {
                    if (callerCancellation.IsCancellationRequested)
                        FailureLog.Write("log-model.exchange-canceled", correlation: _correlation, code: id,
                            level: FailureLog.Level.Info, elapsedMs: Elapsed(startedAt));
                    else
                        FailureLog.Write("log-model.exchange-timeout", ex, _correlation, id, elapsedMs: Elapsed(startedAt));
                }
                else
                    FailureLog.Write("log-model.exchange-stopped", correlation: _correlation, code: id,
                        level: FailureLog.Level.Info, elapsedMs: Elapsed(startedAt));
            }
            else
                FailureLog.Write(stage, ex, _correlation, id, elapsedMs: Elapsed(startedAt));
            if (Volatile.Read(ref _aborted) == 0 && !sessionStop.IsCancellationRequested && !callerCancellation.IsCancellationRequested)
                TaskLogModel.Report($"GPU 日志模型推理已中止（{ex.GetType().Name}），已回退到原有日志显示。", _correlation);
            Abort();
            return null;
        }
    }

    internal static async Task ObserveLateFaultAsync(Task task, string operation, string correlation, int subject, long startedAt)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) when (task.IsCanceled) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.task-log-model-process.observe-late-fault.bea14783", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write(operation, error, correlation, subject, FailureLog.Level.Warning, elapsedMs: Elapsed(startedAt));
        }
    }

    private static long Elapsed(long startedAt) => (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

    private void OnWorkerExited(object? sender, EventArgs e) => ReportWorkerExit();

    private void ReportWorkerExit()
    {
        lock (_exitGate)
        {
            if (_exitReported) return;
            try
            {
                if (!_child.HasExited) return;
                var code = _child.ExitCode;
                var expected = Volatile.Read(ref _aborted) != 0;
                FailureLog.Write(expected ? "log-model.worker-stopped" : "log-model.worker-unexpected-exit",
                    correlation: _correlation, code: code, observations: _pid,
                    level: expected ? FailureLog.Level.Info : FailureLog.Level.Error);
                _exitReported = true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                FailureLog.Write("log-model.worker-exit-code", ex, _correlation, _pid);
            }
        }
    }

    private void Abort()
    {
        try
        {
            if (_child.HasExited)
            {
                ReportWorkerExit();
                return;
            }
            Interlocked.Exchange(ref _aborted, 1);
            _child.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            FailureLog.Write("log-model.worker-kill", ex, _correlation, _pid);
        }
    }

    private void OnExit(object? sender, EventArgs e) => Abort();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit -= OnExit;
        _child.Exited -= OnWorkerExited;
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            Abort();
            if (!_child.WaitForExit(StopWaitMs))
            {
                FailureLog.Write("log-model.worker-stop-timeout", correlation: _correlation, code: _pid, elapsedMs: Elapsed(startedAt));
                throw new IOException("GPU 日志模型进程未退出，未替换模型包。");
            }
            ReportWorkerExit();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            FailureLog.Write("log-model.worker-wait-exit", ex, _correlation, _pid);
            throw;
        }
        finally
        {
            if (_stderrReading && !_stderrEnded.Task.Wait((int)Math.Clamp(StopWaitMs - Elapsed(startedAt), 0, ErrorDrainWaitMs)))
                FailureLog.Write("log-model.worker-stderr-drain-timeout", correlation: _correlation, code: _pid,
                    level: FailureLog.Level.Warning, elapsedMs: Elapsed(startedAt));
            ReportUnrecognizedErrorLines();
            _child.ErrorDataReceived -= OnWorkerErrorData;
            DisposeResource(_requests, "log-model.worker-close-request-pipe", _correlation, _pid);
            DisposeResource(_responses, "log-model.worker-close-response-pipe", _correlation, _pid);
            DisposeResource(_child, "log-model.worker-dispose-process", _correlation, _pid);
            DisposeResource(_verifiedFiles, "log-model.worker-release-model-files", _correlation, _pid);
        }
    }

    private static void DisposeResource(IDisposable? resource, string operation, string correlation, int? pid = null)
    {
        try { resource?.Dispose(); }
        catch (Exception error) { FailureLog.Write(operation, error, correlation, pid); }
    }

    internal static bool IsRuntimeFailure(Exception exception) => exception is IOException or InvalidDataException or
        UnauthorizedAccessException or InvalidOperationException or Win32Exception or OperationCanceledException or JsonException;
}

internal static class TaskLogModelWire
{
    internal const string WorkerArgument = "--task-log-model-worker";
    internal const string WorkerCorrelationVariable = "YOMORI_TASK_LOG_WORKER_CORRELATION";
    internal const int Ready = 0x594f4d47;
    internal const int MaxRequestBytes = 64 * 1024;
    internal const int MaxKeywords = 16;

    internal static void WriteResponse(BinaryWriter writer, int id, TaskLogModelJudgment judgment)
    {
        if (judgment.Label is < 0 or > 5) throw new InvalidDataException("Invalid GPU response label.");
        var boundary = judgment.Boundary;
        var structured = boundary is not null;
        if (structured && (!boundary!.IsStructurallyValid || boundary.Keywords.Count > MaxKeywords))
            throw new InvalidDataException("GPU response boundary is invalid.");
        writer.Write(id);
        writer.Write(judgment.Label);
        writer.Write((byte)(structured ? 1 : 0));
        writer.Write(structured ? (byte)boundary!.Scope : (byte)0);
        writer.Write(structured ? (byte)boundary!.Phase : (byte)0);
        writer.Write(structured ? (byte)boundary!.Outcome : (byte)0);
        writer.Write(structured ? boundary!.Keywords.Count : 0);
        if (structured)
            foreach (var keyword in boundary!.Keywords)
            {
                writer.Write(keyword.Start);
                writer.Write(keyword.Length);
            }
        writer.Flush();
    }

    internal static TaskLogModelJudgment ReadResponse(BinaryReader reader, int expectedId, string text)
    {
        var id = reader.ReadInt32();
        if (id != expectedId) throw new InvalidDataException("Invalid GPU response sequence.");
        return ReadResponsePayload(reader, text);
    }

    internal static TaskLogModelJudgment ReadResponsePayload(BinaryReader reader, string text)
    {
        var label = reader.ReadInt32();
        if (label is < 0 or > 5) throw new InvalidDataException("Invalid GPU response label.");
        var flags = reader.ReadByte();
        var scope = reader.ReadByte();
        var phase = reader.ReadByte();
        var outcome = reader.ReadByte();
        var count = reader.ReadInt32();
        if (flags is not (0 or 1) || scope > 2 || phase > 2 || outcome > 3 || count is < 0 or > MaxKeywords)
            throw new InvalidDataException("Invalid GPU response boundary.");
        if (flags == 0 && (scope != 0 || phase != 0 || outcome != 0 || count != 0))
            throw new InvalidDataException("Invalid GPU response boundary.");
        if (flags == 1 && (scope == 0 || phase == 0 || count == 0))
            throw new InvalidDataException("Invalid GPU response boundary.");
        if (flags == 1 && (scope > 2 || phase > 2 || (phase == 1 && outcome != 0) ||
            (phase == 2 && outcome is not (1 or 2 or 3))))
            throw new InvalidDataException("Invalid GPU response boundary.");
        var keywords = new List<TaskLogModelKeyword>(count);
        for (var index = 0; index < count; index++)
        {
            var start = reader.ReadInt32();
            var length = reader.ReadInt32();
            if (start < 0 || length <= 0 || start > text.Length - length)
                throw new InvalidDataException("Invalid GPU response keyword span.");
            if (string.IsNullOrWhiteSpace(text.Substring(start, length)))
                throw new InvalidDataException("Invalid GPU response keyword span.");
            keywords.Add(new(start, length));
        }
        var boundary = flags == 1
            ? new TaskLogBoundaryResult((TaskLogBoundaryScope)scope, (TaskLogBoundaryPhase)phase,
                (TaskLogBoundaryOutcome)outcome, keywords)
            : null;
        return new TaskLogModelJudgment(label, boundary);
    }

    internal static bool TryReadRequestId(Stream stream, out int id)
    {
        Span<byte> header = stackalloc byte[sizeof(int)];
        var count = stream.Read(header);
        id = 0;
        if (count == 0) return false;
        stream.ReadExactly(header[count..]);
        id = BinaryPrimitives.ReadInt32LittleEndian(header);
        return true;
    }

    internal static int SelectLabel(ReadOnlySpan<float> logits)
    {
        if (logits.Length != 6) throw new InvalidDataException("The model must return six logits.");
        var best = 0;
        for (var i = 0; i < logits.Length; i++)
        {
            if (!float.IsFinite(logits[i])) throw new InvalidDataException("Invalid GPU logit.");
            if (logits[i] > logits[best]) best = i;
        }
        double sum = 0;
        foreach (var value in logits) sum += Math.Exp((double)value - logits[best]);
        return 1.0 / sum >= .55 ? best : 0;
    }
}

internal readonly record struct TaskLogMiniYuanYuanLogits(float[] Sequence, float[] Keywords);

internal static class TaskLogMiniYuanYuanWire
{
    internal const int MaxTokens = 768;
    internal const int SequenceWidth = 16;
    internal const int KeywordWidth = 3;

    internal static void WriteRequest(BinaryWriter writer, int id, ReadOnlySpan<int> tokens)
    {
        if (id <= 0) throw new InvalidDataException("Invalid GPU request sequence.");
        if (tokens.Length is < 1 or > MaxTokens) throw new InvalidDataException("Invalid native GPU token count.");
        writer.Write(id);
        writer.Write(tokens.Length);
        foreach (var token in tokens) writer.Write(token);
        writer.Flush();
    }

    internal static TaskLogMiniYuanYuanLogits ReadResponse(BinaryReader reader, int expectedId, int tokenCount)
    {
        if (expectedId <= 0) throw new InvalidDataException("Invalid GPU response sequence.");
        if (tokenCount is < 1 or > MaxTokens) throw new InvalidDataException("Invalid native GPU token count.");
        var id = reader.ReadInt32();
        if (id != expectedId) throw new InvalidDataException("Invalid GPU response sequence.");
        var status = reader.ReadInt32();
        if (status != 0) throw new InvalidDataException($"Native GPU worker evaluation failed with status {status}.");
        var sequence = new float[SequenceWidth];
        for (var index = 0; index < sequence.Length; index++) sequence[index] = reader.ReadSingle();
        var keywords = new float[tokenCount * KeywordWidth];
        for (var index = 0; index < keywords.Length; index++) keywords[index] = reader.ReadSingle();
        return new(sequence, keywords);
    }
}
