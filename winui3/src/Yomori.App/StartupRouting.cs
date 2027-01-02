namespace Yomori;

// The only information a second desktop process can pass to the primary window.
// No paths, commands, permissions or free-form text cross the activation channel.
internal readonly record struct DesktopActivation(Guid? Workspace = null, Guid? Batch = null, bool Legacy = false,
    Guid? ReviewEpoch = null)
{
    internal const int Size = 34;

    internal bool IsValid => Workspace != Guid.Empty && Batch != Guid.Empty &&
        ReviewEpoch != Guid.Empty && (!Batch.HasValue || Workspace.HasValue) && (!Legacy || !Workspace.HasValue) &&
        (!ReviewEpoch.HasValue || Workspace.HasValue && !Batch.HasValue);

    internal byte[] Encode()
    {
        if (!IsValid) throw new ArgumentException("无效的窗口定位请求。");
        var bytes = new byte[Size];
        bytes[0] = 1;
        bytes[1] = (byte)(Legacy ? 1 : ReviewEpoch.HasValue ? 4 : Batch.HasValue ? 3 : Workspace.HasValue ? 2 : 0);
        Workspace?.TryWriteBytes(bytes.AsSpan(2, 16));
        (ReviewEpoch ?? Batch)?.TryWriteBytes(bytes.AsSpan(18, 16));
        return bytes;
    }

    internal static bool TryDecode(ReadOnlySpan<byte> bytes, out DesktopActivation activation)
    {
        activation = default;
        if (bytes.Length != Size || bytes[0] != 1 || bytes[1] > 4) return false;
        var workspace = new Guid(bytes.Slice(2, 16));
        var target = new Guid(bytes.Slice(18, 16));
        if ((bytes[1] >= 2) != (workspace != Guid.Empty) || (bytes[1] >= 3) != (target != Guid.Empty)) return false;
        activation = new(workspace == Guid.Empty ? null : workspace, bytes[1] == 3 ? target : null,
            bytes[1] == 1, bytes[1] == 4 ? target : null);
        return true;
    }
}

internal static class StartupRouting
{
    internal static bool TryParseDesktop(string[] args, out DesktopActivation activation)
    {
        activation = default;
        if (args.Length == 0) return true;
        if (args is ["--legacy-ui"])
        {
            activation = new(Legacy: true);
            return true;
        }
        if (args is not ["--host-workspace", var id, ..] || args.Length is not (2 or 4) ||
            id.Length is not (32 or 36) || !Guid.TryParseExact(id, id.Length == 32 ? "N" : "D", out var workspace) ||
            workspace == Guid.Empty) return false;
        if (args.Length == 2)
        {
            activation = new(workspace);
            return true;
        }
        if (args[2] == "--review-today")
        {
            if (args[3].Length != 32 || !Guid.TryParseExact(args[3], "N", out var epoch) || epoch == Guid.Empty) return false;
            activation = new(workspace, ReviewEpoch: epoch);
            return true;
        }
        if (args[2] != "--show-run" || args[3].Length != 32 ||
            !Guid.TryParseExact(args[3], "N", out var batch) || batch == Guid.Empty) return false;
        activation = new(workspace, batch);
        return true;
    }

    internal static bool IsModelWorker(string[] args, string option) =>
        args is [var key, var input, var output, { Length: 64 } digest] && key == option &&
        long.TryParse(input, out var read) && read > 0 && long.TryParse(output, out var write) && write > 0 &&
        read != write && digest.All(char.IsAsciiHexDigit);

    internal static bool IsLegacyAgent(string[] args)
    {
        const string bridge = "--bridge:";
        if (args.Length is not (1 or 2)) return false;
        var agent = Array.FindIndex(args, a => a.Equals("--rdp-agent", StringComparison.OrdinalIgnoreCase));
        if (agent < 0 || args.Length == 1) return agent >= 0;
        var option = args[1 - agent];
        return option.StartsWith(bridge, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(option[bridge.Length..]);
    }

    private static bool IsValue(string value) =>
        !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal);

    internal static bool IsRdpHost(string[] args)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (!seen.Add(key)) return false;
            if (key.Equals("--capture", StringComparison.OrdinalIgnoreCase)) continue;
            if (++i == args.Length || !IsValue(args[i])) return false;
            var value = args[i];
            switch (key.ToLowerInvariant())
            {
                case "--rdp-host" when value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0:
                case "--pipe":
                case "--owner" when long.TryParse(value, out var owner) && owner != 0:
                case "--parent-pid" when int.TryParse(value, out var pid) && pid > 0:
                    break;
                case "--geom":
                    if (value.Split(',') is not [var x, var y, var width, var height] ||
                        !int.TryParse(x, out _) || !int.TryParse(y, out _) ||
                        !int.TryParse(width, out var w) || w <= 0 || !int.TryParse(height, out var h) || h <= 0)
                        return false;
                    break;
                default:
                    return false;
            }
        }
        return seen.Contains("--rdp-host");
    }

    internal static bool IsGraphicsProbe(string[] args)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (!seen.Add(key)) return false;
            if (key == "--embed-vm")
            {
                if (i + 3 >= args.Length || !IsValue(args[i + 1]) || !IsValue(args[i + 2]) || !IsValue(args[i + 3]))
                    return false;
                i += 3;
                continue;
            }
            // 与各自的读取端保持相同的大小写规则，AVC420 开关由原生桥读取。
            if (key is "--embed-nokeys" or "--embed-nod3d" or "--embed-no-avc444-direct" or "--direct-gpu-no-present" ||
                key.Equals("--embed-avc420-only", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("--mstscax-inproc", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("--enable-direct-gpu", StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return args.Length != 0 && (!seen.Contains("--embed-nokeys") || seen.Contains("--embed-vm"));
    }
}

// A failed or cancelled offer is retried explicitly, never on every snapshot.
internal sealed class StartupWizard
{
    private Guid _lastOffer;
    private bool _showing;

    internal async Task<bool?> OfferAsync(Guid epoch, bool retry, Func<Action, Task> show)
    {
        if (_showing || epoch == Guid.Empty || (!retry && epoch == _lastOffer)) return null;
        _lastOffer = epoch;
        _showing = true;
        bool completed = false;
        try
        {
            await show(() => completed = true);
            return completed;
        }
        finally { _showing = false; }
    }
}
