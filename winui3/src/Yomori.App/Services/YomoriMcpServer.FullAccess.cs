using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly ConcurrentDictionary<string, FullscreenTicket> _fullscreenTickets = new(StringComparer.Ordinal);
    private sealed record DesktopTarget(string Id, string User, string Mode, AgentSessionServer Server,
        string Generation, int Epoch, CancellationToken Lifetime)
    {
        public bool Current => !Lifetime.IsCancellationRequested && Server.CaptureEpoch(Generation) == Epoch;
        public Task<McpReplyFrame> Call(McpCallFrame call) => Server.CallMcpAsync(Generation, call,
            TimeSpan.FromSeconds(3), Lifetime, () => Current);
    }

    private static object AccessError(string code) => new
    {
        isError = true, content = new[] { new { type = "text", text = code } },
        structuredContent = new { code, retryable = false, delivery = code == "INPUT_UNCERTAIN" ? "uncertain" : "rejected",
            suggested_action = "重新观察；不要自动重发输入" }
    };

    private async Task<DesktopTarget?> DesktopTargetAsync(string id, bool control = false)
    {
        CancellationToken lifetime;
        lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? new CancellationToken(true);
        var target = await OnUiAsync<DesktopTarget?>(() =>
        {
            if (control && (!_vm.Config.McpAllowControl || !_vm.CanActivateWindow(id))) return null;
            var matches = _vm.Config.Rdp.Channels.Where(c => c != null && string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches is not [RdpChannel channel] || channel.Id != id || !RdpTargets.IsLocal(channel.Host)) return null;
            var rt = BuildRuntime(channel, ClientModes.Normalize(_vm.RdpSettings.ClientMode), false);
            if (rt.State != "Connected" || !rt.McpReady || rt.Server is not { IsOnline: true } server ||
                server.CurrentGeneration is not string gen || server.CaptureEpoch(gen) is not int epoch) return null;
            return new DesktopTarget(id, rt.User, rt.Mode, server, gen, epoch, lifetime);
        }).ConfigureAwait(false);
        using var host = Process.GetCurrentProcess();
        return target is { Current: true } && RdpSessionService.FindSession(target.User) is { IsActive: true } session &&
            session.Id != host.SessionId && target.Server.MatchesWindowSession(session.Id) ? target : null;
    }

    private static async Task<bool> SupportsFullscreen(DesktopTarget target) =>
        await target.Call(new McpCallFrame { Op = "fullscreen_capabilities" }).ConfigureAwait(false)
            is { Ok: true, Data: "fullscreen_v1" } && target.Current;

    private async Task<object> AccessCapabilitiesAsync()
    {
        var list = await OnUiAsync(() => ListRuntimesUnsafe(false)).ConfigureAwait(false);
        var channels = await Task.WhenAll(list.Select(async rt =>
        {
            var target = await DesktopTargetAsync(rt.Id).ConfigureAwait(false);
            var supported = target != null && await SupportsFullscreen(target).ConfigureAwait(false);
            var protocol = target == null ? null : await target.Server.WindowInputAsync(target.Generation,
                new McpCallFrame { Op = "window_input", WindowInput = new() { Action = "capabilities" } }, target.Lifetime).ConfigureAwait(false);
            var active = target != null && target == await DesktopTargetAsync(rt.Id).ConfigureAwait(false);
            var v2 = active && protocol is { Ok: true, Data: "window_input_v2" };
            var control = active && _vm.Config.McpAllowControl;
            return new { channel_id = rt.Id, connected = rt.State == "Connected", agent_version = rt.AgentVersion,
                agent_online = rt.AgentOnline, mcp_ready = rt.McpReady, full_frame_observe = supported && active,
                full_frame_control = supported && v2 && control && target == await DesktopTargetAsync(rt.Id, true).ConfigureAwait(false),
                window_inspect = supported && active, window_input = control && protocol?.Ok == true,
                input_protocol = v2 ? "v2" : active && protocol is { Ok: true, Data: "window_input_v1" } ? "v1" : "unknown" };
        })).ConfigureAwait(false);
        return Ok(new { controller_version = UpdateService.CurrentVersion, channels,
            limitations = new[] { "local_active_secondary_session", "foreground_client_only", "fresh_frame_required", "no_automatic_retry" } });
    }

    private static string AccessText(JsonElement args, string name) => args.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString()! : "";

    private async Task<object> FullAccessAsync(string tool, JsonElement args)
    {
        if (tool == "yomori_access_capabilities") return args.ValueKind == JsonValueKind.Undefined || FullscreenTicket.Fields(args)
            ? await AccessCapabilitiesAsync().ConfigureAwait(false) : AccessError("INVALID_ARGUMENTS");
        var id = AccessText(args, "channel_id");
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128) return AccessError("CHANNEL_REQUIRED");
        if (!_inputGate.Wait(0)) return AccessError("WINDOW_BUSY");
        try
        {
            if (tool == "yomori_fullscreen_input") return await FullscreenInputAsync(id, args).ConfigureAwait(false);
            var target = await DesktopTargetAsync(id).ConfigureAwait(false);
            if (target == null) return AccessError("CHANNEL_NOT_READY");
            if (!await SupportsFullscreen(target).ConfigureAwait(false)) return AccessError("FRAME_SOURCE_UNSUPPORTED");
            var inspect = tool == "yomori_window_inspect";
            var exe = AccessText(args, "process_exe");
            var key = AccessText(args, "window_ref");
            int[]? region = null;
            if (inspect)
            {
                if (!FullscreenTicket.Fields(args, "channel_id", "process_exe", "window_ref") ||
                    args.TryGetProperty("process_exe", out _) && (exe.Length is < 5 or > 255 || exe != exe.Trim() ||
                    !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || exe.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                    args.TryGetProperty("window_ref", out _) && !WindowActivation.Token(key)) return AccessError("WINDOW_ARGUMENTS_INVALID");
            }
            else
            {
                if (!FullscreenTicket.Fields(args, "channel_id", "region")) return AccessError("INVALID_ARGUMENTS");
                if (args.TryGetProperty("region", out var crop))
                {
                    region = FullscreenTicket.Coordinates(crop, 4);
                    if (region is not [>= 0, >= 0, > 0, > 0]) return AccessError("REGION_INVALID");
                }
                _fullscreenTickets.TryRemove(id, out _);
            }
            var expires = Environment.TickCount64 + 5000;
            var query = await target.Call(new McpCallFrame { Op = "fullscreen_inspect", Text = exe, Key = key }).ConfigureAwait(false);
            if (!query.Ok || target != await DesktopTargetAsync(id).ConfigureAwait(false)) return AccessError("WINDOW_UNAVAILABLE");
            var info = JsonSerializer.Deserialize<JsonElement>(query.Data);
            var windows = info.GetProperty("windows");
            var foreground = windows.EnumerateArray().FirstOrDefault(w => w.GetProperty("foreground").GetBoolean());
            object fg = foreground.ValueKind == JsonValueKind.Object ? foreground : "unknown";
            var partial = info.GetProperty("partial").GetBoolean();
            if (inspect) return Ok(new { channel_id = id, session_generation = target.Generation, windows, foreground = fg, partial });
            var full = await ReadDesktopAsync(target, null).ConfigureAwait(false);
            if (region != null && (region[0] > full.Width - region[2] || region[1] > full.Height - region[3])) return AccessError("REGION_INVALID");
            var image = region == null ? full : await ReadDesktopAsync(target, region).ConfigureAwait(false);
            if (target != await DesktopTargetAsync(id).ConfigureAwait(false)) return AccessError("SESSION_GENERATION_CHANGED");
            var reference = foreground.ValueKind == JsonValueKind.Object && foreground.GetProperty("input_ready").GetBoolean()
                ? AccessText(foreground, "window_ref") : "";
            var digest = DesktopDigest(image);
            var ticket = new FullscreenTicket(Guid.NewGuid().ToString("N"), id, target.Generation, target.Epoch, digest,
                region == null ? digest : DesktopDigest(full), image.Width, image.Height, region?[0] ?? 0, region?[1] ?? 0,
                expires, reference, target.Mode, target.User);
            foreach (var pair in _fullscreenTickets)
                if (pair.Value.Expires <= Environment.TickCount64) _fullscreenTickets.TryRemove(pair.Key, out _);
            if (!target.Current || Environment.TickCount64 >= expires) return AccessError("FRAME_STALE");
            if (_vm.Config.McpAllowControl) _fullscreenTickets[id] = ticket;
            var meta = new { channel_id = id, width = image.Width, height = image.Height, frame_id = ticket.Id,
                frame_digest = digest, session_generation = target.Generation, captured_at_ms = image.CapturedAtMs,
                frame_seq = image.FrameSeq, foreground = fg, windows, partial, region, expires_in_ms = expires - Environment.TickCount64 };
            return new { content = new object[] { new { type = "image", mimeType = "image/png", data = image.Data },
                new { type = "text", text = JsonSerializer.Serialize(meta, JsonWrite) } }, structuredContent = meta };
        }
        catch (Exception ex)
        {
            FailureLog.Write("mcp.fullscreen", code: ex.HResult, localOnly: true);
            return AccessError(tool == "yomori_fullscreen_input" ? "INPUT_UNCERTAIN" : "FRAME_UNAVAILABLE");
        }
        finally { _inputGate.Release(); }
    }

    private static string DesktopDigest(McpReplyFrame frame) => "sha256:" +
        Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(frame.Data))).ToLowerInvariant();

    private async Task<McpReplyFrame> ReadDesktopAsync(DesktopTarget target, int[]? crop)
    {
        if (!target.Current) throw new InvalidOperationException("SESSION_GENERATION_CHANGED");
        var frame = ClientModes.IsDirectGpu(target.Mode)
            ? await CaptureDesktopSnapshotAsync(target.Id, target.Server, crop, 0).ConfigureAwait(false)
            : await target.Call(new McpCallFrame { Op = "observe", X = crop?[0] ?? 0, Y = crop?[1] ?? 0,
                Width = crop?[2] ?? 0, Height = crop?[3] ?? 0 }).ConfigureAwait(false);
        if (!target.Current || !frame.Ok || string.IsNullOrEmpty(frame.Data) || frame.Width <= 0 || frame.Height <= 0 ||
            crop != null && (frame.Width != crop[2] || frame.Height != crop[3])) throw new InvalidOperationException("FRAME_UNAVAILABLE");
        CheckAge(frame);
        return frame;
    }
}
