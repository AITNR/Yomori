using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Configuration;

/// <summary>配置保存协调器需要的宿主能力，由主视图模型提供。</summary>
public interface IConfigSaveHost
{
    // 旧宿主在 SaveConfigNow 内自行通知并通过 ClearAutoSave 确认。
    ConfigAutoSaver? AutoSaver => null;

    Action? ConfigSavedHandlers => null;

    void RunOnConfigThread(Action action, string? correlation) => action();

    bool IsApplyingConfig { get; }

    void SetApplyingConfig(bool applying);

    bool SaveConfigNow(bool announce, string? correlation, bool syncStartup);

    void WritePreferences(string correlation) => throw new NotSupportedException();

    void ClearAutoSave() { }

    void WriteFailure(string operation, Exception? error, string? correlation, bool warning);
}

/// <summary>
/// 编辑、手动保存、计时器和退出共用配置所有者线程上的同步写入入口。
/// 宿主在文件替换成功后返回 true，随后由协调器确认版本并逐个通知订阅者。
/// </summary>
public sealed class ConfigSaveCoordinator
{
    private readonly IConfigSaveHost _host;
    private readonly ConfigAutoSaver _state;
    private bool _saving;
    private bool _flushRequested;

    public ConfigSaveCoordinator(IConfigSaveHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _state = host.AutoSaver ?? new ConfigAutoSaver();
    }

    public bool SaveNow(bool announce, string? correlation = null, bool syncStartup = true, bool retryOnFailure = true) =>
        Run("config", correlation, () => Write("config", _state.BeginExplicit(correlation, retryOnFailure),
            announce, syncStartup)).Succeeded;

    public bool ApplyPending(bool flush = false) =>
        Run("config.autosave", null, WritePending, flush).Succeeded;

    private ConfigEditResult WritePending() => _state.BeginPending() is { } attempt
        ? Write("config.autosave", attempt, announce: false, syncStartup: true)
        : ConfigEditResult.Success;

    // 串行范围包括应用、回滚和保存后的通知。同步回调不能等待自身结束，退出请求延到通知后处理。
    private ConfigEditResult Run(string operation, string? correlation, Func<ConfigEditResult> save,
        bool flush = false, bool preferences = false)
    {
        var result = ConfigEditResult.Failed(ConfigEditFailureStage.ConfigInProgress);
        try
        {
            _host.RunOnConfigThread(() =>
            {
                if (_saving || _state.IsApplying || _host.IsApplyingConfig)
                {
                    if (flush && _saving) _flushRequested = true;
                    else _host.WriteFailure(operation + "-config-in-progress", null, correlation, warning: true);
                    return;
                }

                _saving = true;
                try
                {
                    // A preference write must not consume the deferred edit before its timer is armed.
                    if (!preferences) _state.AcceptDeferredEdit();
                    result = save();
                    if ((flush || _flushRequested) && (result.Succeeded ||
                        (preferences && result.FailureStage != ConfigEditFailureStage.Rollback)))
                    {
                        _state.AcceptDeferredEdit();
                        if (!_state.HasPending) return;
                        // 只追加一次。订阅者持续修改或写失败都不能造成退出死循环。
                        var last = WritePending();
                        _state.AcceptDeferredEdit();
                        if (_state.HasPending)
                            _host.WriteFailure("config.flush-pending", null, _state.Correlation, warning: true);
                        // 已提交的编辑不能因为后续版本写失败而报告回滚。
                        if (flush) result = _state.HasPending ? ConfigEditResult.Failed(ConfigEditFailureStage.Save) : last;
                    }
                }
                finally
                {
                    _saving = false;
                    _flushRequested = false;
                }
            }, correlation);
        }
        catch (Exception error)
        {
            FailureLog.Write(operation + "-config-thread", error, correlation);
        }
        return result;
    }

    // Share the owner's serialization gate, not the task snapshot, startup or autosave acknowledgement.
    internal ConfigEditResult TrySavePreferences(string operation, string correlation,
        Action? apply = null, Action? rollback = null, Func<bool>? current = null) =>
        Run(operation, correlation, () =>
        {
            if (current is not null && !current()) return ConfigEditResult.Failed(ConfigEditFailureStage.Apply);
            var stage = ConfigEditFailureStage.Apply;
            _host.SetApplyingConfig(true);
            try
            {
                apply?.Invoke();
                stage = ConfigEditFailureStage.Save;
                _host.WritePreferences(correlation);
                return ConfigEditResult.Success;
            }
            catch (Exception error)
            {
                try { rollback?.Invoke(); }
                catch (Exception restore)
                {
                    stage = ConfigEditFailureStage.Rollback;
                    FailureLog.Write(operation + "-rollback", restore, correlation);
                }
                FailureLog.Write(operation, error, correlation, level: FailureLog.Level.Warning);
                return ConfigEditResult.Failed(stage);
            }
            finally { _host.SetApplyingConfig(false); }
        }, preferences: true);

    /// <summary>执行一次同步编辑。保存失败只回拨本次变更，保留之前积累的待保存内容。</summary>
    public ConfigEditResult TrySaveEdit(
        string operation,
        string correlation,
        Action apply,
        Action rollback,
        bool syncStartup = true) =>
        Run(operation, correlation, () => ApplyAndSave(operation, correlation, apply, rollback, syncStartup, announce: false));

