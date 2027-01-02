using System.Diagnostics;
using System.IO.Pipes;
using Yomori.Contracts;
using Yomori.Transport;

namespace Yomori.Lan;

// A ceiling, never an approval. Neither a task grant nor local manual input is a prerequisite or a grant.
public readonly record struct LanMediaAccess(bool Observation, bool Input)
{
    public LanMediaAccess Restrict(bool observation, bool input) =>
        new(Observation && observation, Observation && observation && Input && input);

    public LanMediaAccess LaunchOptions(bool web, bool graphics, bool agent, bool observationSelected) =>
        Restrict(web && graphics, agent && observationSelected);

    public LanMediaAccess Select(bool observation, bool input)
    {
        if (observation && !Observation)
            throw new InvalidOperationException("请核对专项包，并先允许 Web 只读访问和工作区图形宿主。启动后需重新授权观察。");
        if (input && (!Input || !observation))
            throw new InvalidOperationException("请核对输入专项包，先启用独立会话代理、图形宿主、Web 只读访问和单窗口观察，然后重新授权输入。");
        return new(observation, input);
    }
}

// Desktop end of the control connection. No credentials are passed in process arguments.
public sealed class LanDesktop : IAsyncDisposable
{
    private readonly Process _bridge;
    private readonly NamedPipeServerStream _pipe;
    private readonly SemaphoreSlim _serial = new(1, 1);
    public LanEndpointOptions Options { get; }
    public bool TasksEnabled { get; }
    public bool ObservationAvailable { get; }
    public bool InputAvailable { get; }
    public bool Running => !_bridge.HasExited && _pipe.IsConnected;

    internal LanDesktop(Process bridge, NamedPipeServerStream pipe, LanEndpointOptions options, bool allowWebTasks,
        bool observationAvailable, bool inputAvailable = false) =>
        (_bridge, _pipe, Options, TasksEnabled, ObservationAvailable, InputAvailable) =
            (bridge, pipe, options, allowWebTasks, observationAvailable, observationAvailable && inputAvailable);

