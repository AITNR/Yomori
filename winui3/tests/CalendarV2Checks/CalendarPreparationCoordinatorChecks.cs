using Yomori.Models;
using Yomori.Services;

internal static class CalendarPreparationCoordinatorChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var events = new List<string>();
        void Current() => events.Add("current");
        Task<CalendarChannelPreparation.AgentObservation> Agent(bool ready = true) =>
            Task.FromResult(new CalendarChannelPreparation.AgentObservation(ready,
                ready ? null : "missing payload", ready ? null : "missing start"));
        Task<CalendarChannelPreparation.RdpObservation> Rdp(bool credential = true, bool local = false,
            bool user = true, bool desktop = true) =>
            Task.FromResult(new CalendarChannelPreparation.RdpObservation(credential, local, user, desktop));

        // A normal online-only preflight cannot initiate a credential/RDP probe.
        var online = await CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.OnlineOnly, Current,
            () => { events.Add("agent"); return Agent(); },
            () => throw new InvalidOperationException("unexpected RDP"), default);
        check(online is null && events.SequenceEqual(["current", "agent", "current"]),
            "calendar online-only preflight only checks the agent and current identity");
        events.Clear();
        var result = await CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.CalendarConnect, Current,
            () => { events.Add("agent"); return Agent(); },
            () => { events.Add("rdp"); return Rdp(); }, default);
        check(result is null && events.SequenceEqual(["current", "agent", "current", "rdp", "current"]),
            "calendar connect preflight checks the identity around both actual probes");
        var failedAgent = await CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.CalendarConnect,
            () => { }, () => Agent(false), () => throw new InvalidOperationException("unexpected RDP"), default);
        check(failedAgent == "missing payload；missing start", "failed agent preflight never probes RDP");
        var missingCredential = await CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.CalendarConnect,
            () => { }, () => Agent(), () => Rdp(credential: false), default);
        check(missingCredential == "目标账户、凭据或远程桌面未就绪", "missing credential blocks calendar connection");
        var missingLocalUser = await CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.CalendarConnect,
            () => { }, () => Agent(), () => Rdp(local: true, user: false), default);
        check(missingLocalUser is not null, "local RDP preflight requires the actual target user");
        var disabledLocalRdp = await CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.CalendarConnect,
            () => { }, () => Agent(), () => Rdp(local: true, desktop: false), default);
        check(disabledLocalRdp is not null, "local RDP preflight requires Remote Desktop");
        var nonLocal = await CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.CalendarConnect,
            () => { }, () => Agent(), () => Rdp(local: false, user: false, desktop: false), default);
        check(nonLocal is null, "remote targets retain remote-specific readiness semantics");

        using (var cancelled = new CancellationTokenSource())
        {
            var pending = new TaskCompletionSource<CalendarChannelPreparation.AgentObservation>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var work = CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.CalendarConnect,
                () => cancelled.Token.ThrowIfCancellationRequested(),
                () => pending.Task, () => throw new InvalidOperationException("unexpected RDP"), cancelled.Token);
            cancelled.Cancel();
            try { await work; check(false, "cancelled preflight must not report ready"); }
            catch (OperationCanceledException) { check(!pending.Task.IsCompleted, "preflight cancels its wait without opening RDP"); }
            pending.TrySetResult(new(true, null, null));
        }

        // Generation can be stale even when the external cancellation token is not signalled.
        var generationCurrent = true;
        var rdpCalls = 0;
        void EnsureGeneration()
        {
            if (!generationCurrent) throw new OperationCanceledException();
        }
        try
        {
            await CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.CalendarConnect,
                EnsureGeneration, () => { generationCurrent = false; return Agent(); },
                () => { rdpCalls++; return Rdp(); }, default);
            check(false, "stale agent callback must not report ready");
        }
        catch (OperationCanceledException)
        {
            check(rdpCalls == 0, "stale identity after agent preflight prevents later RDP probe");
        }
        generationCurrent = true;
        try
        {
            await CalendarChannelPreparation.PreflightAsync(ChannelLaunchPolicy.CalendarConnect,
                EnsureGeneration, () => Agent(),
                () => { generationCurrent = false; return Rdp(); }, default);
            check(false, "stale RDP callback must not report ready");
        }
        catch (OperationCanceledException)
        {
            check(true, "stale identity after actual RDP preflight prevents readiness");
        }

        // Connection serialization owns exactly the acquired semaphore slot. The real UI host
        // injects the proof/online checks and actual native connection initiation.
        using (var connectionGate = new SemaphoreSlim(1, 1))
        {
            var trace = new List<string>();
            var issue = await CalendarChannelPreparation.WithConnectionGateAsync(connectionGate,
                TimeSpan.FromSeconds(1), checkPlan => { trace.Add(checkPlan ? "plan" : "cheap"); return null; },
                () => { trace.Add("online"); return false; },
                () => { trace.Add("policy"); return Task.FromResult(true); },
                (proven, elapsed, deadline) =>
                {
                    trace.Add("initiate");
                    check(proven && connectionGate.CurrentCount == 0 && deadline == TimeSpan.FromSeconds(1),
                        "connection callback receives policy evidence under the acquired gate");
                    return Task.FromResult<StartupFailure?>(null);
                },
                error => throw new InvalidOperationException("unexpected gate error", error));
            check(issue is null && connectionGate.CurrentCount == 1 &&
                trace.SequenceEqual(["plan", "online", "policy", "plan", "online", "initiate"]),
                "connection gate probes and checks ownership before one actual invocation then releases");

            var onlineFast = await CalendarChannelPreparation.WithConnectionGateAsync(connectionGate,
                TimeSpan.FromSeconds(1), _ => null, () => true,
                () => throw new InvalidOperationException("unexpected policy"),
                (_, _, _) => throw new InvalidOperationException("unexpected initiation"), _ => { });
            check(onlineFast is null && connectionGate.CurrentCount == 1,
                "an agent already online after gate acquisition does not read policy or initiate");

            var generation = true;
            var stale = await CalendarChannelPreparation.WithConnectionGateAsync(connectionGate,
                TimeSpan.FromSeconds(1), _ => generation ? null : "stale", () => false,
                () => { generation = false; return Task.FromResult(true); },
                (_, _, _) => throw new InvalidOperationException("unexpected initiation"), _ => { });
            check(stale is { Stopped: false, Message: "stale" } && connectionGate.CurrentCount == 1,
                "old identity after policy probe cannot initiate connection");

            var reported = false;
            var failed = await CalendarChannelPreparation.WithConnectionGateAsync(connectionGate,
                TimeSpan.FromSeconds(1), _ => null, () => false,
                () => throw new IOException("fixture policy failure"),
                (_, _, _) => throw new InvalidOperationException("unexpected initiation"),
                error => { reported = error is IOException; });
            check(failed is { Stopped: false, Message: "连接准备失败或超时" } && reported && connectionGate.CurrentCount == 1,
                "policy error reports its original failure and releases the gate");
        }

        using (var busyGate = new SemaphoreSlim(0, 1))
        {
            var timeout = await CalendarChannelPreparation.WithConnectionGateAsync(busyGate,
                TimeSpan.Zero, _ => null, () => throw new InvalidOperationException("unexpected online"),
                () => throw new InvalidOperationException("unexpected policy"),
                (_, _, _) => throw new InvalidOperationException("unexpected initiation"), _ => { });
            check(timeout is { Stopped: false, Message: "等待连接入口超时" } && busyGate.CurrentCount == 0,
                "unacquired timeout never releases another connection owner's gate");
            var cancelledWhileQueued = await CalendarChannelPreparation.WithConnectionGateAsync(busyGate,
                TimeSpan.FromSeconds(1), checkPlan => checkPlan ? "wrong check" : new StartupFailure("stopped", true),
                () => throw new InvalidOperationException("unexpected online"),
                () => throw new InvalidOperationException("unexpected policy"),
                (_, _, _) => throw new InvalidOperationException("unexpected initiation"), _ => { });
            check(cancelledWhileQueued is { Stopped: true, Message: "stopped" } && busyGate.CurrentCount == 0,
                "queued obsolete request stops before acquiring, probing or releasing the gate");
        }

        static CalendarCoordinator.SlotConflictCandidate Candidate(string label, string target, int port,
            bool local = false, bool ready = true) => new(ready, local, target, port, label);
        var decisions = CalendarCoordinator.EvaluateSlotConflicts([
            Candidate("a", "target-a", 1),
            Candidate("b", "TARGET-A", 2),
            Candidate("c", "target-c", 1),
            Candidate("d", "target-c", 2),
            Candidate("e", "target-e", 5, ready: false),
            Candidate("f", "target-e", 5, local: true),
            Candidate("g", "target-g", 9),
        ], 0, 2);
        check(decisions.SequenceEqual([null, "与通道「a」使用同一目标会话", "与通道「a」的代理端口冲突",
            null, null, null, "已达远程并发上限"]),
            "calendar conflicts preserve first owner, rejected capacity and local allowance");
        var oldPreview = CalendarCoordinator.EvaluateSlotConflicts([
            Candidate("incomplete-a", "", 0),
            Candidate("incomplete-b", "", 0),
        ], 0, 3);
        check(oldPreview.All(reason => reason is null), "legacy preview allows incomplete endpoints until preflight");
        var exhausted = CalendarCoordinator.EvaluateSlotConflicts([
            Candidate("remote", "same", 2),
            Candidate("local", "same", 0, local: true),
        ], 2, 2);
        check(exhausted[0] is not null && exhausted[1] is null,
            "remote capacity rejection does not reserve a target or block local execution");

        var rawPreview = CalendarCoordinator.EvaluateSlotConflicts([
            Candidate("empty", "", 0),
            Candidate("large-port", "*", 65536),
            Candidate("blocked-port", "free", 65536),
            Candidate("reused-target", "free", 0, local: true),
            Candidate("wildcard", "*", 0, local: true),
            Candidate("spaced", " free ", 0, local: true),
        ], 0, 2);
        check(rawPreview.SequenceEqual([null, null, "与通道「large-port」的代理端口冲突", null,
            "与通道「large-port」使用同一目标会话", null]),
            "preview preserves wildcard, oversized port, verbatim target and conflict precedence until preflight");
        var strict = Yomori.Domain.Calendar.CalendarChannelConflictRules.Evaluate([
            new("empty", "", 0), new("large-port", "*", 65536),
            new("valid", "free", 1),
        ], 0, 2);
        check(!strict.Decisions[0].Accepted && !strict.Decisions[1].Accepted &&
            strict.Decisions[2].Accepted && strict.RemoteCapacityUsed == 1,
            "strict endpoint admission still rejects preview-only malformed candidates without reserving capacity");

        static bool HandedOff(bool remote, Observation? prior, Observation? current) =>
            CalendarCoordinator.WasHandedOff(remote, prior, current,
                item => item.Command, item => item.Completed, item => item.LocalStarted, item => item.Pending);
        var old = new Observation(true, false, "", true);
        check(!HandedOff(true, old, old) && !HandedOff(true, old, null),
            "prior instance or absent instance is not a new handoff");
        check(HandedOff(true, old, new(true, false, "", false)), "remote handoff accepts actual command evidence");
        check(!HandedOff(true, old, new(false, true, "", false)), "completed remote without command is not dispatched");
        check(HandedOff(true, old, new(false, false, "", true)), "pending remote start is queue handoff");
        check(!HandedOff(false, old, new(false, true, "本地执行启动失败", false)), "local startup failure is not a handoff");
        check(!HandedOff(false, old, new(false, true, "已停止", false)), "stop before RunAsync is not a handoff");
        check(!HandedOff(false, old, new(false, false, "启动确认中", true)), "registration alone is not a local handoff");
        check(HandedOff(false, old, new(false, true, "已停止", false, true)), "stopped after launch is a handoff");
        check(HandedOff(false, old, new(false, true, "完成", false, true)), "completed local is a true handoff");
    }

    private sealed record Observation(bool Command, bool Completed, string Status, bool Pending, bool LocalStarted = false);
}
