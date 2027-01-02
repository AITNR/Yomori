using System.Text.Json;

namespace Yomori.Services;

internal sealed record SkyWindowMetadata(string Exe, string Reference, int Width, int Height, bool Foreground)
{
    internal int RemainingMs { get; init; }
    internal static IEnumerable<SkyWindowMetadata> Read(string data)
    {
        using var doc = JsonDocument.Parse(data);
        foreach (var item in doc.RootElement.GetProperty("windows").EnumerateArray())
        {
            if (!item.TryGetProperty("process_exe", out var image) || image.ValueKind != JsonValueKind.String ||
                image.GetString() is not { Length: >= 5 and <= 255 } exe || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                exe.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !item.TryGetProperty("window_ref", out var token) ||
                token.ValueKind != JsonValueKind.String || token.GetString() is not string reference || !WindowActivation.Token(reference) ||
                !item.GetProperty("visible").GetBoolean()) continue;
            var r = item.GetProperty("client_bounds");
            int w = checked(r[2].GetInt32() - r[0].GetInt32()), h = checked(r[3].GetInt32() - r[1].GetInt32());
            if (DirectFrameLayout.SupportsSize(w, h)) yield return new(exe, reference, w, h, item.GetProperty("foreground").GetBoolean())
            {
                RemainingMs = item.TryGetProperty("expires_in_ms", out var expires) && expires.TryGetInt32(out var ms) &&
                    ms is > 0 and <= 30000 ? ms : 0
            };
        }
    }
}
