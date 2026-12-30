using System.Text.Json;

namespace Yomori.Services;

internal readonly record struct WindowActivation(string Channel, string Exe, McpCallFrame? Command = null)
{
    internal static bool Token(string value) => McpInputBatch.WindowToken(value);
    internal static bool TryParse(JsonElement args, out WindowActivation request, string mode = "activate")
    {
        request = default;
        if (args.ValueKind != JsonValueKind.Object) return false;
        string? channel = null, exe = null;
        string? method = null, reference = null, ticket = null;
        int? x = null, y = null;
        foreach (var field in args.EnumerateObject())
        {
            if (field.Name is "x" or "y")
            {
                if (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetInt32(out var n) || n < 0) return false;
                if (field.Name == "x" && x == null) x = n;
                else if (field.Name == "y" && y == null) y = n;
                else return false;
                continue;
            }
            if (field.Value.ValueKind != JsonValueKind.String) return false;
            var value = field.Value.GetString();
            if (string.IsNullOrWhiteSpace(value) || value.Trim() != value || value.Any(char.IsControl)) return false;
            switch (field.Name)
            {
                case "channel_id" when channel == null: channel = value; break;
                case "process_exe" when exe == null: exe = value; break;
                case "method" when mode == "activate" && method == null && value is "foreground" or "restore" or "pointer": method = value; break;
                case "window_ref" when mode != "list" && reference == null && Token(value): reference = value; break;
                case "ticket" when ticket == null && Token(value): ticket = value; break;
                default: return false;
            }
        }
        if (channel == null || exe == null || exe.Length is < 5 or > 255 ||
            !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            exe.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) return false;
        bool point = mode == "pick" || method == "pointer";
        if (point != x.HasValue || point != y.HasValue || (method == "pointer") != (ticket != null)) return false;
        var v2 = mode != "activate" || method != null || reference != null;
        request = new(channel, exe, !v2 ? null : new McpCallFrame { Op = mode == "list" ? "windows_list" : "window_v2_action",
            ProcessExe = exe, Button = mode == "pick" ? "pick" : method ?? "foreground", Key = reference ?? "", Text = ticket ?? "", X = x ?? 0, Y = y ?? 0 });
        return true;
    }
}

public sealed partial class AgentSessionServer
{
    internal bool SupportsVideoActivation => Implementation == "rust" &&
        Yomori.Models.AgentVersionInfo.IsAtLeast(AgentVersion, "3.2.25");

