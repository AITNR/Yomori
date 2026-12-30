using System.Collections.Generic;
using System.Linq;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record HistoricalQueue(AppConfig Settings, List<TaskConfig> Tasks, bool AutoStartTasks)
{
    internal RdpConfig Rdp => Settings.Rdp;
    internal bool LocalExecutionEnabled => Settings.LocalExecutionEnabled;
    internal static HistoricalQueue Create(AppConfig settings, IEnumerable<TaskConfig> rows, bool autoStart)
    {
        settings.Sanitize();
        var tasks = rows.Select((task, index) => (task, index)).OrderBy(pair => pair.task.Order)
            .ThenBy(pair => pair.index).Select(pair => pair.task).ToList();
        for (var i = 0; i < tasks.Count; i++) { tasks[i].Sanitize(i + 1); tasks[i].Order = i + 1; }
        if (!settings.Rdp.HasExplicitChannels) MigrateLegacyChannel(settings.Rdp, tasks);
        settings.Rdp.MarkChannelsInitialized();
        TaskScopePlanner.EnsureFinishForAllScopes(tasks, settings.Rdp.Channels);
        MigrateSessionFinishToTasks(settings.Rdp, tasks);
        return new(settings, tasks, autoStart);
    }

    /// <summary>
    /// 旧配置迁移：把通道级的 <c>session_finish</c> 搬进任务级收尾任务。
    ///
    /// <para>为什么必须做：不迁的话，用户原本配着"跑完注销用户"的通道，升级后会静默变成
    /// "无操作" —— 表现是目标会话不再释放，而且没有任何提示。这种回归最难查，因为
    /// 界面上一切正常。</para>
    ///
    /// <para>幂等靠两条：只写"动作仍是 keep"的收尾任务（用户显式选过就不覆盖），
    /// 写完把垫片归位成 keep。</para>
    /// </summary>
    private static void MigrateSessionFinishToTasks(RdpConfig Rdp, List<TaskConfig> Tasks)
    {
        foreach (var channel in Rdp.Channels)
        {
            if (channel is null)
            {
                continue;
            }

            var legacy = SessionFinishModes.Normalize(channel.SessionFinish);
            if (legacy == SessionFinishModes.Keep)
            {
                continue;
            }

            var finish = TaskScopePlanner.TasksForScope(Tasks, channel.Id)
                .FirstOrDefault(TaskTypeResolver.IsFinish);

            // 空通道（连收尾行都没有）→ 无处安放，丢弃；与"空通道保持空"的约定一致
            if (finish is not null
                && SessionFinishModes.Normalize(finish.PostTaskAction) == SessionFinishModes.Keep)
            {
                finish.PostTaskAction = legacy;
            }

            channel.SessionFinish = SessionFinishModes.Keep;
        }

        // 旧全局节的垫片同样归位：它的值在上面的 MigrateLegacyChannel 里已经搬进通道
        Rdp.SessionFinish = SessionFinishModes.Keep;
    }

    /// <summary>
    /// 旧配置迁移：改造前只有一组全局 target_host / target_user，只能跑一路远程。
    /// 这里把它变成一个「默认通道」，并把没指定通道的任务都指过去 —— 升级后行为不变。
    ///
    /// 幂等：已经有通道（用户自己建过）或从没配过目标账户时，什么都不做。
    /// （早先还要看 RDP 总开关，2026-10-26 总开关已从界面移除且恒为开启 —— 见
    /// <see cref="RdpConfig.Enabled"/>，这条前置条件随之消失。）
    /// </summary>
    private static void MigrateLegacyChannel(RdpConfig Rdp, List<TaskConfig> Tasks)
    {
        if (Rdp.Channels.Count > 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Rdp.TargetUser))
        {
            return;
        }

        var channel = new RdpChannel
        {
            Id = RdpChannel.LegacyDefaultId,
            Name = Rdp.TargetUser,
            Host = Rdp.TargetHost,
            User = Rdp.TargetUser,
            BridgePath = Rdp.BridgePath,
            CredentialSaved = Rdp.CredentialSaved,
            SessionFinish = Rdp.SessionFinish,
            DesktopWidth = Rdp.DesktopWidth,
            DesktopHeight = Rdp.DesktopHeight,
            Enabled = true,
        };

        channel.Sanitize(1);
        Rdp.Channels.Add(channel);

        foreach (var task in Tasks)
        {
            if (string.IsNullOrWhiteSpace(task.ChannelId))
            {
                task.ChannelId = channel.Id;
            }
        }
    }

}
