using System.Diagnostics;
using System.IO.Pipes;
using Yomori.Client;
using Yomori.Lan;
using Yomori.Transport;

namespace Yomori.WebBridge;

public sealed class BridgeServer(Guid workspace, string serverDirectory, LanControl control, string webImage)
{
    private readonly string _name = WebBridgePipe.Name(workspace, serverDirectory);
    private readonly HostReadBridge _host = new(workspace, serverDirectory);
    private readonly BridgeTaskDispatcher _tasks = CreateTasks(workspace, serverDirectory, control);
    private readonly LanControl _control = control;
    private BridgeMediaProjection? _media;
    private readonly string _webImage = Path.GetFullPath(webImage);
    private readonly TaskCompletionSource<bool> _webReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task WebReady => _webReady.Task;
    public Task<bool> IsHostReadyAsync(Guid expectedEpoch, CancellationToken ct) => _host.IsHostReadyAsync(expectedEpoch, ct);

    internal void BindMedia(ObservationComposition owner)
    {
        if (owner.Session.Endpoint != _control.Options) return;
        _media = new(_control.Options, _control.Sessions, _control.Observations, _control.Inputs,
            () => !_control.Stopping.IsCancellationRequested && !owner.Session.NeedsVerification,
            () => owner.Input is { Lease.NeedsVerification: false });
    }

    private static BridgeTaskDispatcher CreateTasks(Guid workspace, string directory, LanControl control)
    {
        var host = new LocalWebTaskHost(workspace, directory);
        var snapshots = new HostClient(workspace, directory, "web-readonly", WebReadCapabilities.Required);
        return new(control.Options, control.Sessions, control.AuthorizeTasks, host, host, snapshots.ReadSnapshotAsync);
    }

    public async Task RunAsync(Process web, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_control.Stopping.IsCancellationRequested)
        {
            using var pipe = LocalPipe.ListenForMediumClient(_name);
            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _control.Stopping);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                var peer = LocalPipe.VerifyWebClient(pipe, web, _webImage);
                var hello = await LocalPipe.ReadAsync<BridgeHello>(pipe, deadline.Token).ConfigureAwait(false);
                if (hello.Workspace != _control.Options.Workspace || hello.Version != WebBridgePipe.Version || hello.Build != LocalPipe.Build)
                    throw new InvalidDataException("Web 组件版本或工作区不匹配。");
                await LocalPipe.WriteAsync(pipe, new BridgeHello(_control.Options.Workspace, WebBridgePipe.Version, LocalPipe.Build), deadline.Token).ConfigureAwait(false);
                var request = await LocalPipe.ReadAsync<BridgeRequest>(pipe, deadline.Token).ConfigureAwait(false);
                var response = await DispatchAsync(request, peer, deadline.Token).ConfigureAwait(false);
                if (_media != null) response = _media.Project(request, response);
                await LocalPipe.WriteAsync(pipe, response, deadline.Token).ConfigureAwait(false);
            }
            // A timed-out handshake belongs to this connection only. The loop
            // condition separately handles cancellation of the whole listener.
            catch (OperationCanceledException) { }
            catch (TimeoutException) { }
            catch (UnauthorizedAccessException) { }
            catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException) { }
        }
    }

    private async Task<BridgeResponse> DispatchAsync(BridgeRequest request, int peer, CancellationToken ct)
    {
        if (request.Id == Guid.Empty) return new(request.Id, "error", "请求无效。");
        if (BridgeTaskDispatcher.Handles(request.Method))
            return await _tasks.DispatchAsync(request, ct).ConfigureAwait(false);
        if (request.TaskInput != null || request.Operation != Guid.Empty) return new(request.Id, "invalid");
        if (request.Method == "status")
        {
            if (_control.Stopping.IsCancellationRequested) return new(request.Id, "stopping");
            if (request.Epoch != Guid.Empty && request.Epoch != _control.Options.Epoch) return new(request.Id, "resync");
            var approved = _control.Sessions.Authorize(request.Token);
            if (approved != null) return new(request.Id, "paired", Grant: ProjectGrant(approved));
            return new(request.Id, _control.Sessions.IsPending(request.Token) ? "pending" : "ready");
        }
        if (request.Method == "pair")
        {
            if (request.Code is not { Length: 6 } || request.DeviceName is not { Length: > 0 and <= 48 })
                return new(request.Id, "error", "配对请求无效。");
            var ticket = _control.Sessions.Exchange(request.Code, request.DeviceName);
            return ticket == null ? new(request.Id, "error", "配对码无效或已过期。") : new(request.Id, "pending", Ticket: ticket);
        }
        if (request.Method == "ready")
        {
            if (request.Epoch != _control.Options.Epoch || !await IsHostReadyAsync(request.Epoch, ct).ConfigureAwait(false))
                return new(request.Id, "error", "Web 与当前工作区的后端启动标识不一致。");
            _webReady.TrySetResult(true);
            return new(request.Id, "ready");
        }
        return await DispatchSessionAsync(request, _control.Sessions, _control.Options, _host.ReadAsync, ct).ConfigureAwait(false);
    }

    internal static async Task<BridgeResponse> DispatchSessionAsync(BridgeRequest request, IPairingSessionStore sessions,
        LanEndpointOptions options, Func<BridgeRequest, DeviceGrant, CancellationToken, Task<BridgeResponse>> read, CancellationToken ct)
    {
        // A pending ticket can revoke itself, but must never authorize a read.
        if (request.Method == "logout")
            return new(request.Id, sessions.Logout(request.Token) ? "ok" : "unauthorized");
        var grant = sessions.Authorize(request.Token);
        if (grant == null)
            return new(request.Id, "unauthorized", "设备未获授权或会话已过期。");
        if (grant.Workspace != options.Workspace)
            return new(request.Id, "unauthorized", "设备工作区不匹配。");
        if (request.Method is not ("snapshot" or "changes" or "history" or "activity" or "logs"))
            return new(request.Id, "error", "不支持的 Web 操作。");
        if (request.Epoch != Guid.Empty && request.Epoch != options.Epoch)
            return new(request.Id, "resync", "工作区状态已改变，请重新读取快照。");
        var response = await read(request with { Epoch = options.Epoch }, grant, ct).ConfigureAwait(false);
        var current = sessions.Authorize(request.Token);
        if (grant.Revoked.IsCancellationRequested || current == null || current.DeviceId != grant.DeviceId ||
            current.Workspace != grant.Workspace || !current.Channels.SequenceEqual(grant.Channels, StringComparer.Ordinal))
            return new(request.Id, "unauthorized", "设备授权已失效。");
        return response with { Grant = ProjectGrant(current) };
    }

    private static BridgeGrant ProjectGrant(DeviceGrant grant) =>
        new(grant.DeviceId, grant.DeviceName, grant.Workspace, [.. grant.Channels], grant.ExpiresAt);
}
