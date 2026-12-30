using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Runs;
using Target = Yomori.Services.AgentStartGate.Target;
using Check = Yomori.Services.AgentStartGate.Check;

internal sealed class AgentPreflightChecks : IAgentPreflightEffects
{
    private RdpChannel _live = new() { Id = "a0b1c2d3" };
    private Target _target = new("test", "127.0.0.1", "test", "a0b1c2d3", 32000, null, false);
    private AgentChoice _choice = AgentChoice.Cancel;
    private int _prompts, _repairs, _probes;
    private Action? _duringPrompt;
    private TaskCompletionSource<Check>? _waiting;
    public Task OnOwner(Action action) { action(); return Task.CompletedTask; }
    public AgentSelection? Capture(RdpChannel channel, bool snapshot) => new AgentSelection(_live, _target);
    public Task<Check> Probe(Target target)
    {
        _probes++;
        return _waiting?.Task ?? Task.FromResult(new Check(target, true, _repairs == 0 ? "missing" : null, null));
    }
    public Task<AgentChoice> Confirm(Check[] gaps, string previous)
    {
        _prompts++;
        _duringPrompt?.Invoke();
        return Task.FromResult(_choice);
    }
    public Task<string> Repair(Check[] local)
    {
        if (local.Length != 1 || local[0].Channel != _target) throw new InvalidOperationException("Wrong target");
        _repairs++;
        return Task.FromResult("ok");
    }
    private static void Require(bool ok) { if (!ok) throw new InvalidOperationException("Agent preflight contract"); }
    internal static async Task Run()
    {
        var e = new AgentPreflightChecks();
        var gate = new AgentPreflight(e);
        Require(await gate.EnsureAsync([e._live], false) == AgentReadiness.Missing && e._prompts == 0);
        Require(await gate.EnsureAsync([e._live], true) == AgentReadiness.Cancelled && e._repairs == 0);
        e._choice = AgentChoice.Repair;
        e._duringPrompt = () => e._live = e._live.Clone();
        Require(await gate.EnsureAsync([e._live], true) == AgentReadiness.Stale);
        e._duringPrompt = () => e._target = e._target with { User = "changed" };
        Require(await gate.EnsureAsync([e._live], true) == AgentReadiness.Stale);
        var stopped = false;
        e._duringPrompt = () => stopped = true;
        Require(await gate.EnsureAsync([e._live], true, () => !stopped) == AgentReadiness.Stale && e._repairs == 0);
        stopped = false;
        Require(await gate.EnsureAsync([e._live], true, included: _ => !stopped) == AgentReadiness.Ready &&
            stopped && e._repairs == 0); // Scope withdrawn while the repair prompt was open.
        e._duringPrompt = null;
        e._waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var pending = gate.EnsureAsync([e._live], true, cancellation: cancel.Token);
        cancel.Cancel();
        Require(await pending == AgentReadiness.Cancelled);
        Require(await new AgentPreflight(e, TimeSpan.Zero).EnsureAsync([e._live], false) == AgentReadiness.Missing);
        e._waiting.SetResult(new(e._target, true, null, null));
        e._waiting = null;
        var local = e._target;
        e._target = local with { Host = "192.0.2.10" };
        Require(await gate.EnsureAsync([e._live], true) == AgentReadiness.NeedsConfirmation && e._repairs == 0);
        e._target = local;
        e._waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.EnsureAsync([e._live], false);
        var queued = gate.EnsureAsync([e._live], true);
        var probes = e._probes;
        e._live = e._live.Clone();
        e._waiting.SetResult(new(local, true, null, null));
        Require(await first == AgentReadiness.Stale && await queued == AgentReadiness.Stale &&
            e._probes == probes && e._repairs == 0);
        e._waiting = null;
        var count = e._probes;
        Require(await gate.EnsureAsync([e._live], true) == AgentReadiness.Ready && e._repairs == 1 && e._probes == count + 2);
    }
}
