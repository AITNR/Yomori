using System.Text.Json;

namespace Yomori.Services;

// No device, GPU or real pipe. WorkspaceFrameReaderChecks exercises the wire
// protocol separately. Here a failed return happens AFTER the encode callback.
internal static class LocalFramePipe { internal const string Protocol = "window_pipe_v1"; }

internal sealed class WorkspaceFrameReader : IDisposable
{
    internal string Stream { get; init; } = "";
    internal string ChannelId => "test";
    internal string SessionGeneration => "generation";
    internal int Width => 800;
    internal int Height => 600;
    internal long AdapterLuid => 5;
    internal static bool Acknowledge;
    internal static Task<WorkspaceFrameReader> ConnectAsync(JsonElement status, CancellationToken ct) =>
        Task.FromResult(new WorkspaceFrameReader { Stream = status.GetProperty("stream").GetString()! });
    internal record struct Frame(long Version, long Sequence, long CapturedAtMs, string ResourceName);
    internal async Task ReadAsync(Func<Frame, CancellationToken, ValueTask> read, CancellationToken ct)
    {
        await read(new(4, 10, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "unused"), ct);
        if (!Acknowledge) throw new InvalidDataException();
    }
    public void Dispose() { }
}

internal sealed class DirectFrameSlot
{
    internal DirectFrameSlot(long adapter, int width, int height, string key, string producer, object? owner, string channel, bool video) { }
    internal void ConsumeReadOnly(string name, Action<IntPtr> consume) => consume(IntPtr.Zero);
}

// Legacy adapter members used only by the other implementation in SkyLivePorts.
internal abstract class WindowGpuCapture : SkyLiveSource
{
    internal WindowGpuCapture Window => throw new NotSupportedException();
    internal WindowGpuCapture Target => throw new NotSupportedException();
    internal WindowGpuCapture Server => throw new NotSupportedException();
    internal int Generation => throw new NotSupportedException();
    internal int Epoch => throw new NotSupportedException();
    internal ValueTask CommitObservation(int generation, int epoch, Func<ValueTask> start) => throw new NotSupportedException();
}
