using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private sealed record RepairPrompt(Guid Token, int Peer, string Version, long Revision,
        WorkspaceAgent Agent, WorkspaceAgent.RepairProposal Proposal, long Created);
    private RepairPrompt? _repairPrompt;
    private Guid? _repairOperation;
    private bool CanRepair(WorkspaceAgent agent, Command c) => _agent?.AllowRepair == true &&
        !_repairOperation.HasValue && !_active.HasValue && _owner.ActiveBatch == null && !_packages.Busy &&
        !_inputOperation.HasValue && !_blocked && !_maintenance && !ShuttingDown && !_config.WizardPending &&
        _surfaces.Count == 0 && _window == null && _desktopPrompt == null && c.Version == _config.Version &&
        c.Revision == _calendar.Revision && _config.IsConfiguredChannel(agent.Channel) &&
        agent.SeparateSession && !agent.Online && _config.AgentReadiness(agent) == "offline";

    private async Task<Reply> RepairAgentAsync(Guid id, Command c, int peer)
    {
        if (_entries.TryGetValue(c.Operation, out var prior))
            return prior.Intent != c ? Failure(id, "conflict", "agent", "操作号冲突。", "请查询原操作。") :
                _repairOperation == c.Operation ? Busy(id) : Describe(id, prior);
        if (_repairPrompt is not { } prompt || prompt.Peer != peer || prompt.Token != c.Instance ||
            peer <= 0 || c.Operation == Guid.Empty || c.Enabled != true || prompt.Agent.Channel != c.Channel ||
            prompt.Version != c.Version || prompt.Revision != c.Revision || Environment.TickCount64 - prompt.Created >= 60000 ||
            c != new Command("repair-agent", c.Operation, c.Revision, Channel: c.Channel, Version: c.Version, Instance: c.Instance, Enabled: true))
            return Failure(id, "denied", "agent", "缺少有效的本机部署确认。", "请重新检查代理并确认目标。");
        _repairPrompt = null;
        if (!CanRepair(prompt.Agent, c)) return Busy(id);
        var entry = new Entry(c, "pending");
        bool submitted = false;
        try
        {
            using var pinned = _config.PinCurrent();
            Save(entry);
            _repairOperation = c.Operation;
            CancelAutoExit();
            _gate.Release();
            try
            {
                await Task.Run(() => prompt.Agent.RepairInstallation(prompt.Proposal, () => submitted = true));
                entry = entry with { State = "completed", Revision = c.Revision };
            }
            catch (Exception) when (!submitted)
            {
                entry = entry with { State = "rejected", Error = new("rejected", "agent", "未切换登录任务。",
                    "请检查管理员权限、本机账户、随包文件和计划服务，重新检查后再确认。") };
            }
            finally { await _gate.WaitAsync(); }
            Save(entry);
            Changed("repair-agent", c.Channel);
            return Describe(id, entry);
        }
        catch
        {
            if (!_repairOperation.HasValue)
                return Failure(id, "storage", "agent", "无法锁定配置或保存记录，未部署。", "请核对工作区并刷新。");
            Block();
            return Failure(id, "uncertain", "agent", "无法核实修复结果。", "请核实独立登录任务和原操作号。", true);
        }
        finally { _repairOperation = null; }
    }
}
