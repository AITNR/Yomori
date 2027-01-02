using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Contracts;
using Yomori.Transport;

namespace Yomori.WebBridge;

internal sealed record WebArrangementRequest(string Action, Guid Operation, string TodayKey, long Revision,
    string ProfileVersion, string Scope, string Slot, string Channel, string? TaskId = null, int? Index = null,
    int? Destination = null, bool? Enabled = null, Guid? UndoOperation = null);

internal interface IWebArrangementHost
{
    Task<bool> IsEnabledAsync(Guid epoch, CancellationToken ct);
    Task<Reply> ApplyArrangementAsync(WebTaskAccess access, WebArrangementRequest request,
        CancellationToken revoked, CancellationToken ct);
}

internal sealed class LocalWebTaskHost(Guid workspace, string serverDirectory) : IWebTaskHost, IWebArrangementHost
{
    private async Task<NamedPipeClientStream> ConnectAsync(Guid epoch, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", WebTaskWire.Name(workspace, serverDirectory), PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            if (epoch == Guid.Empty) throw new InvalidDataException();
            await pipe.ConnectAsync(1500, ct).ConfigureAwait(false);
            int pid = WebTaskWire.Verify(pipe, Path.Combine(serverDirectory, "Yomori.Host.exe"));
            var hello = new TaskHandshake(workspace, epoch, WebTaskWire.Role, LocalPipe.Build, Environment.ProcessId);
            await LocalPipe.WriteAsync(pipe, hello, ct).ConfigureAwait(false);
            if (await WebTaskWire.ReadAsync<TaskHandshake>(pipe, ct).ConfigureAwait(false) != (hello with { Pid = pid }))
                throw new InvalidDataException();
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    public async Task<bool> IsEnabledAsync(Guid epoch, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try { using var pipe = await ConnectAsync(epoch, deadline.Token).ConfigureAwait(false); return true; }
        catch (Exception e) when (WebTaskResults.Unavailable(e) || e is System.ComponentModel.Win32Exception) { return false; }
    }

    private static WebTaskAccess Control(WebTaskGrant grant) => new(WebTaskAccess.CurrentVersion, grant.Workspace,
        grant.DeviceId, grant.Epoch, grant.GrantId, grant.ExpiresAt,
        [.. grant.Queues.Select(q => new WebTaskQueueAccess(q.Slot, q.Channel, q.Preflight, q.Start, q.Stop))], []);

    private async Task<TaskAnswer> SendAsync(Guid epoch, TaskCall call, CancellationToken ct,
        WebTaskAccess? access = null, CancellationToken revoked = default)
    {
        if (access != null)
        {
            if (!revoked.CanBeCanceled || revoked.IsCancellationRequested || access.Workspace != workspace ||
                access.Epoch != epoch || access.ExpiresAt <= DateTimeOffset.UtcNow) return new(call.Id, "denied");
            try { call = call with { Access = access.ToUtf8(), Watch = Guid.NewGuid() }; }
            catch (InvalidOperationException) { return new(call.Id, "denied"); }
        }
        if (!call.Valid()) return new(call.Id, "denied");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, revoked);
        deadline.CancelAfter(TimeSpan.FromSeconds(9));
        var token = deadline.Token;
        using var pipe = await ConnectAsync(epoch, token).ConfigureAwait(false);
        // A fresh manual-reset latch per request. No token or handle is serialized. The Host
        // can test it synchronously right before admission without waiting on IPC under its gate.
        bool created = false;
        using var signal = access == null ? null : new EventWaitHandle(false, EventResetMode.ManualReset,
            WebTaskWire.Revocation(call.Watch), out created);
        if (signal != null && !created) throw new UnauthorizedAccessException();
        // Register on the original grant as well. ClearTasks can wait for this exact
        // callback before acknowledging a revocation, even during connection setup.
        using var approval = revoked.Register(() => signal?.Set());
        using var registration = token.Register(() => signal?.Set());
        try
        {
            revoked.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            await LocalPipe.WriteAsync(pipe, call, token).ConfigureAwait(false);
            var answer = await WebTaskWire.ReadAsync<TaskAnswer>(pipe, token).ConfigureAwait(false);
            if (answer.Id != call.Id) throw new InvalidDataException();
            return answer;
        }
        finally { signal?.Set(); } // Includes timeout, disconnect and malformed responses. Never retry a write.
    }

