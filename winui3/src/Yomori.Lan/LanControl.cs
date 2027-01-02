using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json.Serialization;
using Yomori.Contracts;
using Yomori.Transport;

namespace Yomori.Lan;

// Desktop pipe only. ReviewId is single-use and independent of the owner's observation ID.
// Neither a window handle nor an authority to open a source is part of this projection.
public sealed record LanObservationReview(Guid ReviewId, Guid DeviceId, string DeviceName, Guid ConnectionId,
    Guid Workspace, Guid Epoch, string Channel, Guid TargetGeneration, string WindowTitle, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(LanObservationReview);
}

public enum LanObservationPhase { Idle, Pending, Approved, Stopping, ReleaseUnknown }
public sealed record LanObservationStatus(bool Enabled, LanObservationPhase Phase, LanObservationReview? Review);

// A fresh instance per verified desktop connection. Only the trusted observation owner can
// supply a prompt. Its cancellation token covers window replacement, disconnect and revocation.
internal sealed class LanObservationApproval(LanEndpointOptions options, PairingSessionStore store,
    TimeProvider? clock = null) : IWebObservationApproval
{
    private sealed class Attempt(WebObservationPrompt prompt, CancellationToken stopped, long started)
    {
        internal readonly Guid ObservationId = prompt.ObservationId;
        internal readonly LanObservationReview Review = new(Guid.NewGuid(), prompt.DeviceId, prompt.DeviceName,
            prompt.ConnectionId, prompt.Workspace, prompt.Epoch, prompt.Channel, prompt.TargetGeneration,
            prompt.WindowTitle, prompt.ExpiresAt);
        internal readonly CancellationToken Stopped = stopped;
        internal readonly long Started = started;
        internal readonly TaskCompletionSource<bool> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LanObservationPhase Phase = LanObservationPhase.Pending;
    }

    private static readonly TimeSpan ApprovalLimit = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private Func<Guid, Task<bool>>? _stop;
    private Attempt? _active;
    private bool _enabled, _closed;

    internal bool Available { get { lock (_gate) return !_closed && _stop != null; } }

    // Bind before ReadyAsync, only after independent Host authorization and real-frame acceptance.
    // Production intentionally has no binding until all three have been demonstrated.
    internal bool Bind(Func<Guid, Task<bool>> stop, bool hostAuthorized, bool trustedComponentsReady, bool realFramesVerified)
    {
        lock (_gate)
        {
            if (_closed || _stop != null || stop == null || !hostAuthorized || !trustedComponentsReady || !realFramesVerified)
                return false;
            _stop = stop;
            return true;
        }
    }

    private bool Current(Attempt attempt)
    {
        var review = attempt.Review;
        return !_closed && _enabled && !attempt.Stopped.IsCancellationRequested &&
            review.ExpiresAt > _clock.GetUtcNow() && _clock.GetElapsedTime(attempt.Started) < ApprovalLimit &&
            store.State().Devices.Any(d => d.Confirmation == null && d.DeviceId == review.DeviceId &&
                d.DeviceName == review.DeviceName && d.ExpiresAt > _clock.GetUtcNow() &&
                d.Channels.Contains(review.Channel, StringComparer.Ordinal));
    }

    public async Task<bool> ApproveAsync(WebObservationPrompt prompt, CancellationToken stopped)
    {
        Attempt attempt;
        TimeSpan remaining;
        lock (_gate)
        {
            if (_closed || !_enabled || _active != null || prompt == null || !stopped.CanBeCanceled ||
                prompt.Workspace != options.Workspace || prompt.Epoch != options.Epoch ||
                prompt.ObservationId == Guid.Empty || prompt.ConnectionId == Guid.Empty ||
                prompt.DeviceId == Guid.Empty || prompt.TargetGeneration == Guid.Empty ||
                !LanControlPipe.Label(prompt.Channel, 256) || !LanControlPipe.Label(prompt.WindowTitle, 512) ||
                !LanControlPipe.Label(prompt.DeviceName, 48)) return false;
            remaining = prompt.ExpiresAt - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero || remaining > ApprovalLimit) return false;
            attempt = new(prompt, stopped, _clock.GetTimestamp());
            if (!Current(attempt)) return false;
            _active = attempt;
        }

        bool approved;
        try { approved = await attempt.Decision.Task.WaitAsync(remaining, _clock, stopped).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { approved = false; }
        lock (_gate)
        {
            if (_active != attempt) return false;
            if (approved && attempt.Phase == LanObservationPhase.Approved && Current(attempt)) return true;
            if (attempt.Phase is LanObservationPhase.Pending or LanObservationPhase.Approved)
                attempt.Phase = LanObservationPhase.Stopping;
            return false;
        }
    }

    internal LanControlPipe.ObservationResponse Handle(LanControlPipe.Request request)
    {
        Attempt? stop = null;
        LanControlPipe.ObservationResponse result;
        lock (_gate)
        {
            if (_active is { Phase: LanObservationPhase.Pending } pending && !Current(pending)) StopLocked();
            if (_active is { Phase: LanObservationPhase.Approved } live && live.Stopped.IsCancellationRequested)
                live.Phase = LanObservationPhase.Stopping;
            bool accepted = false;
            if (!_closed && _stop != null && request.DeviceId == Guid.Empty && request.Channels == null &&
                request.TaskAccess == null && request.Input == null)
            {
                if (request.Observation == null)
                {
                    switch (request.Method)
                    {
                        case "observation-status": accepted = true; break;
                        case "observation-enable" when _active == null: _enabled = accepted = true; break;
                        case "observation-disable": _enabled = false; stop = StopLocked(); accepted = true; break;
                    }
                }
                else if (_active is { } attempt && request.Observation == attempt.Review)
                {
                    switch (request.Method)
                    {
                        case "observation-approve" when attempt.Phase == LanObservationPhase.Pending && Current(attempt):
                            attempt.Phase = LanObservationPhase.Approved;
                            accepted = attempt.Decision.TrySetResult(true);
                            break;
                        case "observation-deny" when attempt.Phase == LanObservationPhase.Pending:
                        case "observation-stop" when attempt.Phase is LanObservationPhase.Pending or LanObservationPhase.Approved:
                            stop = StopLocked();
                            accepted = true;
                            break;
                    }
                }
            }
            result = new(accepted, new(_enabled, _active?.Phase ?? LanObservationPhase.Idle, _active?.Review));
        }
        // StopAsync cancels synchronously and returns a separate release task. Initiate that
        // cancellation before replying, outside our lock because the owner can call Complete.
        if (stop != null) _ = StopOwnerAsync(stop);
        return result;
    }

    private Attempt? StopLocked()
    {
        if (_active is not { } attempt) return null;
        if (attempt.Phase == LanObservationPhase.Pending)
        {
            attempt.Phase = LanObservationPhase.Stopping;
            attempt.Decision.TrySetResult(false);
        }
        else if (attempt.Phase == LanObservationPhase.Approved)
        {
            attempt.Phase = LanObservationPhase.Stopping;
            return attempt;
        }
        return null;
    }

    private async Task StopOwnerAsync(Attempt attempt)
    {
        bool released;
        try { released = await _stop!(attempt.ObservationId).ConfigureAwait(false); }
        catch (Exception) { released = false; }
        lock (_gate)
            if (_active == attempt && attempt.Phase == LanObservationPhase.Stopping) FinishLocked(attempt, released);
    }

    public void Complete(Guid observationId, bool released)
    {
        lock (_gate)
            if (_active is { } attempt && attempt.ObservationId == observationId) FinishLocked(attempt, released);
    }

    private void FinishLocked(Attempt attempt, bool released)
    {
        attempt.Decision.TrySetResult(false);
        if (released) _active = null;
        else
        {
            _enabled = false;
            attempt.Phase = LanObservationPhase.ReleaseUnknown;
        }
    }

    internal void Close()
    {
        Attempt? stop;
        lock (_gate)
        {
            _closed = true;
            _enabled = false;
            stop = StopLocked();
        }
        if (stop != null) _ = StopOwnerAsync(stop);
    }
}

