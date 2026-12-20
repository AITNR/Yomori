using System.Text.Json;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private async Task<object> FullscreenInputAsync(string id, JsonElement args)
    {
        if (!FullscreenTicket.Fields(args, "channel_id", "frame_id", "frame_digest", "session_generation", "action",
            "position", "confirm_input", "hold_ms", "key", "button")) return AccessError("INPUT_ARGUMENTS_INVALID");
        if (!args.TryGetProperty("confirm_input", out var confirm) || confirm.ValueKind != JsonValueKind.True)
            return AccessError("INPUT_CONFIRM_REQUIRED");
        var action = AccessText(args, "action");
        var key = AccessText(args, "key");
        var button = args.TryGetProperty("button", out _) ? AccessText(args, "button") : "left";
        var hold = 60;
        var frameId = AccessText(args, "frame_id");
        var digest = AccessText(args, "frame_digest");
        var generation = AccessText(args, "session_generation");
        if (action is not ("click" or "double_click" or "key") || button is not ("left" or "right" or "middle") ||
            (action == "key" ? string.IsNullOrWhiteSpace(key) || key.Length > 64 || args.TryGetProperty("button", out _) : args.TryGetProperty("key", out _)) ||
            frameId.Length is < 1 or > 64 || digest.Length is < 16 or > 80 || generation.Length is < 1 or > 128 ||
            args.TryGetProperty("hold_ms", out var ms) && (ms.ValueKind != JsonValueKind.Number || !ms.TryGetInt32(out hold) || hold is < 1 or > 1000) ||
            !args.TryGetProperty("position", out var point) || FullscreenTicket.Coordinates(point, 2) is not [var x, var y])
            return AccessError("INPUT_ARGUMENTS_INVALID");
        if (!_fullscreenTickets.TryGetValue(id, out var ticket) || ticket.Id != frameId || !_fullscreenTickets.TryRemove(id, out _))
            return AccessError("FRAME_STALE");
        if (ticket.Validate(frameId, generation, digest, x, y, Environment.TickCount64, _vm.Config.McpAllowControl) is string error)
            return AccessError(error);
        var target = await DesktopTargetAsync(id, true).ConfigureAwait(false);
        if (target == null || target.Generation != generation || target.Epoch != ticket.Epoch || target.Mode != ticket.Mode || target.User != ticket.User)
            return AccessError("SESSION_GENERATION_CHANGED");
        bool Allowed() => target.Current && _vm.Config.McpAllowControl && Environment.TickCount64 < ticket.Expires;
        async Task<bool> Fresh()
        {
            if (!Allowed() || target != await DesktopTargetAsync(id, true).ConfigureAwait(false)) return false;
            if (ticket.Digest != ticket.DesktopDigest && DesktopDigest(await ReadDesktopAsync(target,
                [ticket.Left, ticket.Top, ticket.Width, ticket.Height]).ConfigureAwait(false)) != digest) return false;
            return DesktopDigest(await ReadDesktopAsync(target, null).ConfigureAwait(false)) == ticket.DesktopDigest &&
                target == await DesktopTargetAsync(id, true).ConfigureAwait(false) && Allowed();
        }
        var capability = await target.Server.WindowInputAsync(generation, new McpCallFrame { Op = "window_input",
            WindowInput = new() { Action = "capabilities" } }, target.Lifetime).ConfigureAwait(false);
        if (!capability.Ok || capability.Data != "window_input_v2") return AccessError("INPUT_UNAVAILABLE");
        if (!await Fresh().ConfigureAwait(false)) return AccessError("FRAME_STALE");
        var bound = await target.Call(new McpCallFrame { Op = "fullscreen_bind", Key = ticket.Reference,
            X = checked(ticket.Left + x), Y = checked(ticket.Top + y) }).ConfigureAwait(false);
        if (!bound.Ok) return AccessError(bound.Error == "WINDOW_BUSY" ? "INPUT_LEASE_UNAVAILABLE" : "FRAME_STALE");
        var data = JsonSerializer.Deserialize<JsonElement>(bound.Data);
        var binding = AccessText(data, "binding");
        var seq = data.GetProperty("seq").GetInt64();
        var cx = data.GetProperty("x").GetInt32();
        var cy = data.GetProperty("y").GetInt32();
        if (!WindowActivation.Token(binding) || seq <= 0 || cx < 0 || cy < 0) return AccessError("FRAME_STALE");
        string? lease = null;
        Task<McpReplyFrame> Send(string op) => target.Server.WindowInputAsync(generation, new McpCallFrame
        {
            Op = "window_input", X = cx, Y = cy, Key = key, Button = button, HoldMs = hold,
            WindowInput = new() { Action = op, LeaseId = lease, Binding = binding, FrameSeq = seq }
        }, CancellationToken.None, () => op == "close" || Allowed());
        var acquired = await Send("acquire").ConfigureAwait(false);
        if (!acquired.Ok) return AccessError(acquired.DeliveryUncertain ? "INPUT_UNCERTAIN" : "INPUT_LEASE_UNAVAILABLE");
        lease = acquired.Data;
        bool AtTarget(JsonElement receipt, string field) => receipt.TryGetProperty(field, out var p) &&
            FullscreenTicket.Coordinates(p, 2) is [var a, var b] && a == cx && b == cy;
        async Task<object> Dispatch()
        {
            if (action != "key")
            {
                var moved = await Send("move").ConfigureAwait(false);
                if (!moved.Ok || !AtTarget(JsonSerializer.Deserialize<JsonElement>(moved.Data), "actual_position"))
                    return AccessError("INPUT_UNCERTAIN");
            }
            long sequence = 0, pressed = 0, released = 0;
            for (var i = 0; i < (action == "double_click" ? 2 : 1); ++i)
            {
                if (!await Fresh().ConfigureAwait(false)) return AccessError(i == 0 ? "FRAME_STALE" : "INPUT_UNCERTAIN");
                var result = await Send(action == "key" ? "fullscreen_key" : "click").ConfigureAwait(false);
                if (!result.Ok || result.DeliveryUncertain || !target.Current) return AccessError("INPUT_UNCERTAIN");
                var receipt = JsonSerializer.Deserialize<JsonElement>(result.Data);
                var next = receipt.GetProperty("input_sequence").GetInt64();
                pressed = receipt.GetProperty("pressed_at_us").GetInt64();
                released = receipt.GetProperty("released_at_us").GetInt64();
                if (next <= sequence || pressed <= 0 || released < pressed || receipt.GetProperty("interrupted").GetBoolean() ||
                    action != "key" && (!AtTarget(receipt, "actual_position") || !AtTarget(receipt, "release_position")))
                    return AccessError("INPUT_UNCERTAIN");
                sequence = next;
            }
            return Ok(new { dispatched = true, delivery = "dispatched", progress_confirmed = false, action,
                input_sequence = sequence, pressed_at_us = pressed, released_at_us = released, clock = "qpc_100ns",
                position_verified = action != "key", release_at_target = action != "key", frame_id = frameId,
                frame_digest = digest, session_generation = generation });
        }
        object outcome;
        McpReplyFrame closed;
        try { outcome = await Dispatch().ConfigureAwait(false); }
        finally { closed = await Send("close").ConfigureAwait(false); }
        return closed.Ok && target.Current ? outcome : AccessError("INPUT_UNCERTAIN");
    }
}