    private static Reply Result(Guid epoch, TaskAnswer a) => new(a.Id, new(epoch, 0),
        a.Error == null ? null : new(a.Error, "web-tasks", "", "", a.Uncertain),
        Run: a.Run, History: a.History, ObjectId: a.Batch, Revision: a.Revision, More: a.More);
    private static TaskLaunch Launch(WebStartTarget t, string? digest = null) =>
        new(t.TodayKey, t.Revision, t.ProfileVersion, t.Slot, t.Channel, digest);

    public async Task<WebStartPlan?> PreflightAsync(WebTaskGrant grant, WebStartTarget target, CancellationToken ct)
    {
        if (target.Workspace != workspace) return null;
        var a = await SendAsync(target.Epoch, new(Guid.NewGuid(), "preflight", Launch: Launch(target)),
            ct, Control(grant), grant.Revoked).ConfigureAwait(false);
        return a is { Error: null, Digest.Length: 64, Queues.Length: > 0 } ? new(target, a.Digest,
            [.. a.Queues.Select(q => new WebQueuePlan(q.Channel,
                [.. q.Steps.Select(s => new WebStep(s.TaskId, s.WaitSeconds, s.BeforeConnect))]))]) : null;
    }

    public async Task<WebStopPlan?> CheckStopAsync(WebTaskGrant grant, WebStopTarget target, CancellationToken ct)
    {
        if (target.Workspace != workspace) return null;
        var a = await SendAsync(target.Epoch, new(Guid.NewGuid(), "check-stop", Halt: new(target.Batch, target.Channel)),
            ct, Control(grant), grant.Revoked).ConfigureAwait(false);
        return a.Error == null && a.Slot != null && a.RunOperation != Guid.Empty && a.Batch == target.Batch
            ? new(target, a.Slot, a.RunOperation) : null;
    }

    public async Task<Reply> StartCheckedAsync(WebTaskGrant grant, WebStartPlan plan, Guid operation, CancellationToken ct)
    {
        if (plan.Target.Workspace != workspace) throw new UnauthorizedAccessException();
        return Result(plan.Target.Epoch, await SendAsync(plan.Target.Epoch,
            new(Guid.NewGuid(), "start", operation, Launch(plan.Target, plan.Digest)), ct, Control(grant), grant.Revoked).ConfigureAwait(false));
    }

    public async Task<Reply> StopCheckedAsync(WebTaskGrant grant, WebStopPlan plan, CancellationToken ct)
    {
        var t = plan.Target;
        if (t.Workspace != workspace) throw new UnauthorizedAccessException();
        return Result(t.Epoch, await SendAsync(t.Epoch,
            new(Guid.NewGuid(), "stop", Halt: new(t.Batch, t.Channel, plan.Slot, plan.RunOperation)),
            ct, Control(grant), grant.Revoked).ConfigureAwait(false));
    }

    public async Task<Reply> ReadOperationAsync(Guid epoch, Guid operation, CancellationToken ct) =>
        Result(epoch, await SendAsync(epoch, new(Guid.NewGuid(), "operation", operation), ct).ConfigureAwait(false));
    public async Task<Reply> ReadHistoryAsync(Guid epoch, int offset, CancellationToken ct) =>
        Result(epoch, await SendAsync(epoch, new(Guid.NewGuid(), "history", Offset: offset), ct).ConfigureAwait(false));
    public async Task<Reply> ReadChannelAsync(WebStopTarget target, CancellationToken ct)
    {
        if (target.Workspace != workspace) throw new UnauthorizedAccessException();
        return Result(target.Epoch, await SendAsync(target.Epoch,
            new(Guid.NewGuid(), "channel", Halt: new(target.Batch, target.Channel)), ct).ConfigureAwait(false));
    }

    public async Task<Reply> ApplyArrangementAsync(WebTaskAccess access, WebArrangementRequest request,
        CancellationToken revoked, CancellationToken ct)
    {
        var r = request;
        var edit = new TaskEdit(r.Action, r.TodayKey, r.Revision, r.ProfileVersion, r.Scope, r.Slot, r.Channel,
            r.TaskId, r.Index, r.Destination, r.Enabled, r.UndoOperation);
        return Result(access.Epoch, await SendAsync(access.Epoch, new(Guid.NewGuid(), "edit", r.Operation, Edit: edit),
            ct, access, revoked).ConfigureAwait(false));
    }
}