public static class LanControlPipe
{
    // The local pipe wraps the strict approval bytes in a base64 JSON property.
    internal const int MaxTaskAccessBytes = (Protocol.MaxBytes - 1024) / 4 * 3;

    public static string Name(Guid workspace, string baseDirectory) =>
        "Yomori.Lan." + LocalPipe.Name(workspace, baseDirectory)["Yomori.Host.".Length..];

    internal sealed record Start(string Build, LanEndpointOptions Options, bool AllowWebTasks = false);
    internal sealed record Ready(string Build, string? Error, bool ObservationAvailable = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool InputAvailable = false);
    internal sealed record Request(string Method, Guid DeviceId = default, string[]? Channels = null,
        byte[]? TaskAccess = null, LanObservationReview? Observation = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LanInputReview? Input = null);
    internal sealed record Response(bool Accepted, PairingState State);
    internal sealed record AuditResponse(PairingAuditEntry[] Entries);
    internal sealed record ObservationResponse(bool Accepted, LanObservationStatus Status);
    internal sealed record InputResponse(bool Accepted, LanInputStatus Status);

    internal static bool Label(string value, int limit) => !string.IsNullOrWhiteSpace(value) && value.Length <= limit &&
        !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    internal static void CheckStart(Start start, string name, string directory)
    {
        if (start.Build != LocalPipe.Build || start.Options == null || start.Options.Workspace == Guid.Empty ||
            start.Options.Epoch == Guid.Empty || name != Name(start.Options.Workspace, directory))
            throw new InvalidDataException("工作区或组件版本不一致，请使用同一套程序。");
    }
}

