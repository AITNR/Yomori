using System.IO;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel : ICalendarEffects
{
    internal CalendarStore CalendarPlans { get; } = new(Path.Combine(AppPaths.BaseDir, "daily_orchestration.v2.json"));
    private readonly CalendarDispatch _calendar;
    bool ICalendarEffects.ConfigurationTransitionPending => _channelChangeBlocked || _savingChannelRemoval ||
        _configManager.StartupQueueUpgrade?.Complete == false;
    private const string CalendarRunDispatchFailed = CalendarDispatch.CalendarRunDispatchFailed;
    bool ICalendarEffects.OnOwnerThread => _dispatcher.HasThreadAccess;
    bool ICalendarEffects.TransferBusy => ScriptTransferGate.BlocksStart;
    bool ICalendarEffects.LocalEnabled => Config.LocalExecutionEnabled;
    RdpConfig ICalendarEffects.Rdp => Config.Rdp;
    DateTimeOffset ICalendarEffects.Now => DateTimeOffset.Now;
    Task ICalendarEffects.OnOwner(Action action, string? correlation, string operation) => RunOnUiThreadAsync(action, correlation, operation);
    void ICalendarEffects.Post(Action action, string? correlation, string operation) => Post(action, correlation, operation);
    bool ICalendarEffects.IsOnline(RdpChannel channel) => _agentSessions.IsOnline(channel);
    bool ICalendarEffects.IsBusyForDailyPlan(RdpChannel channel) => _agentSessions.IsBusyForDailyPlan(channel);
    AgentStartGate.Target ICalendarEffects.Target(RdpChannel channel) => GetAgentTarget(channel);
    Task<AgentStartGate.Check> ICalendarEffects.CheckAgent(AgentStartGate.Target target) => CheckChannelAgentAsync(target);
    Task<CalendarChannelPreparation.RdpObservation> ICalendarEffects.CheckRdp(RdpChannel channel) => Task.Run(() =>
    {
        var readiness = ChannelReadinessProbe.CheckReadiness(channel.Host, channel.User, channel.CredentialSaved, channel.BridgePath);
        return new CalendarChannelPreparation.RdpObservation(readiness.CredentialSaved,
            readiness.IsLocal, readiness.UserExists, readiness.RemoteDesktopEnabled);
    });
    void ICalendarEffects.StartScheduledBatch(ExecutionPlan plan, ChannelLaunchPolicy policy,
        IReadOnlyDictionary<string, CalendarLaunchContext> contexts) => StartScheduledBatch(plan, policy, contexts);
    void ICalendarEffects.AddDailyScopes(ExecutionPlan plan, ChannelLaunchPolicy policy,
        IReadOnlyDictionary<string, CalendarLaunchContext> contexts) => AddDailyScopes(plan, policy, contexts);

    private static string CalendarChannelTargetKey(RdpChannel channel) => CalendarDispatch.CalendarChannelTargetKey(channel);
    private static bool CalendarSameTarget(RdpChannel active, RdpChannel channel, string key) => CalendarDispatch.CalendarSameTarget(active, channel, key);
    private bool BindCalendarSession(RdpChannelSession session, CalendarLaunchContext context, string batchId) =>
        _calendar.BindCalendarSession(session, context, batchId);
    private bool CalendarSessionOwnedBy(RdpChannelSession session, CalendarLaunchContext context, string batchId) =>
        _calendar.CalendarSessionOwnedBy(session, context, batchId);
    private bool ConvergeCalendarDispatchFailure(RdpChannelSession session, CalendarLaunchContext context, string batchId) =>
        _calendar.ConvergeCalendarDispatchFailure(session, context, batchId);
    private bool HasCalendarConvergenceRetry(CalendarLaunchContext context) => _calendar.HasCalendarConvergenceRetry(context);
    private void QueueCalendarDispatchConvergenceRetry(RdpChannelSession session, CalendarLaunchContext context, string batchId, string status) =>
        _calendar.QueueCalendarDispatchConvergenceRetry(session, context, batchId, status);
    private void CancelCalendarDispatchConvergence(string operation, string? batchId = null, bool releaseAll = false) =>
        _calendar.CancelCalendarDispatchConvergence(operation, batchId, releaseAll);
    private void ReleaseCalendarDispatchSession(RdpChannelSession session) => _calendar.ReleaseCalendarDispatchSession(session);
}