    internal ConfigEditResult TrySaveAnnouncedEdit(string operation, string correlation, Action apply, Action rollback) =>
        Run(operation, correlation, () => ApplyAndSave(operation, correlation, apply, rollback, syncStartup: true, announce: true));

    private ConfigEditResult ApplyAndSave(string operation, string correlation, Action apply, Action rollback,
        bool syncStartup, bool announce)
    {
        try
        {
            SetValues(apply);
        }
        catch (Exception error)
        {
            FailureLog.Write(operation + "-apply", error, correlation);
            return Reject(ConfigEditFailureStage.Apply);
        }

        var attempt = _state.BeginExplicit(correlation, retryOnFailure: false);
        var result = Write(operation, attempt, announce, syncStartup);
        return result.Succeeded ? result : Reject(result.FailureStage);

        ConfigEditResult Reject(ConfigEditFailureStage stage)
        {
            try { SetValues(rollback); }
            catch (Exception error)
            {
                stage = ConfigEditFailureStage.Rollback;
                FailureLog.Write(operation + "-rollback", error, correlation);
            }

            _host.WriteFailure(operation + "-rejected", null, correlation, warning: true);
            return ConfigEditResult.Failed(stage);
        }

        void SetValues(Action set)
        {
            _host.SetApplyingConfig(true);
            try
            {
                set();
            }
            finally
            {
                _host.SetApplyingConfig(false);
            }
        }
    }

    private ConfigEditResult Write(string operation, ConfigAutoSaver.SaveAttempt attempt, bool announce, bool syncStartup)
    {
        var saved = false;
        try
        {
            saved = _host.SaveConfigNow(announce, attempt.Correlation, syncStartup);
        }
        catch (Exception error)
        {
            FailureLog.Write(operation + "-save", error, attempt.Correlation);
        }
        finally
        {
            _state.EndApply(attempt, saved);
        }
        if (!saved) return ConfigEditResult.Failed(ConfigEditFailureStage.Save);

        // 文件已经发布。订阅者现在可以产生下一次编辑，但不能递归写盘。
        try
        {
            if (_host.AutoSaver is null) _host.ClearAutoSave();
            if (_host.ConfigSavedHandlers is { } handlers)
            {
                foreach (Action handler in handlers.GetInvocationList())
                {
                    try { handler(); }
                    catch (Exception error) { FailureLog.Write("config.saved-subscriber", error, attempt.Correlation); }
                }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("config.refresh-after-save", error, attempt.Correlation);
        }
        return ConfigEditResult.Success;
    }
}

/// <summary>一次同步文件提交。仅在文件发布前恢复原清单及按对象记录的序号。</summary>
internal static class ConfigFileCommit
{
    // 返回是否需要刷新任务序号。启动项按宿主选项执行，补偿策略独立于文件提交。
    internal static bool Write(AppConfig config, IList<TaskConfig> tasks, ConfigManager manager,
        string correlation, Action? syncStartup, out string stage)
    {
        stage = "config.prepare-task-orders";
        var original = config.Tasks;
        var before = tasks.Select(task => (Task: task, task.Order)).ToArray();
        var committed = false;
        try
        {
            TaskScopePlanner.NormalizeOrdersByChannel(tasks, config.Rdp.Channels);
            var ordersChanged = before.Any(item => item.Task.Order != item.Order);
            config.Tasks = new List<TaskConfig>(tasks);
            stage = "config.sync-startup";
            syncStartup?.Invoke();
            stage = "config.save-attempt";
            config.Tasks.Sort((a, b) => a.Order.CompareTo(b.Order));
            // Sanitize can replace unrelated subtask collections, even when the file is locked.
            var snapshot = ConfigManager.SnapshotForSave(config);
            var pending = config.Rdp.Channels.Zip(snapshot.Rdp.Channels)
                .Where(pair => pair.First?.AgentPort == 0).ToArray();
            if (pending.Length > 0) snapshot.Rdp.AssignMissingAgentPorts();
            manager.Save(snapshot, correlation);
            committed = true;
            PublishAgentPorts(config, pending, correlation);
            return ordersChanged;
        }
        finally
        {
            if (!committed)
            {
                config.Tasks = original;
                foreach (var (task, order) in before)
                {
                    try { task.Order = order; }
                    catch (Exception restoreError) { FailureLog.Write("config.restore-task-order", restoreError, correlation); }
                }
            }
        }
    }

    // 只补齐本次提交中仍属同一目标的端口。属性通知可能替换后续通道或抛错，不能回滚已发布的文件。
    private static void PublishAgentPorts(AppConfig config, (RdpChannel Live, RdpChannel Saved)[] pending,
        string correlation)
    {
        foreach (var (live, saved) in pending)
        {
            try
            {
                var rdp = config.Rdp;
                if (live.AgentPort != 0 || live.Id != saved.Id || live.Host != saved.Host ||
                    live.User != saved.User || live.BridgePath != saved.BridgePath) continue;
                if (!rdp.Channels.Contains(live) ||
                    rdp.Channels.Count(c => string.Equals(c?.Id, live.Id, StringComparison.OrdinalIgnoreCase)) != 1 ||
                    saved.AgentPort == rdp.TargetAgentPort || rdp.Channels.Any(c => c?.AgentPort == saved.AgentPort))
                    continue;
                live.AgentPort = saved.AgentPort;
            }
            catch (Exception error) { FailureLog.Write("config.publish-agent-port", error, correlation); }
        }
    }
}
