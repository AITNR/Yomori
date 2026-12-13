using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace Yomori.Services;

internal sealed class TaskLogModelProcess : IDisposable
{
    private readonly Process _child;
    private readonly AnonymousPipeServerStream _requests, _responses;
    private int _aborted;
    private int _serial;
    private int _disposed;

    private TaskLogModelProcess(Process child, AnonymousPipeServerStream requests, AnonymousPipeServerStream responses)
    {
        (_child, _requests, _responses) = (child, requests, responses);
        AppDomain.CurrentDomain.ProcessExit += OnExit;
    }

    internal bool IsAlive => Volatile.Read(ref _aborted) == 0 && !_child.HasExited;

    internal static async Task<TaskLogModelProcess?> StartAsync(TaskLogModelPackage.Manifest manifest, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var exe = Path.Combine(AppContext.BaseDirectory, "Yomori.exe");
        var requests = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var responses = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        TaskLogModelProcess? worker = null;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true };
            start.ArgumentList.Add(TaskLogModelWire.WorkerArgument);
            start.ArgumentList.Add(requests.GetClientHandleAsString());
            start.ArgumentList.Add(responses.GetClientHandleAsString());
            start.ArgumentList.Add(manifest.Sha256);
            var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start GPU worker.");
            worker = new TaskLogModelProcess(child, requests, responses);
            requests.DisposeLocalCopyOfClientHandle();
            responses.DisposeLocalCopyOfClientHandle();
            child.ErrorDataReceived += (_, e) =>
            {
                if (e.Data?.StartsWith("Yomori GPU log model: ", StringComparison.Ordinal) == true)
                    TaskLogModel.Report(e.Data);
            };
            child.BeginErrorReadLine();
            child.BeginOutputReadLine();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var startup = Task.Run(() => new BinaryReader(responses, System.Text.Encoding.UTF8, leaveOpen: true).ReadInt32());
            if (await startup.WaitAsync(deadline.Token).ConfigureAwait(false) != TaskLogModelWire.Ready || !worker.IsAlive)
                throw new InvalidDataException("GPU worker was not ready.");
            return worker;
        }
        catch
        {
            if (worker is not null) worker.Dispose();
            else { requests.Dispose(); responses.Dispose(); }
            throw;
        }
    }

    internal async Task<int?> ScoreAsync(TaskLogModelInput input, CancellationToken cancellation)
    {
        if (!IsAlive || cancellation.IsCancellationRequested) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(input);
        if (bytes.Length > TaskLogModelWire.MaxRequestBytes) return null;
        var id = ++_serial;
        if (cancellation.IsCancellationRequested) return null;
        // Windows anonymous pipes are synchronous. WaitAsync bounds the caller; terminate
        // the worker after a broken exchange instead of reusing a desynchronized pipe.
        var exchange = Task.Run(() =>
        {
            using var output = new BinaryWriter(_requests, System.Text.Encoding.UTF8, leaveOpen: true);
            output.Write(id); output.Write(bytes.Length); output.Write(bytes); output.Flush();
            using var reply = new BinaryReader(_responses, System.Text.Encoding.UTF8, leaveOpen: true);
            if (reply.ReadInt32() != id) throw new InvalidDataException("Invalid GPU response sequence.");
            var label = reply.ReadInt32();
            return label is >= 0 and <= 5 ? label : throw new InvalidDataException("Invalid GPU response label.");
        });
        try { return await exchange.WaitAsync(cancellation).ConfigureAwait(false); }
        catch (Exception ex) when (IsRuntimeFailure(ex))
        {
            if (Volatile.Read(ref _aborted) == 0)
                TaskLogModel.Report($"GPU 日志模型推理已中止（{ex.GetType().Name}），已回退到原有日志显示。");
            Abort();
            _ = exchange.ContinueWith(fault => _ = fault.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return null;
        }
    }

    private void Abort()
    {
        Interlocked.Exchange(ref _aborted, 1);
        try { if (!_child.HasExited) _child.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    private void OnExit(object? sender, EventArgs e) => Abort();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit -= OnExit;
        try
        {
            Abort();
            if (!_child.WaitForExit(2000)) throw new IOException("GPU 日志模型进程未退出，未替换模型包。");
        }
        finally { _requests.Dispose(); _responses.Dispose(); _child.Dispose(); }
    }

    internal static bool IsRuntimeFailure(Exception exception) => exception is IOException or InvalidDataException or
        UnauthorizedAccessException or InvalidOperationException or Win32Exception or OperationCanceledException or JsonException;
}

internal static class TaskLogModelWire
{
    internal const string WorkerArgument = "--task-log-model-worker";
    internal const int Ready = 0x594f4d47;
    internal const int MaxRequestBytes = 64 * 1024;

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
