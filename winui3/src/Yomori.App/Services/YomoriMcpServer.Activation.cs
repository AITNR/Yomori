using System.Diagnostics;
using System.Text.Json;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private async Task<object> ActivateWindowAsync(JsonElement args, string mode = "activate")
    {
        if (!WindowActivation.TryParse(args, out var request, mode)) return Err("WINDOW_ARGUMENTS_INVALID");
        CancellationToken lifetime;
        lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? throw new InvalidOperationException("MCP 已关闭");
        if (!_inputGate.Wait(0)) return Err("WINDOW_BUSY");
        try
        {
            var (channel, server) = await ResolveExactChannelAsync(request.Channel).ConfigureAwait(false);
            if (channel == null || channel.Id != request.Channel || server?.CurrentGeneration is not string generation ||
                server.CaptureEpoch(generation) is not int epoch) return Err("WINDOW_SESSION_CHANGED");
            var id = channel.Id;
            var user = channel.User;
            var session = RdpSessionService.FindSession(user);
            using var host = Process.GetCurrentProcess();
            if (session is not { IsActive: true } || session.Id == host.SessionId) return Err("WINDOW_NOT_INTERACTIVE");
            bool Allowed() => (mode == "list" || _vm.Config.McpAllowControl) && !lifetime.IsCancellationRequested;
            if (!await OnUiAsync(() => Allowed() && (mode == "list" || _vm.CanActivateWindow(id)) && channel.User == user &&
                channel.Id == id && ReferenceEquals(_vm.FindExistingAgentServer(channel), server)).ConfigureAwait(false))
                return Err("WINDOW_BUSY_OR_CANCELLED");
            void Retire()
            {
                foreach (var pipe in _pipes.Values)
                    if (pipe.Origin is { } source && source.Channel == id && source.Generation == generation && source.Epoch == epoch)
                        pipe.Stop();
                foreach (var frame in _frames.Values)
                    if (frame.Server == server && frame.Channel == id && frame.Generation == generation && frame.Epoch == epoch &&
                        frame.Gate.RequestRetirement()) RetireFrame(frame);
            }
            var reply = await server.ActivateWindowAsync(generation, epoch, session.Id, request.Exe,
                Allowed, Retire, lifetime, request.Command).ConfigureAwait(false);
            if (reply.Ok && request.Command != null) return Ok(JsonSerializer.Deserialize<JsonElement>(reply.Data));
            return reply.Ok ? Ok(new { status = reply.Data, requiresObservation = true }) : Err(reply.Error);
        }
        finally { _inputGate.Release(); }
    }
}
