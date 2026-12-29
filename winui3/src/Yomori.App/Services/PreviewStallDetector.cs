using System;
using System.Diagnostics;

namespace Yomori.Services;

internal sealed record PreviewStallSample(int Revision, int Width, int Height, long SourceMs, byte[] Luma);

// Main-controller logic only. The timestamp is the preview's QPC time, not the poll time.
internal sealed class PreviewStallDetector
{
    internal const int IntervalMs = 5_000;
    internal const int DurationMs = 60_000;
    internal const int RequestTimeoutMs = 3_000;
    internal const int MaxSourceLagMs = 1_500;
    internal const int Grid = 4;
    internal const int Tile = 16;
    internal const int Side = Grid * Tile;
    private const int MaxGapMs = 8_000;

    private readonly int _durationMs;
    internal long ObservedMs { get; private set; }
    internal int StableTiles { get; private set; }
    internal bool HasObservation => _baseline is not null;
    internal bool IsStalled => HasObservation && ObservedMs >= _durationMs;
    internal PreviewStallDetector(int seconds = 60)
    {
        if (seconds is < 60 or > 3600) throw new ArgumentOutOfRangeException(nameof(seconds));
        _durationMs = seconds * 1000;
    }
    private PreviewStallSample? _baseline;
    private PreviewStallSample? _alerted;
    private long _lastMs;

    internal static long NowMs() => (long)Stopwatch.GetElapsedTime(0).TotalMilliseconds;

    internal static bool IsFresh(long sourceMs, long requestedMs, long nowMs) =>
        sourceMs > 0 && sourceMs >= requestedMs && sourceMs <= nowMs &&
        nowMs - sourceMs <= MaxSourceLagMs && nowMs - requestedMs < RequestTimeoutMs;

    internal static bool IsFreshPaint(int sequence, int floor, int previouslyPresented, long arrival, long requested, long age)
    {
        var advance = unchecked((uint)(sequence - floor));
        return advance != 0 && advance < 0x80000000u && sequence != previouslyPresented &&
            arrival > requested && age >= 0 && age <= MaxSourceLagMs;
    }

    internal static bool IsFreshDirectSlot(ulong floor, ulong published, int realPresents)
        => published >= floor && published - floor >= 4 && realPresents >= 4;

    internal static byte[]? SampleCpu(byte[] bgra, uint width, uint height, uint stride)
    {
        if (width < 100 || height < 100 || width > 16_384 || height > 16_384 ||
            stride < width * 4 || (ulong)stride * height > (ulong)bgra.Length) return null;
        const int tile = Tile;
        const int grid = Grid;
        const int side = Side;
        var luma = new byte[side * side];
        for (var gy = 0; gy < grid; gy++)
        for (var gx = 0; gx < grid; gx++)
        {
            var sx = (int)width * (gx + 1) / 5 - tile / 2;
            var sy = (int)height * (gy + 1) / 5 - tile / 2;
            for (var y = 0; y < tile; y++)
            for (var x = 0; x < tile; x++)
            {
                var i = (sy + y) * (int)stride + (sx + x) * 4;
                luma[(gy * tile + y) * side + gx * tile + x] =
                    (byte)((29 * bgra[i] + 150 * bgra[i + 1] + 77 * bgra[i + 2]) >> 8);
            }
        }
        return luma;
    }

    internal void Interrupt()
    {
        _baseline = null;
        _lastMs = 0;
        ObservedMs = 0;
        StableTiles = 0;
    }

    internal bool Observe(PreviewStallSample next)
    {
        if (next.SourceMs <= 0 || next.Luma.Length != Side * Side || IsBlack(next.Luma) ||
            (_lastMs != 0 && next.SourceMs <= _lastMs))
        {
            Interrupt();
            return false;
        }

        if (_alerted is { } alerted && (!SamePictureSource(alerted, next) || CountStable(alerted.Luma, next.Luma) < 12))
            _alerted = null;

        var continuous = _lastMs != 0 && next.SourceMs - _lastMs <= MaxGapMs;
        _lastMs = next.SourceMs;
        if (!continuous || _baseline is not { } baseline ||
            !SamePictureSource(baseline, next) || (StableTiles = CountStable(baseline.Luma, next.Luma)) < 12)
        {
            _baseline = next;
            ObservedMs = 0;
            StableTiles = 0;
            return false;
        }
        ObservedMs = next.SourceMs - baseline.SourceMs;
        if (_alerted is not null || !IsStalled) return false;
        _alerted = next;
        return true;
    }

    internal static bool IsBlack(byte[] luma) => !Array.Exists(luma, value => value > 4);

    private static bool SamePictureSource(PreviewStallSample a, PreviewStallSample b) =>
        a.Revision == b.Revision && a.Width == b.Width && a.Height == b.Height;

    internal static int CountStable(byte[] a, byte[] b)
    {
        var stableTiles = 0;
        for (var gy = 0; gy < Grid; gy++)
        for (var gx = 0; gx < Grid; gx++)
        {
            var difference = 0;
            for (var y = gy * Tile; y < (gy + 1) * Tile; y++)
            for (var x = gx * Tile; x < (gx + 1) * Tile; x++)
            {
                var i = y * Side + x;
                difference += Math.Abs(a[i] - b[i]);
            }
            if (difference <= 4 * Tile * Tile) stableTiles++;
        }
        return stableTiles;
    }
}
