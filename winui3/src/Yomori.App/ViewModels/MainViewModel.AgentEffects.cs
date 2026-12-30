using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Runs;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel : IAgentPreflightEffects
{
    private readonly AgentPreflight _agentPreflight;
    Task IAgentPreflightEffects.OnOwner(Action action) => RunOnUiThreadAsync(action);

    AgentSelection? IAgentPreflightEffects.Capture(RdpChannel channel, bool snapshot)
    {
        var target = GetAgentTarget(channel);
        if (channel.Id == SettingsChannelId)
        {
            if (target != GetAgentTarget(ChannelFromSettings())) return null;
            var configured = target.AllowLegacyTask ? null : Config.Rdp.Channels.FirstOrDefault(c => c.Id == target.TaskChannelId);
            return new AgentSelection(configured, target);
        }
        var live = Config.Rdp.Channels.FirstOrDefault(c => string.Equals(c.Id, channel.Id, StringComparison.OrdinalIgnoreCase));
        if (live is null || !live.Enabled || !live.IsConfigured || (!snapshot && !ReferenceEquals(live, channel)) ||
            GetAgentTarget(live) != target) return null;
        return new AgentSelection(live, target);
    }

    Task<AgentStartGate.Check> IAgentPreflightEffects.Probe(AgentStartGate.Target target) =>
        Task.Run(() => AgentStartGate.CheckTarget(target));

    async Task<AgentChoice> IAgentPreflightEffects.Confirm(AgentStartGate.Check[] gaps, string previous)
    {
        var localGaps = gaps.Any(check => check.IsLocal);
        var body = string.Join("\n", gaps.Select(check =>
            $"{check.Channel.Name}（{check.Channel.Host} / {check.Channel.User}）\n"
            + string.Join("；", new[] { check.DeploymentIssue, check.AutoStartIssue }.Where(issue => issue is not null))));
        if (gaps.Any(check => !check.IsLocal))
            body += "\n\n请在目标机部署会话代理并开启登录自启，同时确认主控有权读取目标机的计划任务和代理文件，再点「重新检查」。";
        if (previous.Length > 0) body += "\n\n上次修复结果\n" + previous;
        var answer = await DialogHelper.ShowMessageAsync("通道代理未就绪", body, "取消",
            primaryText: localGaps ? "修复" : "重新检查", secondaryText: localGaps ? "重新检查" : null);
        if (answer == ContentDialogResult.None) return AgentChoice.Cancel;
        return answer == ContentDialogResult.Primary && localGaps ? AgentChoice.Repair : AgentChoice.Recheck;
    }

    async Task<string> IAgentPreflightEffects.Repair(AgentStartGate.Check[] local)
    {
        var message = await Task.Run(() => AgentStartGate.RepairLocal(local));
        await RunOnUiThreadAsync(() => AppendLog($"[会话代理] {Flatten(message)}"));
        return message;
    }
}
