using Yomori.Models;
using Yomori.Services;
using Target = Yomori.Services.AgentStartGate.Target;
using Check = Yomori.Services.AgentStartGate.Check;

namespace Yomori.UseCases.Runs;

internal enum AgentReadiness { Ready, Missing, NeedsConfirmation, Cancelled, Stale }
internal enum AgentChoice { Cancel, Recheck, Repair }
internal readonly record struct AgentSelection(RdpChannel? Original, Target Target);

internal interface IAgentPreflightEffects
{
    Task OnOwner(Action action);
    AgentSelection? Capture(RdpChannel channel, bool snapshot);
    Task<Check> Probe(Target target);
    Task<AgentChoice> Confirm(Check[] gaps, string previous);
    Task<string> Repair(Check[] local);
}

// A ready deployment is not an online/receipt signal. Only explicit interactive requests can repair.
internal sealed class AgentPreflight(IAgentPreflightEffects effects, TimeSpan? timeout = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task<Check> CheckChannelAgentAsync(Target target)
    {
        var probe = effects.Probe(target);
        try
        {
            var check = await probe.WaitAsync(timeout ?? TimeSpan.FromSeconds(20));
            if (check.Channel != target) return new(target, false, "代理检查目标已变化", null);
            return check;
        }
        catch (TimeoutException error)
        {
            FailureLog.Write("agent-preflight.timeout", error, target.TaskChannelId, code: target.AgentPort);
            _ = probe.ContinueWith(task => FailureLog.Write("agent-preflight.failed-after-timeout", task.Exception,
                    target.TaskChannelId, code: target.AgentPort), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new(target, RdpTargets.IsLocal(RdpTargets.Normalize(target.Host)), "代理部署检查超时", "无法核验登录自启计划");
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-preflight.probe", error, target.TaskChannelId, code: target.AgentPort);
            throw;
        }
    }

    internal async Task<AgentReadiness> EnsureAsync(IEnumerable<RdpChannel> channels, bool allowInteractiveRepair,
        Func<bool>? current = null, bool snapshot = false, CancellationToken cancellation = default,
        Func<string, bool>? included = null)
    {
        var selected = channels.ToArray();
        if (selected.Length == 0) return AgentReadiness.Ready;
        AgentSelection?[] original = [];
        Target[] targets = [];
        AgentSelection?[] Capture() => selected.Select(channel => effects.Capture(channel, snapshot)).ToArray();
        bool Valid()
        {
            if (cancellation.IsCancellationRequested || current?.Invoke() == false) return false;
            var live = Capture();
            if (original.Length != live.Length || !original.Zip(live).All(pair =>
                pair.First is { } before && pair.Second is { } after &&
                ReferenceEquals(before.Original, after.Original) && before.Target == after.Target)) return false;
            // Only the owner can narrow an initial plan. A removed scope must not cause a repair prompt.
            targets = original.Where((_, index) => included?.Invoke(selected[index].Id) != false)
                .Select(item => item!.Value.Target).Distinct().ToArray();
            return true;
        }
        async Task<bool> StillCurrent()
        {
            var valid = false;
            await effects.OnOwner(() => valid = Valid());
            return valid;
        }
        var entered = false;
        try
        {
            await effects.OnOwner(() => original = Capture());
            await _gate.WaitAsync(cancellation);
            entered = true;
            if (!await StillCurrent()) return AgentReadiness.Stale;
            var previous = string.Empty;
            while (true)
            {
                var checks = await Task.WhenAll(targets.Select(CheckChannelAgentAsync)).WaitAsync(cancellation);
                var gaps = checks.Where(check => !check.Ready).ToArray();
                if (!await StillCurrent()) return AgentReadiness.Stale;
                gaps = gaps.Where(gap => targets.Contains(gap.Channel)).ToArray();
                if (gaps.Length == 0) return AgentReadiness.Ready;
                if (!allowInteractiveRepair) return AgentReadiness.Missing;
                var local = gaps.Where(gap => gap.IsLocal && RdpTargets.IsLocal(RdpTargets.Normalize(gap.Channel.Host))).ToArray();
                Task<AgentChoice>? prompt = null;
                await effects.OnOwner(() =>
                {
                    if (!Valid()) return;
                    prompt = gaps.All(gap => targets.Contains(gap.Channel))
                        ? effects.Confirm(gaps, previous) : Task.FromResult(AgentChoice.Recheck);
                });
                if (prompt is null) return AgentReadiness.Stale;
                var choice = await prompt;
                if (choice == AgentChoice.Cancel) return AgentReadiness.Cancelled;
                if (!await StillCurrent()) return AgentReadiness.Stale;
                if (choice != AgentChoice.Repair) continue;
                if (local.Length == 0) return AgentReadiness.NeedsConfirmation;
                Task<string>? repair = null;
                await effects.OnOwner(() =>
                {
                    if (!Valid()) return;
                    var remaining = local.Where(gap => targets.Contains(gap.Channel)).ToArray();
                    repair = remaining.Length == 0 ? Task.FromResult(previous) : effects.Repair(remaining);
                });
                if (repair is null) return AgentReadiness.Stale;
                previous = await repair;
                if (!await StillCurrent()) return AgentReadiness.Stale;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            FailureLog.Write("agent-preflight.cancelled", level: FailureLog.Level.Info, localOnly: true, coalesce: true);
            return AgentReadiness.Cancelled;
        }
        finally { if (entered) _gate.Release(); }
    }
}
