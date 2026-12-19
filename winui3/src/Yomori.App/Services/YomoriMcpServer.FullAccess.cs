using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private sealed record FullscreenTicket(string Id, string ChannelId, string Generation, string Digest,
        int Width, int Height, long FrameSeq, long ExpiresAt, bool Region, int[]? RegionRect);

    private readonly ConcurrentDictionary<string, FullscreenTicket> _fullscreenTickets = new(StringComparer.Ordinal);

    private async Task<object> FullAccessAsync(string tool, JsonElement args)
    {
        if (tool == "yomori_access_capabilities") return await OnUiAsync(() => AccessCapabilities()).ConfigureAwait(false);
        if (tool == "yomori_fullscreen_observe") return await FullscreenObserveAsync(args).ConfigureAwait(false);
        if (tool == "yomori_fullscreen_input")
        {
            if (!_vm.Config.McpAllowControl) return Err("CONTROL_DISABLED");
            return await FullscreenInputAsync(args).ConfigureAwait(false);
        }
        return await WindowInspectAsync(args).ConfigureAwait(false);
    }

    private object AccessCapabilities()
    {
        var list = ListRuntimesUnsafe(createAgent: false);
        return Ok(new
        {
            controller_version = UpdateService.CurrentVersion,
            channels = list.Select(channel => new
            {
                channel_id = channel.Id,
                name = channel.Name,
                connected = channel.State == "Connected",
                agent_online = channel.AgentOnline,
                mcp_ready = channel.McpReady,
                full_frame_observe = channel.AgentOnline && channel.McpReady,
                full_frame_control = _vm.Config.McpAllowControl && channel.AgentOnline && channel.McpReady,
                window_inspect = channel.AgentOnline && channel.McpReady,
                window_input = channel.AgentOnline && channel.McpReady,
                input_protocol = channel.AgentOnline && channel.McpReady ? "v2" : "unknown",
            }).ToArray(),
            limitations = new[] { "unknown_windows_are_not_automated", "input_requires_fresh_frame" },
        });
    }

    private async Task<object> FullscreenObserveAsync(JsonElement args)
    {
        if (!TryReadFullscreenObserve(args, out var channel, out var region, out var error)) return Err(error!);
        var before = await ResolveExactChannelAsync(channel!).ConfigureAwait(false);
        if (before.Channel is null || before.Server is not { IsOnline: true } server)
            return Err("CHANNEL_NOT_READY");
        var generation = server.CurrentGeneration;
        if (generation is null) return Err("SESSION_GENERATION_CHANGED");
        object captured;
        try
        {
            captured = await ScreenshotAsync(new ToolArgs { ChannelId = channel, Xywh = region }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mcp.fullscreen-observe", ex, channel);
            return Err("FRAME_UNAVAILABLE");
        }
        if (!TryExtractScreenshot(captured, out var image, out var meta)) return Err("FRAME_UNAVAILABLE");
        var current = await ResolveExactChannelAsync(channel!).ConfigureAwait(false);
        if (current.Server != server || server.CurrentGeneration != generation) return Err("SESSION_GENERATION_CHANGED");
        var bytes = Convert.FromBase64String(image);
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var frameId = Guid.NewGuid().ToString("N");
        var width = meta.GetProperty("width").GetInt32();
        var height = meta.GetProperty("height").GetInt32();
        var frameSeq = meta.TryGetProperty("frameSeq", out var seq) && seq.TryGetInt64(out var value) ? value : 0;
        var ticket = new FullscreenTicket(frameId, channel!, generation, digest, width, height, frameSeq,
            Environment.TickCount64 + 5000, region is not null, region);
        _fullscreenTickets[frameId] = ticket;
        ReapFullscreenTickets();
        var result = new
        {
            channel_id = channel,
            image = new { type = "image", mimeType = "image/png", data = image },
            width, height, frame_id = frameId, frame_digest = digest, session_generation = generation,
            captured_at_ms = meta.TryGetProperty("capturedAtMs", out var capturedAt) ? capturedAt.GetInt64() : 0,
            frame_seq = frameSeq,
            foreground = (object?)null,
            windows = Array.Empty<object>(),
            region,
        };
        return new { content = new object[] { result.image, new { type = "text", text = JsonSerializer.Serialize(result, JsonWrite) } }, structuredContent = result };
    }

    private async Task<object> FullscreenInputAsync(JsonElement args)
    {
        if (!TryReadFullscreenInput(args, out var channel, out var ticketId, out var digest, out var generation,
            out var action, out var x, out var y, out var key, out var button, out var holdMs, out var error)) return Err(error!);
        if (!_fullscreenTickets.TryRemove(ticketId!, out var ticket) || ticket.ExpiresAt <= Environment.TickCount64)
            return FullscreenInputError("FRAME_STALE", true, "重新获取 fullscreen_observe，不要重发旧坐标");
        if (ticket.ChannelId != channel || ticket.Generation != generation)
            return FullscreenInputError("SESSION_GENERATION_CHANGED", true, "重新获取 fullscreen_observe");
        if (!string.Equals(ticket.Digest, digest, StringComparison.OrdinalIgnoreCase))
            return FullscreenInputError("FRAME_DIGEST_MISMATCH", true, "重新获取 fullscreen_observe");
        if (x < 0 || y < 0 || x >= ticket.Width || y >= ticket.Height)
            return FullscreenInputError("POSITION_OUT_OF_BOUNDS", false, "使用当前全屏帧范围内的坐标");
        var target = await ResolveExactChannelAsync(channel!).ConfigureAwait(false);
        if (target.Channel is null || target.Server is not { IsOnline: true } server || server.CurrentGeneration != generation)
            return FullscreenInputError("SESSION_GENERATION_CHANGED", true, "重新获取 fullscreen_observe");

        // Re-read the same region and require byte identity before dispatch. This closes the common
        // screenshot/window-switch race without replaying a stale coordinate.
        var freshArgs = JsonSerializer.SerializeToElement(new { channel_id = channel, region = ticket.Region }, JsonWrite);
        var fresh = await FullscreenObserveAsync(freshArgs).ConfigureAwait(false);
        if (!TryExtractScreenshot(fresh, out var freshImage, out _)) return FullscreenInputError("FRAME_UNAVAILABLE", true, "重新获取 fullscreen_observe");
        var freshDigest = "sha256:" + Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(freshImage))).ToLowerInvariant();
        if (!string.Equals(freshDigest, digest, StringComparison.OrdinalIgnoreCase))
            return FullscreenInputError("FRAME_STALE", true, "屏幕已变化，重新获取 fullscreen_observe，不要重发旧坐标");

        var input = new ToolArgs
        {
            ChannelId = channel,
            Action = action,
            X = x,
            Y = y,
            Key = key,
            Button = button,
            HoldMs = holdMs,
        };
        var reply = await InputAsync(input).ConfigureAwait(false);
        var element = JsonSerializer.SerializeToElement(reply, JsonWrite);
        if (element.TryGetProperty("isError", out _)) return reply;
        var dispatched = element.TryGetProperty("structuredContent", out var structured)
            && structured.TryGetProperty("dispatched", out var sent) && sent.ValueKind == JsonValueKind.True;
        if (!dispatched) return FullscreenInputError("INPUT_UNCERTAIN", true, "通过 operation/input sequence 查询状态，不要自动重发");
        return Ok(new
        {
            dispatched = true,
            input_sequence = structured.TryGetProperty("inputSequence", out var sequence) ? sequence : default,
            position_verified = true,
            release_at_target = action is "click" or "double_click",
            frame_id = ticket.Id,
            frame_digest = digest,
            session_generation = generation,
            progress_confirmed = false,
            delivery = "dispatched",
        });
    }

    private async Task<object> WindowInspectAsync(JsonElement args)
    {
        if (!TryReadWindowInspect(args, out var channel, out var process, out var windowRef, out var error)) return Err(error!);
        if (windowRef is not null) return Err("WINDOW_REF_INSPECT_UNSUPPORTED");
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { channel_id = channel, process_exe = process }, JsonWrite));
        var result = await ActivateWindowAsync(doc.RootElement, "list").ConfigureAwait(false);
        var element = JsonSerializer.SerializeToElement(result, JsonWrite);
        if (element.TryGetProperty("isError", out _)) return result;
        return result;
    }
    }

    private static object FullscreenInputError(string code, bool retryable, string suggestedAction) => new
    {
        isError = true,
        content = new[] { new { type = "text", text = code } },
        structuredContent = new { code, retryable, suggested_action = suggestedAction },
    };

    private void ReapFullscreenTickets()
    {
        foreach (var pair in _fullscreenTickets)
            if (pair.Value.ExpiresAt <= Environment.TickCount64) _fullscreenTickets.TryRemove(pair.Key, out _);
    }

    private static bool TryExtractScreenshot(object value, out string image, out JsonElement meta)
    {
        image = string.Empty;
        meta = default;
        var json = JsonSerializer.SerializeToElement(value, JsonWrite);
        if (!json.TryGetProperty("structuredContent", out meta) || !json.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array || content.GetArrayLength() == 0) return false;
        var first = content[0];
        if (!first.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String) return false;
        image = data.GetString() ?? string.Empty;
        return image.Length > 0 && meta.ValueKind == JsonValueKind.Object;
    }

    private static bool TryReadFullscreenObserve(JsonElement args, out string? channel, out int[]? region, out string? error)
    {
        channel = null; region = null; error = null;
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("channel_id", out var id)
            || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(channel = id.GetString())) { error = "CHANNEL_REQUIRED"; return false; }
        if (args.TryGetProperty("region", out var r))
        {
            if (r.ValueKind != JsonValueKind.Array || r.GetArrayLength() != 4 || !r.EnumerateArray().All(x => x.TryGetInt32(out var n) && n >= 0))
            { error = "REGION_INVALID"; return false; }
            region = r.EnumerateArray().Select(x => x.GetInt32()).ToArray();
            if (region[2] <= 0 || region[3] <= 0) { error = "REGION_INVALID"; return false; }
        }
        return true;
    }

    private static bool TryReadFullscreenInput(JsonElement args, out string? channel, out string? frameId, out string? digest,
        out string? generation, out string? action, out int x, out int y, out string? key, out string button, out int hold,
        out string? error)
    {
        channel = frameId = digest = generation = action = key = error = null; x = y = 0; button = "left"; hold = 60;
        if (args.ValueKind != JsonValueKind.Object) { error = "INPUT_ARGUMENTS_INVALID"; return false; }
        string[] allowed = ["channel_id", "frame_id", "frame_digest", "session_generation", "action", "position", "button", "hold_ms", "key", "confirm_input"];
        if (args.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal))) { error = "INPUT_ARGUMENTS_INVALID"; return false; }
        string? Text(string name) => args.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        channel = Text("channel_id"); frameId = Text("frame_id"); digest = Text("frame_digest"); generation = Text("session_generation"); action = Text("action"); key = Text("key") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(frameId) || string.IsNullOrWhiteSpace(digest) || string.IsNullOrWhiteSpace(generation)
            || action is not ("click" or "double_click" or "key")) { error = "INPUT_ARGUMENTS_INVALID"; return false; }
        if (!args.TryGetProperty("confirm_input", out var confirm) || confirm.ValueKind != JsonValueKind.True) { error = "INPUT_CONFIRM_REQUIRED"; return false; }
        if (!args.TryGetProperty("position", out var position) || position.ValueKind != JsonValueKind.Array || position.GetArrayLength() != 2
            || !position[0].TryGetInt32(out x) || !position[1].TryGetInt32(out y) || x < 0 || y < 0) { error = "POSITION_INVALID"; return false; }
        if (args.TryGetProperty("button", out var b) && (b.ValueKind != JsonValueKind.String || b.GetString() is not ("left" or "right" or "middle"))) { error = "BUTTON_INVALID"; return false; }
        button = args.TryGetProperty("button", out b) ? b.GetString()! : "left";
        if (args.TryGetProperty("hold_ms", out var ms) && (!ms.TryGetInt32(out hold) || hold is < 1 or > 1000)) { error = "HOLD_MS_INVALID"; return false; }
        if (action == "key" && string.IsNullOrWhiteSpace(key)) { error = "KEY_REQUIRED"; return false; }
        return true;
    }
    private static bool TryReadWindowInspect(JsonElement args, out string? channel, out string? process, out string? windowRef, out string? error)
    {
        channel = process = windowRef = error = null;
        if (args.ValueKind != JsonValueKind.Object) { error = "WINDOW_INSPECT_INVALID"; return false; }
        string[] allowed = ["channel_id", "process_exe", "window_ref"];
        if (args.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal))) { error = "WINDOW_INSPECT_INVALID"; return false; }
        channel = args.TryGetProperty("channel_id", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        process = args.TryGetProperty("process_exe", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        windowRef = args.TryGetProperty("window_ref", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
        if (string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(process)) { error = "WINDOW_INSPECT_TARGET_REQUIRED"; return false; }
        if (!process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || process.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { error = "WINDOW_INSPECT_PROCESS_INVALID"; return false; }
        return true;
    }
}