    // This is an internal receipt, not a window/input binding. Forward only the
    // public activation status; no internal video identifiers leave the controller.
    internal static bool TryVideoReceipt(McpReplyFrame reply, string[] bindings, bool v2, out HashSet<string> kept)
    {
        kept = new(StringComparer.Ordinal);
        if (!reply.Ok || reply.DeliveryUncertain || reply.WindowBinding != null || reply.FrameSeq != 0 ||
            bindings.Length is < 1 or > 8 || reply.Data is not { Length: <= 32 } data) return false;
        int colon = data.IndexOf(':');
        if (colon < 0 || data[..colon] is not ("activated" or "already_foreground") ||
            !byte.TryParse(data.AsSpan(colon + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var mask) || mask >= 1 << bindings.Length) return false;
        for (var i = 0; i < bindings.Length; i++)
            if ((mask & (1 << i)) != 0) kept.Add(bindings[i]);
        var status = data[..colon];
        reply.Data = v2 ? JsonSerializer.Serialize(new { status = "foreground", foreground = true,
            restored = false, dispatched = status == "activated", released = false, requiresObservation = true }) : status;
        return true;
    }

    internal async Task<McpReplyFrame> ActivateWindowAsync(string generation, int epoch, uint windowsSession,
        string exe, Func<bool> allowed, Action retire, CancellationToken lifetime, McpCallFrame? command = null,
        Func<int, string[]>? snapshotVideos = null, Action<int, IReadOnlySet<string>>? finishVideos = null)
    {
        static McpReplyFrame Reject(string reason) => new() { Error = reason };
        if (_session is not { IsFresh: true, SupportsMcpDesktop: true } s || s.Generation != generation ||
            s.WindowsSession <= 0 || s.WindowsSession != windowsSession) return Reject("WINDOW_SESSION_CHANGED");
        bool Valid() => !lifetime.IsCancellationRequested && IsCurrent(s) &&
            Volatile.Read(ref s.WindowInputStopEpoch) == epoch && allowed();
        if (!Valid() || !s.WindowInputGate.Wait(0)) return Reject("WINDOW_BUSY_OR_CANCELLED");
        try
        {
            if (!s.WindowCaptureGate.Wait(0)) return Reject("WINDOW_CAPTURE_BUSY");
            try
            {
                var probe = await CallMcpAsync(s, new McpCallFrame { Op = command == null ? "window_activate_capabilities" : "window_v2_capabilities" },
                    TimeSpan.FromSeconds(3), lifetime, Valid).ConfigureAwait(false);
                if (!Valid()) return Reject("WINDOW_CANCELLED");
                if (!probe.Ok || probe.Data != (command == null ? "window_activate_v1" : "window_v2"))
                    return Reject(probe.Error == "WINDOW_BUSY" ? probe.Error : "WINDOW_ACTIVATION_UNAVAILABLE");
                if (command != null) s.V2Available = true;
                s.ActivationInFlight = true;
                if (command?.Button == "pick" || command?.Op == "windows_list")
                {
                    var output = await CallMcpAsync(s, command, TimeSpan.FromSeconds(3), lifetime, Valid).ConfigureAwait(false);
                    return Valid() ? output : Reject("WINDOW_CANCELLED");
                }
                // A verified no-op is not an input stop. Never infer foreground from a cached list.
                if (command is { Op: "window_v2_action", Button: "foreground", Key.Length: > 0 } &&
                    Version.TryParse(s.Version, out var agent) && agent >= new Version(3, 2, 28))
                {
                    var check = await CallMcpAsync(s, new McpCallFrame { Op = "window_v2_action", Key = command.Key,
                        Button = "verify_foreground_v1", ProcessExe = exe }, TimeSpan.FromSeconds(3), lifetime, Valid).ConfigureAwait(false);
                    if (!Valid() || check.DeliveryUncertain) return Reject("WINDOW_ACTIVATION_UNCERTAIN");
                    if (!check.Ok) return check;
                    if (check.Data == "current") return new McpReplyFrame { Ok = true, Data = JsonSerializer.Serialize(new {
                        status = "foreground", foreground = true, restored = false, dispatched = false,
                        released = false, requiresObservation = true }) };
                    if (check.Data != "switch") return Reject("WINDOW_ACTIVATION_UNAVAILABLE");
                }
                int next = unchecked(epoch + 1);
                bool advanced;
                lock (_gate) advanced = Interlocked.CompareExchange(ref s.WindowInputStopEpoch, next, epoch) == epoch;
                if (!advanced) return Reject("WINDOW_CANCELLED");
                epoch = next;
                var videoEpoch = Volatile.Read(ref s.WindowVideoStopEpoch);
                s.LastMove = s.LastRelease = null;
                s.V2Binding = null;
                retire();
                if (!Valid()) return Reject("WINDOW_CANCELLED");
                bool foreground = command == null || command is { Op: "window_v2_action", Button: "foreground" };
                var bindings = foreground && SupportsVideoActivation && finishVideos != null
                    ? snapshotVideos?.Invoke(videoEpoch) ?? Array.Empty<string>() : Array.Empty<string>();
                if (bindings.Length is > 0 and <= 8 && bindings.All(WindowActivation.Token))
                {
                    HashSet<string>? kept = null;
                    try
                    {
                        var activate = new McpCallFrame { Op = "window_video_activate_v1", ProcessExe = exe,
                            Key = command?.Key ?? "", Text = string.Join(",", bindings) };
                        var result = await CallMcpAsync(s, activate, TimeSpan.FromSeconds(3), lifetime, Valid).ConfigureAwait(false);
                        if (!Valid() || result.DeliveryUncertain || VideoEpoch(generation) != videoEpoch)
                            return new McpReplyFrame { Error = "WINDOW_ACTIVATION_UNCERTAIN", DeliveryUncertain = true };
                        if (!result.Ok) return result;
                        if (!TryVideoReceipt(result, bindings, command != null, out var verified))
                            return new McpReplyFrame { Error = "WINDOW_ACTIVATION_UNCERTAIN", DeliveryUncertain = true };
                        kept = verified;
                        return result;
                    }
                    finally
                    {
                        // An abort always wins; never assign an old epoch back on a late response.
                        if (kept == null || !Valid())
                        {
                            Interlocked.CompareExchange(ref s.WindowVideoStopEpoch, unchecked(videoEpoch + 1), videoEpoch);
                            kept = new(StringComparer.Ordinal);
                        }
                        finishVideos!(videoEpoch, kept);
                    }
                }
                Interlocked.CompareExchange(ref s.WindowVideoStopEpoch, unchecked(videoEpoch + 1), videoEpoch);
                finishVideos?.Invoke(videoEpoch, new HashSet<string>(StringComparer.Ordinal));
                if (!Valid()) return Reject("WINDOW_CANCELLED");
                var reply = await CallMcpAsync(s, command ?? new McpCallFrame { Op = "window_activate", ProcessExe = exe },
                    TimeSpan.FromSeconds(3), lifetime, Valid).ConfigureAwait(false);
                if (!Valid() || reply.DeliveryUncertain || (command == null && reply.Ok && reply.Data is not ("activated" or "already_foreground")))
                    return new McpReplyFrame { Error = "WINDOW_ACTIVATION_UNCERTAIN", DeliveryUncertain = true };
                return reply;
            }
            finally { s.ActivationInFlight = false; s.WindowCaptureGate.Release(); }
        }
        finally { s.WindowInputGate.Release(); }
    }
}
