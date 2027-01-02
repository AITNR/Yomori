using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("WebTargetFrameChecks")]

namespace Yomori.Transport;

// Private to three verified local processes. A generation is a rendezvous key, never a credential.
internal sealed record FrameBinding(Guid Workspace, Guid Epoch, string Channel, ObservationHostWindow Window)
{
    internal bool Valid => Workspace != Guid.Empty && Epoch != Guid.Empty && WebObservationHostWire.ValidChannel(Channel) &&
        Window is { Valid: true };
    internal string SelectorName => $"Yomori.WindowFrames.v1.{Workspace:N}.{Window.TargetGeneration:N}";
    internal string BridgeName(string server) => LocalPipe.Name(Workspace, server) + $".frames.v1.{Window.TargetGeneration:N}";
    public override string ToString() => nameof(FrameBinding);
}

internal sealed record FrameReview(Guid ReviewId, Guid DeviceId, Guid ConnectionId, DateTimeOffset ExpiresAt)
{
    // This deadline bounds opening, not the lifetime of an already approved observation.
    internal bool Fresh => ReviewId != Guid.Empty && DeviceId != Guid.Empty && ConnectionId != Guid.Empty &&
        ExpiresAt > DateTimeOffset.UtcNow && ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(30);
    public override string ToString() => nameof(FrameReview);
}

internal sealed record FrameOpen(string Role, string Build, int ControllerPid, int BridgePid,
    FrameBinding Binding, FrameReview Review)
{
    internal const string Protocol = "web-window-frames-v1";
    internal bool Matches(int host, int bridge, FrameBinding expected) => Role == Protocol && Build == LocalPipe.Build &&
        host > 0 && bridge > 0 && bridge != host && ControllerPid == host && BridgePid == bridge &&
        expected.Valid && Binding == expected && Review is { Fresh: true };
    public override string ToString() => nameof(FrameOpen);
}

// Fixed-width little-endian metadata followed by exactly one bounded Annex B access unit.
// Ticks come from the target's system performance counter. Each end has its own time origin.
internal readonly record struct FrameHeader(Guid Generation, ulong Sequence, long Ticks, long Frequency,
    int Width, int Height, bool KeyFrame, int Length)
{
    internal const int Size = 53, MaxBytes = 4 * 1024 * 1024;
    internal const byte Next = 1, Stop = 2, Opened = 3, Picture = 4, Stopping = 5, Released = 6, ReleaseFailed = 7;

    internal bool Valid(ObservationHostWindow window, ulong previous, long after) =>
        Length is > 0 and <= MaxBytes && Generation == window.TargetGeneration && Width == window.Width &&
        Height == window.Height && Sequence is > 0 and <= long.MaxValue && Sequence == previous + 1 &&
        (previous != 0 || KeyFrame) && Frequency == Stopwatch.Frequency && Ticks > after && Ticks <= Stopwatch.GetTimestamp();

    internal static long Microseconds(long ticks, long origin) =>
        checked((long)((Int128)(ticks - origin) * 1_000_000 / Stopwatch.Frequency));

    internal void Write(Span<byte> buffer)
    {
        Generation.TryWriteBytes(buffer);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[16..], Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[24..], Ticks);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[32..], Frequency);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[40..], Width);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[44..], Height);
        buffer[48] = KeyFrame ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(buffer[49..], Length);
    }

    internal static FrameHeader Read(ReadOnlySpan<byte> buffer) => buffer.Length != Size || buffer[48] > 1
        ? throw new InvalidDataException() : new(new Guid(buffer[..16]),
            BinaryPrimitives.ReadUInt64LittleEndian(buffer[16..]), BinaryPrimitives.ReadInt64LittleEndian(buffer[24..]),
            BinaryPrimitives.ReadInt64LittleEndian(buffer[32..]), BinaryPrimitives.ReadInt32LittleEndian(buffer[40..]),
            BinaryPrimitives.ReadInt32LittleEndian(buffer[44..]), buffer[48] == 1,
            BinaryPrimitives.ReadInt32LittleEndian(buffer[49..]));

    internal static async Task<byte> ByteAsync(Stream stream, CancellationToken ct)
    {
        var value = new byte[1];
        await stream.ReadExactlyAsync(value, ct).ConfigureAwait(false);
        return value[0];
    }
}
