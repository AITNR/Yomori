using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal bool CanEditMcpConfiguration => !_applyingConfig;

    internal event Action? McpDisplayPreferencesChanged;

    internal void RefreshMcpDisplayPreferences(bool clientModeChanged)
    {
        if (clientModeChanged && !ClientModes.UsesMstscax(RdpSettings.ClientMode))
            CloseIdleMstscaxChannels();
        RequestSurfaceRefresh();
        Post(() => McpDisplayPreferencesChanged?.Invoke());
    }

    internal void RefreshMcpAppearance() => Post(() =>
    {
        App.MainWindow?.ApplyThemePreference(Config.Theme);
        App.MainWindow?.ApplyBackdrop();
        McpDisplayPreferencesChanged?.Invoke();
    });

    internal bool SaveMcpConfiguration(Action apply, Action rollback, bool channelsChanged = false, bool tasksChanged = false)
    {
        if (!CanEditMcpConfiguration) return false;
        var orders = Tasks.Select(t => (t, t.Order)).ToArray();
        var saved = TrySaveEdit("mcp.config-edit", Guid.NewGuid().ToString("N"), apply, () =>
        {
            rollback();
            foreach (var (task, order) in orders) task.Order = order;
            Config.Tasks = new(Tasks);
        }, syncStartup: false);
        if (!saved) return false;
        if (channelsChanged) ReloadChannels(refreshReadiness: false);
        if (tasksChanged)
        {
            TaskListRevision++;
            RefreshChannelScopes();
        }
        return true;
    }

    internal (bool Started, string Message, string[] Channels) StartFromMcp(string? channelId, IReadOnlyList<TaskConfig>? selectedTasks)
    {
        if (ScriptTransferGate.BlocksStart) return (false, "脚本正在下载或更新，请稍后再启动。", []);

        SaveConfig();

        IEnumerable<TaskConfig> source;
        if (selectedTasks is { Count: > 0 })
        {
            var picked = new List<TaskConfig>(selectedTasks.Count + 4);
            var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in selectedTasks)
            {
                var clone = t.Clone();
                clone.Enabled = true;
                picked.Add(clone);
                scopes.Add(TaskScopePlanner.NormalizeId(t.ChannelId));
            }
            foreach (var finish in Tasks.Where(t => t.IsFinishTask &&
                TaskCompatibilityGuard.IsEffectivelyEnabled(t) &&
                scopes.Contains(TaskScopePlanner.NormalizeId(t.ChannelId))))
                picked.Add(finish.Clone());
            source = picked;
        }
        else if (!string.IsNullOrWhiteSpace(channelId))
        {
            var scope = TaskScopePlanner.NormalizeId(channelId);
            source = Tasks.Where(t => string.Equals(TaskScopePlanner.NormalizeId(t.ChannelId), scope, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            source = Tasks;
        }

        var plan = RdpChannelPlanner.Plan(
            source, Config.Rdp.Channels, RdpSettings.Enabled, localEnabled: Config.LocalExecutionEnabled);

        if (plan.IsEmpty)
        {
            return (false, string.IsNullOrWhiteSpace(channelId)
                ? "当前没有可执行的启用任务。"
                : $"通道「{channelId}」没有可执行的任务。", []);
        }

        var blocked = TaskCompatibilityGuard.FirstEnabledIssue(
            plan.LocalTasks.Concat(plan.ToLaunch.SelectMany(entry => entry.Tasks)));
        if (blocked is not null)
        {
            LogCompatibilityRejection("mcp-start", blocked);
            return (false, blocked.Reason, []);
        }

        // Keep the reservation through the synchronous prefix of the selected async start.
        using var admission = BeforeChannelWork(plan.ToLaunch.Select(p => p.Channel));
        plan = AllowedChannels(plan, admission);
        if (admission.Blocked && plan.ToLaunch.Count == 0 && plan.LocalTasks.Count == 0)
            return (false, CodexObservationGuard.BusyReason, []);
        var notice = admission.Blocked ? "已跳过正在实测的通道。" : "";
        var launched = plan.ToLaunch.Select(p => p.Channel.Id).ToList();
        if (plan.LocalTasks.Count > 0) launched.Add("local");

        if (string.IsNullOrWhiteSpace(channelId) && selectedTasks is not { Count: > 0 })
        {
            if (IsRunning) return (false, "任务队列已在运行中。", launched.ToArray());
            _ = StartWithChannelAgentsAsync(plan);
            return (true, "已受理日常任务队列。" + notice, launched.ToArray());
        }

        if (!IsRunning)
        {
            _ = StartWithChannelAgentsAsync(plan);
            return (true, "已受理指定任务。" + notice, launched.ToArray());
        }

        if (plan.ToLaunch.Count == 1 && plan.LocalTasks.Count == 0)
        {
            var target = plan.ToLaunch[0];
            if (ActiveRunForScope(target.Channel.Id) is not null)
                return (false, $"通道「{target.Channel.DisplayName}」已在运行中。", [target.Channel.Id]);
            if (_runAbortRequested)
                return (false, "当前队列正在停止，请稍后再试。", []);
            _ = StartAdditionalScopeFromMcpAsync(target);
            return (true, $"已受理通道「{target.Channel.DisplayName}」的追加任务。" + notice, [target.Channel.Id]);
        }

        return (false, "任务队列已在运行中，请先停止或按单个空闲通道启动。", []);
    }

    private async Task StartAdditionalScopeFromMcpAsync(ChannelPlan target)
    {
        using var sharing = BeforeChannelWork([target.Channel]);
        if (sharing.Blocked) { AppendLog(CodexObservationGuard.BusyReason); return; }
        var id = target.Channel.Id;
        var previous = _sessions.FindIndex(s => string.Equals(s.ChannelId, id, StringComparison.OrdinalIgnoreCase));
        var next = CreateRunSession(target.Channel, target.Tasks.Count);
        if (previous >= 0)
        {
            var replaceActive = ReferenceEquals(_activeSession, _sessions[previous]);
            _sessions[previous] = next;
            if (replaceActive) ActiveSession = next;
        }
        else _sessions.Add(next);
        RaiseSessionsChanged();

        var run = ActiveRunForScope(id);
        if (run is null || !_runBatch.Register(run))
        {
            FailureLog.Write("run.mcp-scope-registration-rejected", correlation: _runBatch.Id);
            return;
        }
        RunCompletionStep("run.set-running", _runBatch.Id, () => IsRunning = true);
        RunCompletionStep("run.publish-start", _runBatch.Id, RaisePanelChanged);
        var batchId = _runBatch.Id;
        try
        {
            run.SetStatusText("正在检查通道代理…");
            MirrorSessionIfActive(run);
            if (!await EnsureChannelAgentsAsync([target.Channel]) || run.StopBeforeCommand)
            {
                await FinishStartupOnUiAsync(run, run.StopBeforeCommand ? "已停止" : "通道代理未就绪", batchId);
                return;
            }
            await RunChannelsAsync([target], prevalidated: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("run.mcp-scope-start", error, batchId);
            await FinishStartupOnUiAsync(run, "通道启动失败", batchId);
        }
    }
}
