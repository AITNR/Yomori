namespace Yomori.Services;

// Matches window_publisher.rs. Each aligned word is a cross-process atomic.
// The auto-reset event is only a hint. Slot ownership and sequence are authoritative.
internal static class VideoLayout
{
    internal const int Bytes = 192, Magic = 0x31564d59, Version = 1;
    internal const int Fps = 7, Stop = 8, HostBeat = 9, AgentBeat = 10, Published = 11, Busy = 12, End = 13;
    internal const long Free = 0, Writing = 1, Ready = 2, Reading = 3;
    internal static int Slot(int index) => index switch { 0 => 16, 1 => 20, _ => throw new ArgumentOutOfRangeException(nameof(index)) };
    internal static int Latest(long first, long second, long last) =>
        Math.Max(first, second) <= last ? -1 : first > second ? 0 : 1;
}
