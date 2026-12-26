using System.IO.Pipes;
using System.Text.Json;

namespace Yomori.Services;

internal interface ITaskLogGpuRuntime : IDisposable
{
    string Device { get; }
    TaskLogModelJudgment Evaluate(TaskLogModelInput input);
}

internal sealed class TaskLogGpuException(string operation, int result, string message) : InvalidOperationException(message)
{
    internal string Operation { get; } = operation;
    internal int Result { get; } = result;
}

internal static class TaskLogModelWorker
{
    internal static int Run(string[] args)
    {
        var correlation = Guid.TryParseExact(Environment.GetEnvironmentVariable(TaskLogModelWire.WorkerCorrelationVariable),
            "N", out var workerId) ? workerId.ToString("N") : Guid.NewGuid().ToString("N");
        if (args.Length != 4 || !long.TryParse(args[1], out var readHandle) || readHandle <= 0 ||
            !long.TryParse(args[2], out var writeHandle) || writeHandle <= 0 || writeHandle == readHandle)
        {
            FailureLog.Write("log-model.worker-invalid-pipes", correlation: correlation, code: 2);
            return 2;
        }
        var stage = "log-model.worker-open-pipes";
        int? activeRequest = null;
        try
        {
            using var requests = new AnonymousPipeClientStream(PipeDirection.In, args[1]);
            using var responses = new AnonymousPipeClientStream(PipeDirection.Out, args[2]);
            using var input = new BinaryReader(requests);
            using var output = new BinaryWriter(responses);
            stage = "log-model.worker-verify-package";
            if (TaskLogModelPackage.Current is not { } manifest || manifest.Sha256 != args[3])
            {
                FailureLog.Write("log-model.worker-package-mismatch", correlation: correlation, code: 3);
                return 3;
            }
            using var lease = TaskLogModelPackage.LockVerifiedFiles(manifest);
            stage = "log-model.worker-load-vulkan";
            using ITaskLogGpuRuntime runtime = manifest.Backend switch
            {
                "minimind3-q4_0" => new MiniMindTaskLogRuntime(TaskLogModelPackage.DirectoryPath),
                "vulkan-int8" => new VulkanInt8TaskLogRuntime(TaskLogModelPackage.DirectoryPath),
                "miniyuanyuan-15f-vulkan" => new MiniYuanYuanTaskLogRuntime(TaskLogModelPackage.DirectoryPath),
                "miniyuanyuan-16e-vulkan" => new MiniYuanYuanTaskLogRuntime(TaskLogModelPackage.DirectoryPath),
                _ => throw new InvalidDataException("Unsupported backend."),
            };
            stage = "log-model.worker-smoke";
            // Exercise the full input-to-GPU path before advertising readiness.
            _ = runtime.Evaluate(new("", "窗口句柄无效，截图重试", []));
            stage = "log-model.worker-write-ready";
            output.Write(TaskLogModelWire.Ready); output.Flush();
            WriteStatus(Console.Error, $"Yomori GPU log model: ready {manifest.Backend} on {runtime.Device}", correlation);
            while (true)
            {
                activeRequest = null;
                stage = "log-model.worker-read-request-id";
                if (!TaskLogModelWire.TryReadRequestId(requests, out var id))
                {
                    stage = "log-model.worker-close";
                    return 0;
                }
                if (id <= 0)
                {
                    FailureLog.Write("log-model.worker-invalid-request-id", correlation: correlation, code: id);
                    return 4;
                }
                activeRequest = id;
                stage = "log-model.worker-read-request-length";
                var length = input.ReadInt32();
                if (length <= 0 || length > TaskLogModelWire.MaxRequestBytes)
                {
                    FailureLog.Write("log-model.worker-request-length", correlation: correlation, code: length);
                    return 4;
                }
                stage = "log-model.worker-read-request-data";
                var bytes = input.ReadBytes(length);
                if (bytes.Length != length)
                {
                    FailureLog.Write("log-model.worker-request-truncated", correlation: correlation, code: id, observations: bytes.Length);
                    return 4;
                }
                stage = "log-model.worker-parse-request";
                var row = JsonSerializer.Deserialize<TaskLogModelInput>(bytes);
                if (row is null || row.Text is null || row.Task is null || row.Context is null ||
                    row.Context.Length > 4 || row.Context.Any(value => value is null))
                {
                    FailureLog.Write("log-model.worker-request-schema", correlation: correlation, code: id);
                    return 4;
                }
                stage = "log-model.worker-evaluate";
                var judgment = runtime.Evaluate(row);
                stage = "log-model.worker-write-response";
                TaskLogModelWire.WriteResponse(output, id, judgment);
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation, code: activeRequest);
            if (ex is TaskLogGpuException gpuError)
                FailureLog.Write(gpuError.Operation, correlation: correlation, code: gpuError.Result, observations: activeRequest);
            // No log input, paths or exception messages are written by the worker.
            WriteStatus(Console.Error, $"Yomori GPU log model: unavailable at {stage} ({ex.GetType().Name})", correlation, activeRequest);
            return 5;
        }
        finally { FailureLog.FlushPending(force: true); }
    }

    internal static void WriteStatus(TextWriter writer, string status, string correlation, int? requestId = null)
    {
        try { writer.WriteLine(status); }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            FailureLog.Write("log-model.worker-write-stderr", error, correlation, requestId, FailureLog.Level.Warning);
        }
    }
}
