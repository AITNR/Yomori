using System.Diagnostics;
using Yomori.Backend;
using Yomori.Backend.Windows;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // A deferred channel has a durable command ID but no agent generation until the
    // authenticated listener reports readiness. Only this host can bind it, once.
    private async Task<string> AdmitAgentAsync(Work work, CancellationToken stop)
    {
        var endpoint = (_agent ?? _planAgents)?.Require(work.Channel) ?? throw new InvalidOperationException("代理监听未启用。");
        var elapsed = Stopwatch.StartNew();
        GraphicsSession? owned = null;
        bool requested = false, admitted = false;
        try
        {
            while (true)
            {
                await _gate.WaitAsync(stop);
                try
                {
                    stop.ThrowIfCancellationRequested();
                    if (_active is not Guid op || _owner.ActiveBatch != work.Batch || _blocked || _maintenance || ShuttingDown ||
                        !_entries.TryGetValue(op, out var entry) || entry.Run is not { } run || run.Batch != work.Batch ||
                        run.Channels == null || !_calendar.CanResume(work, Today))
                        throw new InvalidOperationException("等待期间日期、配置或认领已变化，未派发。");
                    if (elapsed.Elapsed >= TimeSpan.FromSeconds(work.AgentWaitSeconds))
                        throw new InvalidOperationException("等待通道代理超时，未派发。请核对会话及登录任务。");
                    var state = endpoint.ReadinessForDispatch;
                    if (state == "ready")
                    {
                        var generation = endpoint.Check(work.Channel);
                        stop.ThrowIfCancellationRequested();
                        if (!_owner.BindAgent(work, generation)) throw new InvalidOperationException("本次代理等待已失效。");
                        var lanes = run.Channels.Select(row => row.Channel == work.Channel && row.CommandId == work.Command &&
                            row.Claim == work.Claim ? row with { Generation = generation } : row).ToArray();
                        if (!lanes.Any(row => row.Channel == work.Channel && row.Generation == generation))
                            throw new InvalidOperationException("原派发记录已改变。");
                        Save(entry with { Run = run with { Channels = lanes, Generation = lanes.Length == 1 ? generation : null } });
                        admitted = true;
                        Changed("agent-bound", work.Batch);
                        return generation;
                    }
                    if (state is not ("offline" or "pending"))
                        throw new InvalidOperationException("代理账户、会话、权限或状态不匹配，未派发。");
                    if (work.AutoConnect && state == "offline")
                    {
                        if (!_allowGraphics || _agent?.AllowAutoConnect != true || _desktopPrompt != null)
                            throw new InvalidOperationException("自动连接授权不可用或正在人工确认连接。");
                        var target = _config.AutomaticTarget(work.Channel);
                        if (owned == null && !_surfaces.Values.Any(s => s.Target.Channel == work.Channel))
                        {
                            if (_surfaces.Count >= 16 || _surfaces.Values.Any(s =>
                                string.Equals(s.Target.User, target.User, StringComparison.OrdinalIgnoreCase)))
                                throw new InvalidOperationException("该账户已有画面或图形宿主已达上限。");
                            stop.ThrowIfCancellationRequested();
                            owned = new GraphicsSession(Guid.NewGuid(), target, _config.WorkingSetTrimCancellation);
                            _surfaces.Add(owned.Instance, owned);
                            Changed("surface-prepare", work.Channel);
                        }
                        if (owned != null)
                        {
                            if (!_surfaces.TryGetValue(owned.Instance, out var live) || !ReferenceEquals(live, owned) ||
                                owned.Target != target || owned.Ended || owned.View.State is "failed" or "disconnected" or "closing")
                                throw new InvalidOperationException("自动连接已结束，请手动核对目标、凭据和证书。");
                            if (!requested && owned.View.State == "ready" && endpoint.ReadinessForDispatch == "offline")
                            {
                                stop.ThrowIfCancellationRequested();
                                owned.Confirm(savedOnly: true);
                                requested = true;
                            }
                        }
                    }
                }
                finally { _gate.Release(); }
                await Task.Delay(500, stop);
            }
        }
        finally
        {
            if (owned != null && (!admitted || !requested))
            {
                await _gate.WaitAsync();
                try
                {
                    if (_surfaces.TryGetValue(owned.Instance, out var current) && ReferenceEquals(current, owned) &&
                        !owned.View.Mounted && owned.View.State is not ("connected" or "presenting")) owned.Close();
                }
                finally { _gate.Release(); }
            }
        }
    }
}
