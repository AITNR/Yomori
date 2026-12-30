using System.Net;
using Yomori.Models;
using Yomori.UseCases.Runs;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    // Tickets stay inside the controller. The caller cannot supply a command ID,
    // a dispatch writer or an agent-side input capability.
    private sealed class Transfer(RunEvidence.Scope scope, RunEvidence.Item item, string caller, CancellationToken listener,
        AgentSessionServer server, string generation, string command, CodexObservationGuard.Writer parent)
    {
        internal readonly RunEvidence.Scope Scope = scope;
        internal readonly RunEvidence.Item Item = item;
        internal readonly string Caller = caller, Generation = generation, Command = command;
        internal readonly string Ticket = Guid.NewGuid().ToString("N");
        internal readonly long Until = Environment.TickCount64 + 120000;
        internal readonly CancellationToken Listener = listener;
        internal readonly AgentSessionServer Server = server;
        internal readonly CodexObservationGuard.Writer Parent = parent;
        internal bool Valid => Environment.TickCount64 < Until && !Listener.IsCancellationRequested &&
            !Parent.Token.IsCancellationRequested && Server.IsCurrentGeneration(Generation);
    }

    private readonly Dictionary<string, Transfer> _transfers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Caller, string? Channel, string? Batch, string? Run, string? Action,
        CancellationToken Listener, Task<object> Result)> _transferRequests = new(StringComparer.Ordinal);

    private Transfer? CurrentTransfer(string channel, string caller, AgentSessionServer server, string generation, CancellationToken listener)
    {
        if (!_transfers.TryGetValue(channel, out var t) || t.Caller != caller || t.Listener != listener ||
            t.Server != server || t.Generation != generation || !t.Valid || !SkyListenerCurrent(listener) ||
            t.Scope.End != null || t.Scope.State != "handoff" || t.Scope.Current != t.Item || t.Item.ScriptExited != true ||
            t.Scope.Live == null || !t.Scope.Live.TryGetTarget(out var run) || run.CommandId != t.Command || run.StopRequested ||
            run.DispatchOwner != t.Parent || run.PausedByController || run.CompletionReported) return null;
        return t;
    }

    private Task<object> HandoffAsync(ToolArgs args, HttpListenerRequest http, CancellationToken listener)
    {
        if (args.Action == "resume") return Task.FromResult(Err("CHECKPOINT_UNSUPPORTED"));
        if (!InputId(http.Headers["X-Yomori-Input-Client"]) || !InputId(args.RequestId) || !InputId(args.RunId) ||
            string.IsNullOrWhiteSpace(args.Channel) || args.BatchId is not { Length: 12 } || args.ChannelId != null ||
            args.StopScriptOnly != null || args.Task != null || args.Tasks != null || args.View != null || args.AfterSeq != null ||
            args.TimeoutMs != null || args.Detail != null || args.Limit != null || args.Cursor != null || !SkyListenerCurrent(listener))
            return Task.FromResult(Err("HANDOFF_ARGUMENTS_INVALID"));
        var caller = InputCaller(http);
        lock (_transferRequests)
        {
            if (_transferRequests.TryGetValue(args.RequestId!, out var old))
                return old.Caller == caller && old.Listener == listener && old.Batch == args.BatchId &&
                    old.Run == args.RunId && old.Channel == args.Channel && old.Action == args.Action
                    ? old.Result : Task.FromResult(Err("HANDOFF_REQUEST_CONFLICT"));
            if (_transferRequests.Count >= 4096) return Task.FromResult(Err("HANDOFF_LEDGER_FULL"));
            var task = TransferCoreAsync(args, caller, listener);
            _transferRequests.Add(args.RequestId!, (caller, args.Channel, args.BatchId, args.RunId, args.Action, listener, task));
            return task;
        }
    }

    private async Task<object> TransferCoreAsync(ToolArgs args, string caller, CancellationToken listener)
    {
        var channel = args.Channel!;
        bool begin = args.Action is "handoff" or "review";
        var lease = await OnUiAsync<Transfer?>(() =>
        {
            var ch = ListRuntimesUnsafe().SingleOrDefault(x => x.Id == channel);
            if (!SkyListenerCurrent(listener) || ch is not { State: "Connected", AgentOnline: true, Server: { } server } ||
                !RdpTargets.IsLocal(ch.Host) || !Version.TryParse(ch.AgentVersion, out var v) || v < new Version(3, 2, 31) ||
                server.CurrentGeneration is not string gen || _liveRuns.Evidence?.Find(channel, args.BatchId, args.RunId) is not { } scope ||
                scope.End != null || scope.Gap || scope.Current is not { Kind: "script", Attempt: > 0 } item || item.Id != args.RunId ||
                scope.Live == null || !scope.Live.TryGetTarget(out var run) || run.InstanceId != scope.Instance || run.CompletionReported ||
                run.StopRequested || run.PausedByController || run.CommandId is not string command || run.ChannelId != channel ||
                run.EvidenceGeneration != gen || run.Gateway is not AgentSessionGateway gateway || gateway.Server != server ||
                run.DispatchOwner is not CodexObservationGuard.Writer parent || parent.Token.IsCancellationRequested) return null;
            if (!begin) return CurrentTransfer(channel, caller, server, gen, listener);
            if (scope.State != "running" || item.Terminal || _transfers.TryGetValue(channel, out var old) && old.Valid && old.Item == item) return null;
            foreach (var stale in _transfers.Where(p => !p.Value.Valid || p.Value.Scope.End != null).Select(p => p.Key).ToArray())
                _transfers.Remove(stale);
            return new Transfer(scope, item, caller, listener, server, gen, command, parent);
        }).ConfigureAwait(false);
        if (lease == null) return Err("HANDOFF_UNAVAILABLE");
        var target = lease.Parent.Targets.SingleOrDefault(t => t.Id == channel);
        if (target.Id != channel || lease.Server.CaptureEpoch(lease.Generation) is not int epoch) return Err("HANDOFF_RETIRED");
        // A lost end receipt quarantines this writer. Probe before admission,
        // then compare the exact proof again to avoid clearing a newer quarantine.
        if (!begin && CodexObservationGuard.IdleProofFor(target) is { } proof)
        {
            if (!await UnifiedInputSession.VerifyIdleAsync(lease.Server, lease.Generation, epoch).ConfigureAwait(false) ||
                !lease.Valid || lease.Server.CaptureEpoch(lease.Generation) != epoch || !SkyListenerCurrent(listener) ||
                !CodexObservationGuard.VerifiedIdle(target, proof)) return Err("HANDOFF_RELEASE_PENDING");
            await OnUiAsync(_desktop.RefreshAutomationGates).ConfigureAwait(false);
        }
        using var grant = CodexObservationGuard.BeginHandoff(target, lease.Parent);
        if (grant.Blocked || !lease.Valid) return Err("HANDOFF_BUSY");
        if (begin && !await OnUiAsync(() =>
        {
            if (!lease.Valid || lease.Scope.Current != lease.Item || lease.Scope.State != "running" ||
                _transfers.TryGetValue(channel, out var current) && current.Valid && current.Item == lease.Item) return false;
            _transfers[channel] = lease;
            return true;
        }).ConfigureAwait(false)) return Err("HANDOFF_BUSY");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(listener, grant.Token, lease.Parent.Token);
        bool Valid() => lease.Valid && !stop.IsCancellationRequested && lease.Server.CaptureEpoch(lease.Generation) == epoch;
        if (!begin && !await UnifiedInputSession.VerifyIdleAsync(lease.Server, lease.Generation, epoch).ConfigureAwait(false))
            return Err("HANDOFF_RELEASE_PENDING");
        var call = new McpCallFrame { Op = "task_handoff_v1", Key = lease.Command, X = lease.Item.Index,
            Delta = lease.Item.Attempt, Button = args.Action!, Text = lease.Ticket };
        var reply = await lease.Server.CallMcpAsync(lease.Generation, call, TimeSpan.FromSeconds(3), stop.Token, Valid).ConfigureAwait(false);
        if (!Valid() || reply.DeliveryUncertain || reply.Id != call.Id) return Err("HANDOFF_UNCONFIRMED");
        if (!reply.Ok || reply.Data != "accepted")
        {
            if (begin && reply.Error == "HANDOFF_NOT_READY") await OnUiAsync(() =>
            {
                if (_transfers.GetValueOrDefault(channel) == lease) _transfers.Remove(channel);
                return true;
            }).ConfigureAwait(false);
            return Err(reply.Error == "HANDOFF_NOT_READY" ? "HANDOFF_NOT_READY" : "HANDOFF_UNCONFIRMED");
        }
        return Ok(new { request_id = args.RequestId, channelId = channel, batchId = args.BatchId, runId = args.RunId,
            requested = true, confirmed = false, next = "wait", checkpointResume = false });
    }
}
