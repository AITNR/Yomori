using System.IO;
using Yomori.Client;
using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

// All calls that replace the projection or change admission pass through one gate. A poll
// cannot finish over a newer edit, and a queued edit remains pinned to its original epoch.
internal sealed partial class HostSession : IAsyncDisposable
{
    internal sealed record Attachment(Snapshot View, Guid Observation, bool Launched, string Status);
    internal interface IEndpoint
    {
        PendingStore Journal { get; }
        Task<Attachment> AttachAsync(bool allowLaunch, string[] grants, McpGrant? mcp, CancellationToken ct);
        Task<(Snapshot View, Guid Observation)> ReadAsync(CancellationToken ct);
        Task<Reply> SendAsync(Command command, Guid epoch, CancellationToken ct);
        IExitWitness Track(Snapshot view);
    }

    internal interface IExitWitness : IDisposable
    {
        Task ConfirmExitAsync(CancellationToken ct);
    }

    private readonly Func<Guid, IEndpoint> _factory;
    private readonly Action<Action> _post;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _lifecycle = new();
    private readonly TimeSpan _interval;
    private IEndpoint? _endpoint;
    private Task? _watch, _dispose;
    private bool _halted, _loaded;
    private volatile Pending? _pending;
    private readonly HashSet<string> _drafts = new(StringComparer.Ordinal);
    private long _lastSnapshot;
    private readonly Countdown _autoExit = new("cancel-auto-exit", "自动退出");
    private readonly Countdown _shutdown = new("cancel-shutdown", "关机");
    private string? _launchNotice;
    private sealed record State(Snapshot? View, bool Online, string Message, bool AutoExited = false);
    private volatile State _state = new(null, false, "正在核对数据来源。");

    internal Guid WorkspaceId { get; private set; }
    internal Snapshot? Current => _state.View;
    internal bool Connected => _state.Online && !_lifetime.IsCancellationRequested;
    internal string Status => _state.Message;
    internal bool AutoExited => _state.AutoExited;
    internal Guid? PendingOperation => Current?.Unresolved ?? _pending?.Operation;
    internal bool HasPending => PendingOperation.HasValue || Current?.Profile?.Policy?.Pending > 0;
    internal bool HasDrafts
    {
        get { lock (_drafts) return _drafts.Count > 0; }
        set => SetDraft(nameof(HostSession), value);
    }

