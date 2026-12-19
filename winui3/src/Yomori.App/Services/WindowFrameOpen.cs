using System.Globalization;
using System.Text.Json;

namespace Yomori.Services;

internal readonly record struct WindowFrameOpen(string Channel, string Exe, long Luid,
    string? Access = null, string? Reference = null, string Format = "d3d11", string? Lease = null, long? AfterInputSequence = null)
{
    internal static bool TryParse(JsonElement args, out WindowFrameOpen request, string mode = "pipe")
    {
        request = default;
        if (args.ValueKind != JsonValueKind.Object) return false;
        string? channel = null, exe = null, adapter = null, access = null, reference = null, format = null, lease = null;
        long? after = null;
        foreach (var field in args.EnumerateObject())
        {
            if (field.Name == "after_input_sequence")
            {
                if (mode != "png" || after.HasValue || field.Value.ValueKind != JsonValueKind.Number ||
                    !field.Value.TryGetInt64(out var sequence) || sequence <= 0) return false;
                after = sequence;
                continue;
            }
            if (field.Value.ValueKind != JsonValueKind.String) return false;
            var value = field.Value.GetString();
            if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Any(char.IsControl)) return false;
            switch (field.Name)
            {
                case "channel_id" when channel == null: channel = value; break;
                case "process_exe" when exe == null: exe = value; break;
                case "window_ref" when reference == null && WindowActivation.Token(value): reference = value; break;
                case "access" when access == null && (value == "observe" || mode != "pipe" && value == "control"): access = value; break;
                case "format" when mode == "slot" && format == null && value is "bgra8" or "d3d11": format = value; break;
                case "lease_id" when mode == "png" && lease == null: lease = value; break;
                case "adapter_luid" when adapter == null: adapter = value; break;
                default: return false;
            }
        }
        if (channel == null || exe == null || exe.Length is < 5 or > 255 ||
            !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || exe.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
            !long.TryParse(adapter, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) ||
            id == 0 || adapter != id.ToString(CultureInfo.InvariantCulture)) return false;
        if (access == null && (reference != null || format != null || mode == "png") || lease != null && access != "control") return false;
        if (after.HasValue && (access != "control" || lease == null)) return false;
        request = new(channel, exe, id, access, reference, format ?? "d3d11", lease, after);
        return true;
    }
}
