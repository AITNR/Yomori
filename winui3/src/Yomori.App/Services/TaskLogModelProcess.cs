using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace Yomori.Services;

internal sealed class TaskLogModelProcess : IDisposable
{
    private readonly Process _child;
    private readonly AnonymousPipeServerStream _requests, _responses;
    private readonly string _correlation;
    private readonly int _pid;
    private int _aborted;
    private int _exitReported;
    private int _serial;
    private int _disposed;

    private TaskLogModelProcess(Process child, AnonymousPipeServerStream requests, AnonymousPipeServerStream responses, string correlation)
    {
        (_child, _requests, _responses) = (child, requests, responses);
        _correlation = correlation;
        _pid = child.Id;
        AppDomain.CurrentDomain.ProcessExit += OnExit;
    }

    internal bool IsAlive => Volatile.Read(ref _aborted) == 0 && !_child.HasExited;

    internal static async Task<TaskLogModelProcess> StartAsync(TaskLogModelPackage.Manifest manifest, string correlation, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var startedAt = Stopwatch.GetTimestamp();
        var stage = "log-model.worker-create-pipes";
        AnonymousPipeServerStream? requests = null;
        AnonymousPipeServerStream? responses = null;
        TaskLogModelProcess? worker = null;
        try
        {
            requests = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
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
            var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start GPU worker.");
            worker = new TaskLogModelProcess(child, requests, responses, correlation);
            stage = "log-model.worker-bind-pipes";
            requests.DisposeLocalCopyOfClientHandle();
            responses.DisposeLocalCopyOfClientHandle();
            stage = "log-model.worker-monitor";
            child.Exited += worker.OnWorkerExited;
            child.EnableRaisingEvents = true;
            child.ErrorDataReceived += (_, e) =>
            {
                if (e.Data?.StartsWith("Yomori GPU log model: ", StringComparison.Ordinal) == true)
                    TaskLogModel.Report(e.Data, correlation);
            };
            child.BeginErrorReadLine();
            child.BeginOutputReadLine();
            stage = "log-model.worker-read-ready";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var startup = Task.Run(() =>
            {
                using var reader = new BinaryReader(responses, System.Text.Encoding.UTF8, leaveOpen: true);
                return reader.ReadInt32();
            });
            int ready;
            try { ready = await startup.WaitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                stage = "log-model.worker-ready-timeout";
                _ = ObserveLateFaultAsync(startup, "log-model.worker-ready-after-cancel", correlation, worker._pid, startedAt);
                throw;
            }
            if (ready != TaskLogModelWire.Ready || !worker.IsAlive)
            {
                stage = "log-model.worker-invalid-ready";
                if (ready != TaskLogModelWire.Ready)
                    FailureLog.Write("log-model.worker-ready-marker", correlation: correlation, code: ready, observations: worker._pid);
                throw new InvalidDataException("GPU worker was not ready.");
            }
            return worker;
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException || !stop.IsCancellationRequested)
                FailureLog.Write(stage, error, correlation, elapsedMs: Elapsed(startedAt));
            if (worker is not null) worker.Dispose();
            else
            {
                DisposeResource(requests, "log-model.worker-close-request-pipe", correlation);
                DisposeResource(responses, "log-model.worker-close-response-pipe", correlation);
            }
            throw;
        }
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
        catch (OperationCanceledException) when (task.IsCanceled) { }
        catch (Exception error)
        {
            FailureLog.Write(operation, error, correlation, subject, FailureLog.Level.Warning, elapsedMs: Elapsed(startedAt));
        }
    }

    private static long Elapsed(long startedAt) => (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

    private void OnWorkerExited(object? sender, EventArgs e) => ReportWorkerExit();

    private void ReportWorkerExit()
    {
        if (Volatile.Read(ref _exitReported) != 0) return;
        try
        {
            if (!_child.HasExited) return;
            var code = _child.ExitCode;
            if (Interlocked.Exchange(ref _exitReported, 1) != 0) return;
            var expected = Volatile.Read(ref _aborted) != 0;
            FailureLog.Write(expected ? "log-model.worker-stopped" : "log-model.worker-unexpected-exit",
                correlation: _correlation, code: code, observations: _pid,
                level: expected ? FailureLog.Level.Info : FailureLog.Level.Error);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            if (Volatile.Read(ref _exitReported) == 0)
                FailureLog.Write("log-model.worker-exit-code", ex, _correlation, _pid);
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
        try
        {
            Abort();
            if (!_child.WaitForExit(2000))
            {
                FailureLog.Write("log-model.worker-stop-timeout", correlation: _correlation, code: _pid, elapsedMs: 2000);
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