    internal void SetDraft(string owner, bool dirty)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        lock (_emergencySync)
        lock (_drafts)
        {
            bool first = dirty && _drafts.Count == 0;
            if (dirty) _drafts.Add(owner);
            else _drafts.Remove(owner);
            if (first) ProtectNewDraft();
        }
    }
    internal Guid? LaunchedEpoch { get; private set; }
    // A viewer must also pass its original expectedEpoch on every pipe request.
    internal HostClient GraphicsClient => Connected && Endpoint is WindowsEndpoint endpoint
        ? endpoint.Client : throw new InvalidOperationException("图形后台未接入。");
    internal event Action? Changed;

    internal HostSession(Guid workspaceId, Action<Action> post, Func<Guid, IEndpoint> factory, TimeSpan? interval = null)
    {
        _factory = factory;
        _post = post;
        _interval = interval ?? TimeSpan.FromMilliseconds(750);
        if (workspaceId != Guid.Empty) Bind(workspaceId);
    }

    internal void Bind(Guid workspaceId)
    {
        if (workspaceId == Guid.Empty) throw new ArgumentException("请先确认数据来源。", nameof(workspaceId));
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_dispose != null, this);
            if (_endpoint != null) throw new InvalidOperationException("已经绑定，不能再次切换数据来源。");
            _endpoint = _factory(workspaceId);
            WorkspaceId = workspaceId;
        }
        Publish(new(null, false, "正在接入后台。"));
    }

    private IEndpoint Endpoint => _endpoint ?? throw new InvalidOperationException("请先确认数据来源。");
    private void Publish(State next)
    {
        if (_lifetime.IsCancellationRequested) return;
        PublishConnection(next);
        _post(() => { if (!_lifetime.IsCancellationRequested) Changed?.Invoke(); });
    }

    private void Offline(string message, bool autoExit = false)
    {
        if (_halted && !autoExit) return;
        if (autoExit) _halted = true;
        LaunchedEpoch = null;
        Publish(new(Current, false, message, autoExit && !HasDrafts && !HasPending));
    }

    private async Task<T> SerializedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        var token = linked.Token;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Startup checks, the journal and process handles must never block the UI thread.
            return await Task.Run(() => action(token), token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal Task StartAsync(bool allowLaunch = true, IReadOnlyCollection<string>? grants = null, CancellationToken ct = default) =>
        StartCoreAsync(allowLaunch, grants, null, ct);

    internal Task StartWithMcpAsync(IReadOnlyCollection<string> grants, int port, string token, CancellationToken ct = default) =>
        StartApprovedMcpAsync(grants, new McpGrant(port, token), ct);

    private Task StartCoreAsync(bool allowLaunch, IReadOnlyCollection<string>? grants, McpGrant? mcp, CancellationToken ct)
    {
        var options = grants?.ToArray() ?? [];
        return SerializedAsync(async token =>
        {
            var endpoint = Endpoint;
            ValidateGrants(options, mcp);
            _halted = false;
            try
            {
                LoadPending();
                var attachment = await endpoint.AttachAsync(allowLaunch, options, mcp, token);
                token.ThrowIfCancellationRequested();
                LaunchedEpoch = attachment.Launched ? attachment.View.Position.Epoch : null;
                _launchNotice = attachment.Status;
                await AcceptAsync(attachment.View, attachment.Observation, attachment.Status, token);
                return true;
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested)
                    FailureLog.Write("host-session.attach", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                Offline(Explain(error));
                throw;
            }
            finally
            {
                lock (_lifecycle)
                    if (!_lifetime.IsCancellationRequested) _watch ??= WatchAsync(_lifetime.Token);
            }
        }, ct);
    }

    internal Task RefreshAsync(CancellationToken ct = default) => SerializedAsync(async token =>
    {
        if (_halted) throw new InvalidOperationException("后台已退出，请重新接入。");
        return await RefreshCoreAsync(token);
    }, ct);

    private void LoadPending()
    {
        if (_loaded) return;
        _pending = Endpoint.Journal.Read();
        _loaded = true;
    }

    private async Task<Snapshot> RefreshCoreAsync(CancellationToken token, Guid? expectedEpoch = null)
    {
        try
        {
            LoadPending();
            var (view, observation) = await Endpoint.ReadAsync(token);
            if (expectedEpoch.HasValue && view.Position.Epoch != expectedEpoch)
                throw new InvalidDataException("后台已更换，请核对原操作。");
            await AcceptAsync(view, observation, "已接入后台。", token);
            return Current ?? view;
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && Connected)
                FailureLog.Write("host-session.refresh", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Offline(Explain(error));
            throw;
        }
    }

    private static WorkspacePolicy ValidateSnapshot(Snapshot view, Snapshot? last)
    {
        var epoch = view.Position.Epoch;
        if (epoch == Guid.Empty || view.Position.Sequence < 0 || view.Profile?.Policy is not { HostPid: > 0 } policy ||
            policy.Started == default || string.IsNullOrEmpty(view.Profile.Version))
            throw new InvalidDataException("缺少后台身份或配置版本。");
        if (last != null && last.Position.Epoch == epoch &&
            (view.Position.Sequence < last.Position.Sequence || last.Profile?.Policy?.Started != policy.Started ||
             last.Profile.Policy.HostPid != policy.HostPid))
            throw new InvalidDataException("后台游标或进程身份异常，请重新接入。");
        return policy;
    }

    private async Task AcceptAsync(Snapshot view, Guid observation, string status, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var policy = ValidateSnapshot(view, Current);
        view = ObserveCountdowns(view);
        var epoch = view.Position.Epoch;
        if (LaunchedEpoch != epoch) LaunchedEpoch = null;
        if (Current?.Position.Epoch != epoch && Current != null) _launchNotice = null;
        if (_launchNotice != null) status = _launchNotice;
        if (_pending is { Accepted: true } accepted && accepted.Epoch == epoch && view.Unresolved != accepted.Operation)
            ClearPending();
        if (_pending != null || view.Unresolved != null) status = "操作结果待核实，请查询原操作，勿重复提交。";
        if (view.ShutdownBatch != null || view.AutoExitBatch != null)
        {
            bool MustProtect() => HasDrafts || _pending != null || view.Unresolved != null || policy.Pending > 0;
            if (!MustProtect())
            {
                var notice = await ConfirmIdleAsync(view, observation, token);
                if (notice != null) status = notice;
            }
            // A draft may have appeared while the receipt was in flight.
            if (MustProtect())
            {
                var power = await _shutdown.ProtectAsync(Endpoint, view, token);
                var exit = await _autoExit.ProtectAsync(Endpoint, power.View, token);
                view = exit.View;
                if (power.Message != null || exit.Message != null) status = power.Message + exit.Message;
            }
        }
        token.ThrowIfCancellationRequested();
        _lastSnapshot = Environment.TickCount64;
        Publish(new(view, true, status));
    }

    private async Task WatchAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!_gate.Wait(0)) continue;
                try
                {
                    if (_halted) continue;
                    if (!Connected || Current == null) await RefreshCoreAsync(token);
                    else await PollAsync(Current, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    if (Connected)
                    {
                        FailureLog.Write("host-session.watch", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                        Offline(Explain(error));
                    }
                }
                finally { _gate.Release(); }
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.session.stop-watching.ab335636", handledRoute: true);
        }
    }

    private async Task PollAsync(Snapshot view, CancellationToken token)
    {
        var after = view.Position;
        var reply = await Endpoint.SendAsync(new("changes", After: after), after.Epoch, token);
        if (reply.Position.Epoch != after.Epoch)
        {
            Offline("后台已更换，正在重新核对状态。");
            await RefreshCoreAsync(token);
            return;
        }
        if (Closing(reply)) return;
        if (reply.Error is { Code: not "resync" } failure) throw new InvalidDataException(failure.Message);
        // Changes are hints. Rebuild from the first page on any gap, rewind, overflow or change.
        if (reply.Error != null || reply.Position != after || reply.Changes is not { Length: 0 } ||
            (view.ShutdownBatch != null || view.AutoExitBatch != null) && Environment.TickCount64 - _lastSnapshot >= 1000 ||
            (HasDrafts || HasPending) && (_autoExit.Due(view) || _shutdown.Due(view)) ||
            Environment.TickCount64 - _lastSnapshot >= (view.Active != null ? 3000 : 30000))
            await RefreshCoreAsync(token);
    }

    private bool Closing(Reply reply)
    {
        if (reply.Error?.Code is not ("closing" or "auto-exit")) return false;
        Offline(reply.Error.Code == "auto-exit" ? "后台已按完成策略退出，未保存的内容仍保留在窗口中。" : "后台正在退出。",
            reply.Error.Code == "auto-exit");
        return true;
    }

    private string Explain(Exception error) => error is InvalidDataException { InnerException: not null } ? error.Message : _pending switch
    {
        { Accepted: true } => "后台已受理操作，刷新失败。请重新接入核对，勿重复提交。",
        not null => "操作结果待核实，请重新接入查询原操作，勿重复提交。",
        _ => error switch
        {
            UnauthorizedAccessException => "后台身份、权限或目录检查失败，请核对账户、会话与程序来源。",
            FileNotFoundException => "缺少配套后台组件，请修复整套程序。",
            InvalidDataException or InvalidOperationException => error.Message,
            TimeoutException or OperationCanceledException => "后台尚未响应，无法确认操作结果。请核对后重试接入。",
            _ => "无法确认后台状态，请检查目录、版本和权限后重新接入。"
        }
    };

    public ValueTask DisposeAsync()
    {
        lock (_lifecycle) return new(_dispose ??= StopWatchingAsync());
    }

    private async Task StopWatchingAsync()
    {
        _lifetime.Cancel();
        Changed = null;
        if (_watch != null) await _watch.ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }
}
