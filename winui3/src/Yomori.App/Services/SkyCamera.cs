using System.Text.Json.Nodes;

namespace Yomori.Services;

// This adapter belongs to the supervised single-window path, not the shared pointer parser.
internal static class SkyCamera
{
    internal static bool Bracketed(long previous, long captured, long current) =>
        previous > 0 && previous < captured && captured <= current && current - previous <= 550 * TimeSpan.TicksPerMillisecond;

    internal static int Scale(int n, int gain)
    {
        if (n is < -240 or > 240) throw new SkyRefusal(SkyDeny.Position);
        return Math.Clamp((int)Math.Round(n * gain / 100d), -240, 240);
    }

    internal static JsonObject Horizontal(JsonObject body, bool single, int held)
    {
        static int Relative(JsonNode? axis) => axis is JsonObject { Count: 1 } o &&
            o["relative"] is JsonValue v && v.TryGetValue<int>(out int n) ? n : throw new SkyRefusal(SkyDeny.Shape);
        if (!single || held != 0 || body["type"]?.GetValue<string>() != "move" ||
            body.Any(pair => pair.Key is not ("type" or "x" or "y"))) throw new SkyRefusal(SkyDeny.Policy);
        int dx = Relative(body["x"]);
        if (dx == 0 || body.ContainsKey("y") && Relative(body["y"]) != 0) throw new SkyRefusal(SkyDeny.Position);
        return new JsonObject { ["type"] = "move_relative", ["dx"] = dx, ["dy"] = 0 };
    }
}

// Owned by one video publication. Never attach samples to a command, log or RTC packet.
internal sealed class CameraSample(string binding, long epoch, long ticks, int width, int height, byte[] rows)
{
    internal long Ticks => ticks;
    internal string Binding => binding;
    internal long Epoch => epoch;
    internal int Width => width;
    internal int Height => height;
    internal byte[] Rows => rows;
    internal bool Follows(CameraSample earlier) => ticks > earlier.Ticks && epoch == earlier.Epoch &&
        binding == earlier.Binding && width == earlier.Width && height == earlier.Height;
}

internal enum CameraMotion { Unknown, Still, Left, Right }

internal static partial class CameraFeedback
{
    internal const int Rows = 16, MaxWidth = 1920;

    // Compare the same two off-centre bands on each scanline. A right pan moves
    // background to the left: after[x] best matches before[x + positive offset].
    internal static CameraMotion Measure(CameraSample before, CameraSample after)
    {
        int width = Math.Min(before.Width, MaxWidth);
        if (!after.Follows(before) || width < 640 || before.Height < 360 ||
            before.Rows.Length != width * Rows || after.Rows.Length != width * Rows) return CameraMotion.Unknown;
        int Scale(int pixels) => (pixels * width + MaxWidth / 2) / MaxWidth;
        int radius = Scale(256), length = Scale(460), tolerance = Scale(4), exclusion = Scale(18);
        Span<int> votes = stackalloc int[6];
        votes.Clear();
        int valid = 0;
        for (int side = 0; side < 2; side++)
        {
            int start = Scale(side == 0 ? 300 : 1160);
            for (int y = 0; y < Rows; y++)
            {
                int pos = y * width + start;
                var reference = after.Rows.AsSpan(pos, length);
                var search = before.Rows.AsSpan(pos - radius, length + radius * 2);
                if (Offset(search, reference, radius, exclusion) is not int delta) continue;
                votes[side * 3 + (Math.Abs(delta) <= tolerance ? 0 : delta < 0 ? 1 : 2)]++;
                valid++;
            }
        }
        if (valid < 12) return CameraMotion.Unknown;
        for (int i = 0; i < 3; i++)
        {
            int left = votes[i], right = votes[i + 3];
            // A supermajority outside the dead zone also places the median outside it.
            if (left >= 3 && right >= 3 && (left + right) * 4 >= valid * 3)
                return i == 0 ? CameraMotion.Still : i == 1 ? CameraMotion.Left : CameraMotion.Right;
        }
        return CameraMotion.Unknown;
    }

    // Normalized cross-correlation, with rolling sums for the sliding window.
    // At most 513 offsets x 460 samples. Reject flat or repeating textures.
    private static int? Offset(ReadOnlySpan<byte> search, ReadOnlySpan<byte> reference, int radius, int exclusion)
    {
        int n = reference.Length, sum = 0, square = 0, window = 0, energy = 0;
        for (int j = 0; j < n; ++j)
        {
            int a = reference[j], b = search[j];
            sum += a; square += a * a; window += b; energy += b * b;
        }
        double variance = square - (double)sum * sum / n;
        if (variance < 22500d * n / 460) return null;
        Span<double> scores = stackalloc double[2 * radius + 1];
        int peak = 0;
        for (int i = 0; i < scores.Length; ++i)
        {
            if (i > 0)
            {
                int a = search[i - 1], b = search[i + n - 1];
                window += b - a; energy += b * b - a * a;
            }
            double v = energy - (double)window * window / n;
            int dot = 0;
            for (int j = 0; j < n; ++j) dot += reference[j] * search[i + j];
            scores[i] = v <= 0 ? -1 : (dot - (double)sum * window / n) / Math.Sqrt(variance * v);
            if (scores[i] > scores[peak]) peak = i;
        }
        if (peak == 0 || peak == scores.Length - 1 || scores[peak] <= .68) return null;
        for (int i = 0; i < scores.Length; ++i)
            if (Math.Abs(i - peak) > exclusion && scores[peak] - scores[i] <= .045) return null;
        return peak - radius;
    }
}

internal sealed class CameraProof(CameraSample baseline, int dx, long floor)
{
    private long _last = Math.Max(baseline.Ticks, floor);
    private int _matches;
    internal bool? Observe(CameraSample? frame)
    {
        if (frame == null || !frame.Follows(baseline)) return false;
        if (frame.Ticks <= _last) return null;
        _last = frame.Ticks;
        var motion = CameraFeedback.Measure(baseline, frame);
        if (motion is CameraMotion.Unknown or CameraMotion.Still) { _matches = 0; return null; }
        if (motion != (dx > 0 ? CameraMotion.Right : CameraMotion.Left)) return false;
        return ++_matches >= 2 ? true : null;
    }
}
