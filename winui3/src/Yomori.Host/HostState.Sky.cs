using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // An explicit, one-shot metadata request cannot create an input or sharing lease.
    private readonly HashSet<Guid> _inspecting = [];
    private async Task<Reply> InspectSkyAsync(Guid id, Command c, int peer, CancellationToken wait)
    {
        Reply Denied() => Failure(id, "denied", "sky", "无法确认独立窗口或本机代理。",
            "请在前台单路直传窗口中检查，先结束任务和人工输入。");
        if (c.Enabled != true || c.Operation != Guid.Empty || peer <= 0 || c.Binding == Guid.Empty ||
            !_surfaces.TryGetValue(c.Instance, out var session) || session.Target.Mode != "direct_gpu" ||
            c.Channel != session.Target.Channel || _agent?.All.SingleOrDefault(a => a.Channel == c.Channel) is not { } agent ||
            agent.InspectionGeneration(session.Target) is not string generation) return Denied();
        bool Current()
        {
            if (wait.IsCancellationRequested || _blocked || _maintenance || ShuttingDown || _config.WizardPending ||
                _inputOperation != null || _manualGrant != null || _active != null || _repairOperation != null ||
                !_surfaces.TryGetValue(c.Instance, out var live) || !ReferenceEquals(live, session) ||
                session.View.State != "connected" || session.Target.InputLocked || !session.Owns(c.Lease) ||
                !ManualInput.Focused(c.ViewerWindow ?? 0, peer) || _viewers.GetValueOrDefault(c.Instance) != peer ||
                !_gpu.TryGetValue(session.Target.Channel, out var gpu) || gpu.Retiring || gpu.Lease != c.Lease ||
                gpu.View is not { Sequence: > 0, Phase: "stream" } frame || frame.Binding != c.Binding ||
                !agent.SeparateSession || agent.InspectionGeneration(session.Target) != generation ||
                _config.AgentReadiness(agent) != "ready") return false;
            try { _config.CheckCurrent(); return _config.Target(c.Channel, session.Target.Mode) == session.Target; }
            catch (InvalidOperationException) { return false; }
        }
        if (!Current() || !_inspecting.Add(c.Instance)) return Denied();
        SkyInspection result;
        var started = Environment.TickCount64;
        _gate.Release();
        try { result = await agent.InspectForegroundAsync(generation, wait); }
        catch (Exception error)
        {
            Yomori.Services.FailureLog.Write("workspace.sky-inspect", code: error.HResult, correlation: c.Instance.ToString("N"), localOnly: true);
            result = new("", 0, 0);
        }
        finally { await _gate.WaitAsync(); _inspecting.Remove(c.Instance); }
        if (result.Width == 0 || Environment.TickCount64 - started >= 6000 || !Current()) return Denied();
        return new(id, Position, Sky: result);
    }
}