// Only the verified desktop parent can send management requests. The Bridge uses
// the narrower IPairingSessionStore surface, never the desktop pipe as an HTTP proxy.
public sealed class LanControl : IAsyncDisposable
{
    private readonly Stream _pipe;
    private readonly CancellationTokenSource _stop = new();
    private readonly PairingSessionStore _store;
    private readonly Task _watch, _commands, _network;
    private readonly Process _parent;
    private int _reported;
    public LanEndpointOptions Options { get; }
    public bool TasksEnabled { get; }
    public CancellationToken Stopping => _stop.Token;
    public IPairingSessionStore Sessions => _store;
    internal LanObservationApproval Observations { get; }
    internal LanInputApproval Inputs { get; }

    // Trusted Bridge only. A browser request cannot supply the pairing snapshot or the approval.
    public (WebTaskAccess Access, CancellationToken Revoked)? AuthorizeTasks(DeviceGrant device) =>
        TasksEnabled ? _store.AuthorizeTasks(device) : null;

    internal LanControl(Stream pipe, Process parent, LanEndpointOptions options, Func<LanNetwork[]> discover,
        bool allowWebTasks = false)
    {
        (_pipe, _parent, Options) = (pipe, parent, options);
        TasksEnabled = allowWebTasks;
        _store = new(options.Workspace, taskEpoch: allowWebTasks ? options.Epoch : Guid.Empty);
        Observations = new(options, _store);
        Inputs = new(options, _store);
        _watch = WatchParentAsync();
        _commands = ReadCommandsAsync();
        _network = WatchNetworkAsync(discover);
    }

    public static async Task<LanControl> ConnectAsync(string pipeName, int parentPid, CancellationToken ct = default)
    {
        if (parentPid <= 0 || !pipeName.StartsWith("Yomori.Lan.", StringComparison.Ordinal) ||
            pipeName.Length != "Yomori.Lan.".Length + 64 || !pipeName["Yomori.Lan.".Length..].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("无效的局域网控制端。");
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        var parent = Process.GetProcessById(parentPid);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            var desktop = Path.GetFullPath("../Yomori.exe", AppContext.BaseDirectory);
            if (LocalPipe.Verify(pipe, desktop) != parentPid || parent.HasExited)
                throw new UnauthorizedAccessException("局域网管理端身份不匹配。");
            var start = await LocalPipe.ReadAsync<LanControlPipe.Start>(pipe, limit.Token).ConfigureAwait(false);
            LanControlPipe.CheckStart(start, pipeName, AppContext.BaseDirectory);
            LanEndpoint.Validate(start.Options, LanNetworks.Discover());
            return new(pipe, parent, start.Options, LanNetworks.Discover, start.AllowWebTasks);
        }
        catch
        {
            parent.Dispose();
            pipe.Dispose();
            throw;
        }
    }

