using System.IO.Pipes;
using System.Text.Json;

namespace Yomori.Services;

internal interface ITaskLogGpuRuntime : IDisposable
{
    string Device { get; }
    float[] Evaluate(TaskLogModelInput input);
}

internal static class TaskLogModelWorker
{
    internal static int Run(string[] args)
    {
        if (args.Length != 4 || !long.TryParse(args[1], out var readHandle) || readHandle <= 0 ||
            !long.TryParse(args[2], out var writeHandle) || writeHandle <= 0 || writeHandle == readHandle) return 2;
        var stage = "input pipes";
        try
        {
            using var requests = new AnonymousPipeClientStream(PipeDirection.In, args[1]);
            using var responses = new AnonymousPipeClientStream(PipeDirection.Out, args[2]);
            using var input = new BinaryReader(requests);
            using var output = new BinaryWriter(responses);
            stage = "verify package";
            if (TaskLogModelPackage.Current is not { } manifest || manifest.Sha256 != args[3]) return 3;
            using var lease = TaskLogModelPackage.LockVerifiedFiles(manifest);
            stage = "load Vulkan backend";
            using ITaskLogGpuRuntime runtime = manifest.Backend switch
            {
                "minimind3-q4_0" => new MiniMindTaskLogRuntime(TaskLogModelPackage.DirectoryPath),
                "vulkan-int8" => new VulkanInt8TaskLogRuntime(TaskLogModelPackage.DirectoryPath),
                _ => throw new InvalidDataException("Unsupported backend."),
            };
            stage = "GPU startup smoke";
            // Exercise the full input-to-GPU path before advertising readiness.
            _ = TaskLogModelWire.SelectLabel(runtime.Evaluate(new("", "窗口句柄无效，截图重试", [])));
            Console.Error.WriteLine($"Yomori GPU log model: ready {manifest.Backend} on {runtime.Device}");
            output.Write(TaskLogModelWire.Ready); output.Flush();
            stage = "score request";
            while (true)
            {
                int id;
                try { id = input.ReadInt32(); }
                catch (EndOfStreamException) { return 0; }
                var length = input.ReadInt32();
                if (length <= 0 || length > TaskLogModelWire.MaxRequestBytes) return 4;
                var bytes = input.ReadBytes(length);
                if (bytes.Length != length) return 4;
                var row = JsonSerializer.Deserialize<TaskLogModelInput>(bytes);
                if (row is null || row.Text is null || row.Task is null || row.Context is null ||
                    row.Context.Length > 4 || row.Context.Any(value => value is null)) return 4;
                var label = TaskLogModelWire.SelectLabel(runtime.Evaluate(row));
                output.Write(id); output.Write(label); output.Flush();
            }
        }
        catch (Exception ex)
        {
            // No log input, paths or exception messages are written by the worker.
            Console.Error.WriteLine($"Yomori GPU log model: unavailable at {stage} ({ex.GetType().Name})");
            return 5;
        }
    }
}
