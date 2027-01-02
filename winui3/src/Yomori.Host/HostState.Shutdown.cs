using System.Diagnostics;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // These are in-memory decisions for one Host epoch. Never arm them from the journal.
    private sealed record Countdown(Guid Operation, string Batch, string Version, long Started, int Seconds);
    private (Guid Operation, string Version)? _shutdownAuthorization;
    private Countdown? _shutdown;
    private int _shutdownSeconds;
    private (string Batch, Task<int?> Receipt)? _powerRequest;
    private bool ShutdownPending => _shutdown != null || _powerRequest != null;

    private bool ExitWorkInProgress => _modelImport.HasValue || _repairOperation.HasValue || WebInputFrozen || _webInput?.Occupied == true ||
        _readingReplay || _manualGrant != null || _pointer != null || _desktopPrompt != null || _connectionRequest != null ||
        _navigationStop != null || _liveStop != null || _skyReview != null || _inspecting.Count != 0 ||
        _videoPipe != null || _videoOpening != null || _delegation.ActiveOperation != Guid.Empty;

    private bool ExitProtectionActive => ExitWorkInProgress || FirstUnresolved.HasValue;

    private bool ExitBusy => _blocked || ShuttingDown || _active.HasValue || _owner.ActiveBatch != null ||
        _inputOperation.HasValue || _packages.Busy || ExitProtectionActive;

    // The tray cannot attest to any window's drafts. A paired window may speak only for itself.
    private bool CanRequestExit(int? peer = null)
    {
        if (ShutdownPending || ShuttingDown || _active.HasValue || _owner.ActiveBatch != null ||
            _inputOperation.HasValue || _packages.Busy || ExitWorkInProgress) return false;
        if (peer == null) return !_blocked && !FirstUnresolved.HasValue && FrontendsReady(null, false);
        if (peer <= 0) return false;
        var created = ReadFrontend(peer.Value);
        // The paired CLI may explicitly cycle a headless, idle Host with a durable
        // recovery hold. Never acknowledge it here. Startup reads the same journal.
        if (created == ControlPeer)
            return _blocked == FirstUnresolved.HasValue && FrontendsReady(null, false);
        return created is > 0 && !_blocked && !FirstUnresolved.HasValue &&
            _frontends.TryGetValue(peer.Value, out var ui) && ui.Created == created &&
            FrontendsReady(null, false, peer.Value);
    }

    private sealed record Frontend(long? Created, string? Batch, Guid Observation, long Observed, long? Confirmed);
    private readonly Dictionary<int, Frontend> _frontends = [];
    private static readonly TimeSpan ProofLifetime = TimeSpan.FromMilliseconds(2500);
    private const long ControlPeer = -1;

    // The pipe authenticates the image. Distinguish a paired UI from a one-shot Control
    // reader, and never transfer a UI's proof across process creation times or batches.
    private static long? InspectFrontend(int peer)
    {
        try
        {
            using var process = Process.GetProcessById(peer);
            if (process.HasExited) return 0;
            var image = process.MainModule?.FileName;
            var suite = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
            if (string.Equals(image, Path.Combine(suite, "client", "Yomori.Control.exe"), StringComparison.OrdinalIgnoreCase))
                return !process.HasExited && process.StartTime.ToFileTimeUtc() > 0 ? ControlPeer : null;
            if (!string.Equals(image, Path.Combine(suite, "Yomori.exe"), StringComparison.OrdinalIgnoreCase)) return null;
            return process.StartTime.ToFileTimeUtc();
        }
        catch (ArgumentException) { return 0; } // PID no longer exists.
        catch (Exception) { return null; } // Inaccessible identity is not an idle frontend.
    }

    private string? PendingBatch => _shutdown?.Batch ??
        (_autoExit is { } pending ? _entries[pending.Operation].Run?.Batch : null);

    private void ObserveFrontend(int peer, Guid observation)
    {
        if (peer <= 0) return;
        var created = ReadFrontend(peer);
        if (created is 0 or ControlPeer) return;
        // A refresh may have been triggered by a new draft. Invalidate the old proof
        // immediately, before the client has time to report its veto.
        // Two page-zero reads may have identical cursors and pending batches.
        _frontends[peer] = new(created, PendingBatch, observation, _clock.GetTimestamp(), null);
    }

    private Reply ConfirmIdle(Guid id, Command c, int peer)
    {
        if (string.IsNullOrWhiteSpace(c.Target) || c.Instance == Guid.Empty ||
            c != new Command("confirm-idle", Target: c.Target, Instance: c.Instance))
            return Failure(id, "invalid", "exit", "缺少有效的批次确认。", "请重新读取快照。");
        if (PendingBatch != c.Target || !_frontends.TryGetValue(peer, out var view) || view.Batch != c.Target ||
            view.Observation != c.Instance || _clock.GetElapsedTime(view.Observed) >= ProofLifetime)
            return Failure(id, "stale", "exit", "退出或关机计划已变化。", "请重新读取快照。");
        if (view.Created is not > 0 || ReadFrontend(peer) != view.Created)
            return Failure(id, "denied", "exit", "无法确认原界面身份。", "请从配套界面重新接入。");
        // Date the proof from its snapshot. Retries cannot extend the lease.
        _frontends[peer] = view with { Confirmed = view.Observed };
        return new(id, Position);
    }

    private bool FrontendsReady(string? batch, bool requireFrontend, int requester = 0)
    {
        foreach (var (pid, view) in _frontends.ToArray())
        {
            var current = ReadFrontend(pid);
            if (current is 0 or ControlPeer)
            {
                _frontends.Remove(pid);
                continue;
            }
            if (current == null || current != view.Created) return false;
            if (batch == null)
            {
                if (pid != requester) return false;
            }
            else if (view.Batch != batch || view.Confirmed is not long proof || _clock.GetElapsedTime(proof) >= ProofLifetime)
                return false;
        }
        return !requireFrontend || _frontends.Count > 0;
    }

    // Web/MCP start authority never includes powering off the controller. A calendar run
    // still needs the saved opt-in and live UI evidence at the deadline.
    private (Guid Operation, string Version)? ShutdownAuthorization(Guid operation, bool automatic, bool web, int peer) =>
        !web && _allowLocal && _config.Local && _config.Preferences.ShutdownAfterDone &&
        (automatic || peer > 0 && ReadFrontend(peer) is > 0) ? (operation, _config.Version) : null;

    private void BeginShutdownCountdown(RunInfo run)
    {
        var authorization = _shutdownAuthorization;
        _shutdownAuthorization = null;
        if (authorization is not { } grant || grant.Operation != run.Operation || grant.Version != _config.Version ||
            run.State != "completed" || run.Channels is not { Length: > 0 } channels ||
            !channels.Any(c => c.Channel == "") || channels.Any(c => c.State != "completed")) return;
        var preferences = _config.Preferences;
        if (!preferences.ShutdownAfterDone || !_allowLocal || !_config.Local) return;
        if (preferences.ShutdownDelaySeconds is < 0 or > 86400 || PowerBlocked || ShutdownPending)
        {
            Warn("关机延迟无效或仍有活动、连接或未决操作，已跳过本次自动关机。");
            return;
        }
        // ScriptRunner treats a saved delay of zero as the default, never as immediate shutdown.
        _shutdownSeconds = preferences.ShutdownDelaySeconds == 0 ? 60 : preferences.ShutdownDelaySeconds;
        _shutdown = new(run.Operation, run.Batch, grant.Version, _clock.GetTimestamp(), _shutdownSeconds);
        Changed("shutdown-countdown", run.Batch);
    }

    private bool PowerBlocked => ExitBusy || _maintenance || _config.WizardPending || _surfaces.Count != 0 || _window != null;

    // A paired window may be vetoing both plans. Keep it registered so the other
    // deadline cannot use a headless exemption or a delayed proof for this snapshot.
    private void InvalidateIdleObservation(int peer, string batch)
    {
        if (peer > 0 && _frontends.TryGetValue(peer, out var view) && view.Batch == batch &&
            view.Created is > 0 && ReadFrontend(peer) == view.Created)
            _frontends[peer] = view with { Batch = null, Confirmed = null };
    }

    private Reply CancelShutdown(Guid id, Command command, int peer = 0)
    {
        if (command.Target == null || command != new Command("cancel-shutdown", Target: command.Target))
            return Failure(id, "invalid", "shutdown", "取消关机请求无效。", "请核对原批次。");
        if (_shutdown == null || _shutdown.Batch != command.Target)
            return Failure(id, "stale", "shutdown", "此关机倒计时已失效或已结束。", "请重新核对关机状态。");
        InvalidateIdleObservation(peer, command.Target);
        ClearCountdown("shutdown-cancelled");
        return new(id, Position);
    }

    private void ClearCountdown(string change)
    {
        if (_shutdown is not { } plan) return;
        _shutdown = null;
        _shutdownSeconds = 0;
        Changed(change, plan.Batch);
    }

    private void CancelPostRunActions()
    {
        ClearCountdown("shutdown-cancelled");
        CancelAutoExit();
    }

    private void CheckShutdown()
    {
        if (_powerRequest is { } request)
        {
            if (!request.Receipt.IsCompleted) return;
            _powerRequest = null;
            if (request.Receipt.IsCompletedSuccessfully && request.Receipt.Result == 0)
                Changed("shutdown-accepted", request.Batch);
            else
            {
                _ = request.Receipt.Exception;
                CancelAutoExit();
                Warn("Windows 未确认关机请求，已停止自动退出。请核对系统状态，后台不会重试。");
            }
            return;
        }
        if (_shutdown is not { } plan) return;
        if (PowerBlocked || !_allowLocal || !_config.Local || _config.Version != plan.Version ||
            !_entries.TryGetValue(plan.Operation, out var entry) || entry.Run is not { State: "completed" } run || run.Batch != plan.Batch)
        {
            CancelPostRunActions();
            Warn("批次、设置或运行状态已变化，已取消自动关机。");
            return;
        }
        var elapsed = _clock.GetElapsedTime(plan.Started);
        var remaining = TimeSpan.FromSeconds(plan.Seconds) - elapsed;
        if (remaining > TimeSpan.Zero)
        {
            int seconds = (int)Math.Ceiling(remaining.TotalSeconds);
            if (seconds != _shutdownSeconds)
            {
                _shutdownSeconds = seconds;
                Changed("shutdown-countdown", plan.Batch);
            }
            return;
        }
        try
        {
            using var pin = _config.PinCurrent();
            if (!_config.Preferences.ShutdownAfterDone || !FrontendsReady(plan.Batch, requireFrontend: true) ||
                _clock.GetElapsedTime(plan.Started) - TimeSpan.FromSeconds(plan.Seconds) >= ProofLifetime)
            {
                CancelPostRunActions();
                Warn("未确认关机授权或所有在线界面的无草稿状态，已取消自动关机和自动退出。");
                return;
            }
            // Consume before submission under the gate. No OS timer exists to leak across a
            // crash, and cancellation can never abort another application's shutdown.
            ClearCountdown("shutdown-submitted");
            _powerRequest = (plan.Batch, RequestPowerOff());
        }
        catch (Exception)
        {
            CancelPostRunActions();
            Warn("关机设置复核或请求失败，请核对系统状态。后台不会重试。");
        }
    }

    private static async Task<int?> RequestWindowsPowerOffAsync()
    {
        // No /f. Start synchronously while the admission gate is held, wait outside it.
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory,
            ArgumentList = { "/s", "/t", "0" }
        });
        if (process == null) return null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        return process.ExitCode;
    }
}
