using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

// Only the two isolated test executables share these messages. No production commands.
internal sealed record Hello(int Version, string Action);
internal sealed record RunState(string Batch, string Claim, string Status, int Starts, int Finishes);
internal sealed record Cursor(Guid Epoch, long Sequence);
internal sealed record RunUpdate(Cursor Position, RunState Run);
internal sealed record Replay(string Outcome, Cursor Watermark, RunUpdate[] Changes);
internal sealed record ControlHello(int Version, int HostPid, Guid Epoch);
internal sealed record ControlRequest(Guid Epoch, Guid Operation, string Action, string Target);
internal sealed record ControlReply(Guid Operation, string Outcome, RunState? Run = null, int Index = 0);
internal sealed record ControlReport(Guid Epoch, Guid Operation, RunState Run, double RestoreMs,
    double[] Queries, double[] Bookmarks);
internal sealed record NoticeHistory(string PreviousId, string? TaskId, string? ChannelId, string? BatchId, int Unread);
internal sealed record Snapshot(int HostPid, Guid Epoch, string Batch, string Claim,
    string Status, int Starts, int Finishes, long Connection, long Mount, long SimulatedFrame, NoticeHistory History);

internal sealed record Observation(Snapshot Snapshot, int Producer, string Pixel);
internal sealed record SampleReceipt(Guid Resource, int Frame, string Pixel);
internal sealed record FrameOffer(int Producer, Guid Resource, int Frame, bool Software, ulong Luid)
{
    internal string Name() => $@"Local\YomoriFixture_{Resource:N}";
    internal static void Check(int hr, string phase)
    {
        if (hr != 0) throw new InvalidOperationException($"D3D11 {phase} failed: 0x{hr:X8}");
    }
}

internal static class ProbeWire
{
    internal const int Version = 8;
    internal const int MaxBytes = 4096;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    internal static void CheckPeer(PipeStream pipe, Process expected, string image)
    {
        uint pid;
        bool found = pipe is NamedPipeServerStream
            ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid)
            : GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid);
        using var self = Process.GetCurrentProcess();
        if (!found || pid != expected.Id || expected.HasExited || expected.SessionId != self.SessionId ||
            !string.Equals(expected.MainModule?.FileName, Path.GetFullPath(image), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Unexpected probe peer");
    }

    internal static async Task WriteAsync<T>(Stream pipe, T value, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value);
        if (data.Length > MaxBytes) throw new InvalidDataException("Oversized probe message");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
        await pipe.WriteAsync(header, ct);
        await pipe.WriteAsync(data, ct);
    }

    internal static async Task<T> ReadAsync<T>(Stream pipe, CancellationToken ct) where T : class
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxBytes) throw new InvalidDataException("Invalid probe message size");
        var data = new byte[length];
        await pipe.ReadExactlyAsync(data, ct);
        return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException("Empty probe message");
    }
}