    internal static (ProcessStartInfo Launch, string PipeName) BridgeLaunch(Guid workspace)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "webbridge");
        var name = LanControlPipe.Name(workspace, directory);
        return (new ProcessStartInfo(Path.Combine(directory, "Yomori.WebBridge.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
            ArgumentList = { "--lan-control", name, "--parent",
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        }, name);
    }

    public static async Task<LanDesktop> StartAsync(LanEndpointOptions options, CancellationToken ct,
        bool allowWebTasks = false, LanMediaAccess media = default)
    {
        ct.ThrowIfCancellationRequested();
        var (launch, name) = BridgeLaunch(options.Workspace);
        var path = launch.FileName;
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(launch.WorkingDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("找不到配套的 webbridge/Yomori.WebBridge.exe，请使用完整安装包。");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var pipe = LocalPipe.Listen(name);
        Process? bridge = null;
        try
        {
            bridge = Process.Start(launch) ?? throw new InvalidOperationException("无法启动局域网桥接组件。");
            bridge.EnableRaisingEvents = true;
            void Exited(object? sender, EventArgs e) { try { limit.Cancel(); } catch (ObjectDisposedException) { } }
            bridge.Exited += Exited;
            try
            {
                if (bridge.HasExited) throw new InvalidOperationException("局域网桥接组件启动失败，请核对组件版本。");
                await pipe.WaitForConnectionAsync(limit.Token).ConfigureAwait(false);
                if (LocalPipe.Verify(pipe, path) != bridge.Id || bridge.HasExited)
                    throw new UnauthorizedAccessException("局域网桥接组件身份不匹配。");
                await LocalPipe.WriteAsync(pipe, new LanControlPipe.Start(LocalPipe.Build, options, allowWebTasks), limit.Token).ConfigureAwait(false);
                var ready = await LocalPipe.ReadAsync<LanControlPipe.Ready>(pipe, limit.Token).ConfigureAwait(false);
                if (ready.Build != LocalPipe.Build) throw new InvalidOperationException("工作区与局域网组件版本不一致。");
                if (ready.Error != null) throw new InvalidOperationException("局域网启动失败 · " + ready.Error);
                var available = media.Restrict(ready.ObservationAvailable, ready.InputAvailable);
                return new(bridge, pipe, options, allowWebTasks, available.Observation, available.Input);
            }
            finally { bridge.Exited -= Exited; }
        }
        catch
        {
            pipe.Dispose();
            bridge?.Dispose();
            throw;
        }
    }

    public Task<PairingState> StateAsync(CancellationToken ct) => SendAsync(new("status"), ct);
    public Task<PairingState> IssueAsync(CancellationToken ct) => SendAsync(new("issue"), ct);
    public Task<PairingState> ApproveAsync(Guid deviceId, string[] channels, CancellationToken ct) =>
        SendAsync(new("approve", deviceId, channels), ct);
    public Task<PairingState> RevokeAsync(Guid deviceId, CancellationToken ct) => SendAsync(new("revoke", deviceId), ct);
    public Task<PairingState> GrantTasksAsync(WebTaskAccess access, CancellationToken ct)
    {
        if (!TasksEnabled || access.Workspace != Options.Workspace || access.Epoch != Options.Epoch)
            throw new InvalidOperationException("当前后端未授权远程任务操作，或工作区已重启。");
        byte[] data;
        try { data = access.ToUtf8(); }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException("所选时段、通道或任务编号不支持远程授权，请在本机操作。");
        }
        if (data.Length > LanControlPipe.MaxTaskAccessBytes)
            throw new InvalidOperationException("授权范围过大，请减少勾选的时段或任务。");
        return SendAsync(new("grant-tasks", access.DeviceId, TaskAccess: data), ct);
    }
    public Task<PairingState> RevokeTasksAsync(Guid deviceId, CancellationToken ct) =>
        SendAsync(new("revoke-tasks", deviceId), ct);
    public async Task<PairingAuditEntry[]> ReadAuditAsync(CancellationToken ct) =>
        (await SendAsync<LanControlPipe.AuditResponse>(new("audit"), ct).ConfigureAwait(false)).Entries;

    public Task<LanObservationStatus> ReadObservationAsync(CancellationToken ct) =>
        ObservationAsync(new("observation-status"), ct);
    public Task<LanObservationStatus> SetObservationEnabledAsync(bool enabled, CancellationToken ct) =>
        ObservationAsync(new(enabled ? "observation-enable" : "observation-disable"), ct);
    public Task<LanObservationStatus> DecideObservationAsync(LanObservationReview review, bool approve, CancellationToken ct,
        CancellationToken reviewLifetime = default) =>
        ObservationAsync(new(approve ? "observation-approve" : "observation-deny", Observation: review), ct, reviewLifetime);
    public Task<LanObservationStatus> StopObservationAsync(LanObservationReview review, CancellationToken ct) =>
        ObservationAsync(new("observation-stop", Observation: review), ct);

    private async Task<LanObservationStatus> ObservationAsync(LanControlPipe.Request request, CancellationToken ct,
        CancellationToken reviewLifetime = default)
    {
        if (!ObservationAvailable) throw new InvalidOperationException("当前工作区无法提供单窗口观察。");
        var result = await SendAsync<LanControlPipe.ObservationResponse>(request, ct, reviewLifetime).ConfigureAwait(false);
        if (!result.Accepted) throw new InvalidOperationException("观察申请已失效或正在停止，请重新核对状态。");
        return result.Status;
    }

    public Task<LanInputStatus> ReadInputAsync(CancellationToken ct) => InputAsync(new("input-status"), ct);
    public Task<LanInputStatus> SetInputEnabledAsync(bool enabled, CancellationToken ct) =>
        InputAsync(new(enabled ? "input-enable" : "input-disable"), ct);
    public Task<LanInputStatus> DecideInputAsync(LanInputReview review, bool approve, CancellationToken ct,
        CancellationToken reviewLifetime = default) =>
        InputAsync(new(approve ? "input-approve" : "input-deny", Input: review), ct, reviewLifetime);
    public Task<LanInputStatus> StopInputAsync(LanInputReview review, CancellationToken ct) =>
        InputAsync(new("input-stop", Input: review), ct);
    public Task<LanInputStatus> VerifyInputReleaseAsync(LanInputReview review, CancellationToken ct) =>
        InputAsync(new("input-verify-release", Input: review), ct);

    private async Task<LanInputStatus> InputAsync(LanControlPipe.Request request, CancellationToken ct,
        CancellationToken reviewLifetime = default)
    {
        if (!InputAvailable) throw new InvalidOperationException("当前工作区不提供远程输入。");
        var result = await SendAsync<LanControlPipe.InputResponse>(request, ct, reviewLifetime).ConfigureAwait(false);
        if (!result.Accepted) throw new InvalidOperationException("输入申请已失效或正在停止，请重新核对状态。");
        return result.Status;
    }

    private async Task<PairingState> SendAsync(LanControlPipe.Request request, CancellationToken ct)
    {
        var response = await SendAsync<LanControlPipe.Response>(request, ct).ConfigureAwait(false);
        if (!response.Accepted) throw new InvalidOperationException(request.Method == "issue" ?
            "设备数量已达上限，请先撤销旧设备。" : "设备请求已失效，请重新核对配对状态。");
        return response.State;
    }

    private async Task<T> SendAsync<T>(LanControlPipe.Request request, CancellationToken ct,
        CancellationToken reviewLifetime = default) where T : class
    {
        await _serial.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            // A window may have closed while queued behind a poll. Once sent, consume the whole
            // reply so a subsequent stop can still use this pipe without losing other devices.
            reviewLifetime.ThrowIfCancellationRequested();
            if (request.Method == "input-approve" && request.Input?.ExpiresAt <= DateTimeOffset.UtcNow ||
                request.Method == "observation-approve" && request.Observation?.ExpiresAt <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("申请已过期，请重新申请。");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                await LocalPipe.WriteAsync(_pipe, request, limit.Token).ConfigureAwait(false);
                return await LocalPipe.ReadAsync<T>(_pipe, limit.Token).ConfigureAwait(false);
            }
            catch { _pipe.Dispose(); throw; } // Never reuse a partially transferred frame.
        }
        finally { _serial.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _pipe.Dispose(); // Revokes every session and cancels the Bridge lifetime.
        try { await _bridge.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        finally { _bridge.Dispose(); }
    }
}
