using System.Text.Json;

namespace Yomori.Services;

internal sealed record FullscreenTicket(string Id, string Channel, string Generation, int Epoch, string Digest,
    string DesktopDigest, int Width, int Height, int Left, int Top, long Expires, string Reference, string Mode, string User)
{
    internal string? Validate(string id, string generation, string digest, int x, int y, long now, bool allowed) =>
        !allowed ? "CONTROL_DISABLED" : Id != id || now >= Expires ? "FRAME_STALE" :
        Generation != generation ? "SESSION_GENERATION_CHANGED" : Digest != digest ? "FRAME_DIGEST_MISMATCH" :
        x < 0 || y < 0 || x >= Width || y >= Height ? "POSITION_OUT_OF_BOUNDS" :
        Reference.Length == 0 ? "FOREGROUND_UNAVAILABLE" : null;

    internal static bool Fields(JsonElement args, params string[] allowed)
    {
        if (args.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return args.EnumerateObject().All(p => allowed.Contains(p.Name) && seen.Add(p.Name));
    }

    internal static int[]? Coordinates(JsonElement value, int count) =>
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == count &&
        value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out _))
            ? value.EnumerateArray().Select(v => v.GetInt32()).ToArray() : null;
}
