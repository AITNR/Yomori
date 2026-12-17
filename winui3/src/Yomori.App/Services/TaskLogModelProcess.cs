using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace Yomori.Services;

internal sealed class TaskLogModelProcess : IDisposable
{
    private const int StopWaitMs = 2000;
    private const int ErrorDrainWaitMs = 250;
    private const string StatusPrefix = "Yomori GPU log model: ";
    private readonly Process _child;
    private readonly AnonymousPipeServerStream _requests, _responses;
    private readonly string _correlation;
    private readonly int _pid;
    private readonly object _exitGate = new();
    private readonly TaskCompletionSource _stderrEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stderrReading;
    private long _unrecognizedErrorLines;
    private int _aborted;
    private bool _exitReported;
    private int _serial;
    private int _disposed;

    private TaskLogModelProcess(Process child, int pid, AnonymousPipeServerStream requests, AnonymousPipeServerStream responses, string correlation)
    {
        (_child, _requests, _responses) = (child, requests, responses);
        _correlation = correlation;
        _pid = pid;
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
        try
        {
            stop.ThrowIfCancellationRequested();
            stage = "log-model.worker-create-request-pipe";
            requests = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            stage = "log-model.worker-create-response-pipe";
            responses = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            stage = "log-model.worker-start";
            var exe = Path.Combine(AppContext.BaseDirectory, "Yomori.exe");
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true };
            start.ArgumentList.Add(TaskLogModelWire.WorkerArgument);
            start.ArgumentList.Add(requests.GetClientHandleAsString());
            start.ArgumentList.Add(responses.GetClientHandleAsString());
            start.ArgumentList.Add(manifest.Sha256);
            start.Environment[TaskLogModelWire.WorkerCorrelationVariable] = correlation;
            child = (launch is null ? Process.Start(start) : launch(start)) ??
                throw new InvalidOperationException("Could not start GPU worker.");
            stage = "log-model.worker-register-process";
            pid = child.Id;
            worker = new TaskLogModelProcess(child, pid.Value, requests, responses, correlation);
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
            }
            throw;
        }
    }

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

    internal async Task<int?> ScoreAsync(TaskLogModelInput input, CancellationToken deadline,
        CancellationToken sessionStop, CancellationToken callerCancellation)
    {
        deadline.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(input);
        if (bytes.Length > TaskLogModelWire.MaxRequestBytes)
        {
            FailureLog.Write("log-model.request-too-large", correlation: _correlation, code: bytes.Length);
            return null;
        }
        var id = _serial = _serial == int.MaxValue ? 1 : _serial + 1;
        deadline.ThrowIfCancellationRequested();
        var startedAt = Stopwatch.GetTimestamp();
        var stage = "log-model.exchange-write";
        // Windows anonymous pipes are synchronous. WaitAsync bounds the caller; terminate
        // the worker after a broken exchange instead of reusing a desynchronized pipe.
        var exchange = Task.Run(() =>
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
            var label = reply.ReadInt32();
            if (label is >= 0 and <= 5) return label;
            stage = "log-model.exchange-invalid-label";
            FailureLog.Write("log-model.response-label-value", correlation: _correlation, code: label, observations: id);
            throw new InvalidDataException("Invalid GPU response label.");
        });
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