    public async Task ReadyAsync(string? error, CancellationToken ct = default)
    {
        Stopping.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _reported, 1) != 0) throw new InvalidOperationException("已报告启动结果。");
        try { await LocalPipe.WriteAsync(_pipe, new LanControlPipe.Ready(LocalPipe.Build, error,
            error == null && Observations.Available, error == null && Inputs.SealRegistration()), ct).ConfigureAwait(false); }
        catch { Stop(); throw; }
        if (error != null) Stop();
    }

    private async Task WatchParentAsync()
    {
        try { await _parent.WaitForExitAsync(Stopping).ConfigureAwait(false); }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
        finally { Stop(); }
    }

    private async Task WatchNetworkAsync(Func<LanNetwork[]> discover)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(Stopping).ConfigureAwait(false))
                LanEndpoint.Validate(Options, discover());
        }
        catch (Exception) { } // A lost or unreadable network profile invalidates all grants.
        finally { Stop(); }
    }

    private async Task ReadCommandsAsync()
    {
        try
        {
            while (!Stopping.IsCancellationRequested)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(Stopping);
                limit.CancelAfter(TimeSpan.FromSeconds(30)); // Lose the lease if the desktop stops polling.
                var request = await LocalPipe.ReadAsync<LanControlPipe.Request>(_pipe, limit.Token).ConfigureAwait(false);
                if (Volatile.Read(ref _reported) == 0) return;
                if (request.Method?.StartsWith("input-", StringComparison.Ordinal) == true)
                {
                    await LocalPipe.WriteAsync(_pipe, Inputs.Handle(request), limit.Token).ConfigureAwait(false);
                    continue;
                }
                if (request.Method?.StartsWith("observation-", StringComparison.Ordinal) == true)
                {
                    // Never hold the management connection while the user considers a prompt or
                    // the trusted owner drains a stream. The next status poll reports completion.
                    await LocalPipe.WriteAsync(_pipe, Observations.Handle(request), limit.Token).ConfigureAwait(false);
                    continue;
                }
                // This dedicated frame carries neither pairing state nor a code. Only the verified parent can request it.
                if (request == new LanControlPipe.Request("audit"))
                {
                    await LocalPipe.WriteAsync(_pipe, new LanControlPipe.AuditResponse(_store.ReadAudit()), limit.Token).ConfigureAwait(false);
                    continue;
                }
                bool accepted = request switch
                {
                    { Input: not null } => false,
                    { Observation: not null } => false,
                    { Method: "grant-tasks", Channels: null, TaskAccess: { } data } when TasksEnabled =>
                        await _store.GrantTasksAsync(request.DeviceId, data, limit.Token).ConfigureAwait(false),
                    { TaskAccess: not null } => false,
                    { Method: "revoke-tasks", Channels: null } when TasksEnabled =>
                        await _store.RevokeTasksAsync(request.DeviceId, limit.Token).ConfigureAwait(false),
                    { Method: "status" } => true,
                    { Method: "issue" } => Issue(),
                    { Method: "approve" } => _store.Approve(request.DeviceId, request.Channels),
                    { Method: "revoke" } => await _store.RevokeAsync(request.DeviceId, limit.Token).ConfigureAwait(false),
                    _ => false
                };
                await LocalPipe.WriteAsync(_pipe, new LanControlPipe.Response(accepted, _store.State()), limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException
            or System.Text.Json.JsonException or ObjectDisposedException) { }
        finally { Stop(); }
    }

    private bool Issue()
    {
        try { _store.IssueCode(); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private void Stop()
    {
        Inputs.Close();
        Observations.Close();
        _store.Dispose();
        _stop.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        _pipe.Dispose();
        await Task.WhenAll(_commands, _watch, _network).ConfigureAwait(false);
        _parent.Dispose();
        _stop.Dispose();
    }
}
