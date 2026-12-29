using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private sealed record CalendarLaunchContext(DateOnly Day, string SlotId, long Revision,
        string Token, AgentStartGate.Target Target, string ClientMode, CalendarExecutionScope ExecutionScope)
    {
        private string _batchId = string.Empty;
        private string _commandId = string.Empty;
        private string _sessionId = string.Empty;

        internal string BatchId
        {
            get => Volatile.Read(ref _batchId);
            set
            {
                var normalized = (value ?? string.Empty).Trim();
                if (normalized.Length == 0) return;
                Interlocked.CompareExchange(ref _batchId, normalized, string.Empty);
            }
        }

        internal string CommandId => Volatile.Read(ref _commandId);
        internal string SessionId => Volatile.Read(ref _sessionId);
        internal bool MayHaveSent { get; set; }
        internal bool Rejected { get; set; }
        internal bool SendFailed { get; set; }

        internal bool TryBindSession(string sessionId)
        {
            var normalized = (sessionId ?? string.Empty).Trim();
            if (normalized.Length == 0) return false;
            var bound = Interlocked.CompareExchange(ref _sessionId, normalized, string.Empty);
            return string.IsNullOrEmpty(bound) ||
                   string.Equals(bound, normalized, StringComparison.Ordinal);
        }

        internal bool MatchesSession(string sessionId)
        {
            var bound = Volatile.Read(ref _sessionId);
            return bound.Length == 0 ||
                   string.Equals(bound, (sessionId ?? string.Empty).Trim(), StringComparison.Ordinal);
        }

        internal bool TryBindCommand(string commandId)
        {
            var normalized = (commandId ?? string.Empty).Trim();
            if (normalized.Length == 0) return false;
            var bound = Interlocked.CompareExchange(ref _commandId, normalized, string.Empty);
            return string.IsNullOrEmpty(bound) ||
                   string.Equals(bound, normalized, StringComparison.Ordinal);
        }
    }

    private readonly SemaphoreSlim _calendarConnectionGate = new(1, 1);
    private readonly HashSet<string> _independentConnectPending = new(StringComparer.OrdinalIgnoreCase);

    // Only the admitted batch owns this session. Recheck on UI thread after each asynchronous
    // boundary, including inside any deferred FreeRDP teardown continuation.
    private string? CalendarLaunchIssue(RdpChannelSession session, CalendarLaunchContext context, bool requireOnline = false, bool checkPlan = true)
    {
        if (session.StopBeforeCommand || _runAbortRequested || !_runBatch.IsPending(session) ||
            _runBatch.Id != context.BatchId) return "已停止";
        if (!context.MatchesSession(session.InstanceId)) return "会话归属已变化";
        if (context.BatchId.Length > 0 && context.SessionId.Length == 0 &&
            !BindCalendarSession(session, context, context.BatchId))
            return "日历会话归属已变化";
        if (context.BatchId.Length > 0 && context.SessionId.Length > 0 &&
            !CalendarSessionOwnedBy(session, context, context.BatchId))
            return "日历会话归属已变化";
        if (session.HasCommand &&
            (context.CommandId.Length == 0 ||
             !string.Equals(session.CommandId, context.CommandId, StringComparison.Ordinal)))
            return "指令归属已变化";
        if (DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local) != context.Day)
            return "日期已变化";
        var channel = Config.Rdp.Channels.FirstOrDefault(c => string.Equals(c.Id, session.ChannelId,
            StringComparison.OrdinalIgnoreCase));
        if (channel is null || !RdpSettings.Enabled || !channel.Enabled || !channel.IsConfigured ||
            !channel.CredentialSaved || GetAgentTarget(channel) != context.Target ||
            RdpSettings.ClientMode != context.ClientMode)
            return "通道目标或连接方式已变化";
        if (_sessions.Any(other => !ReferenceEquals(other, session) && !other.CompletionReported &&
            other.Channel is { } active && CalendarSameTarget(active, channel, CalendarChannelTargetKey(channel))))
            return "目标会话已被其他任务占用";
        if (_agentSessions.IsBusyForDailyPlan(channel)) return "代理已有任务在执行";
        if (requireOnline && !_agentSessions.IsOnline(channel)) return "代理已经离线";
        if (!checkPlan) return null;
        try
        {
            var doc = CalendarPlans.Read();
            if (!CalendarCoordinator.CanContinueClaim(doc, context.Revision, context.Token,
                    context.Day, context.SlotId, session.ChannelId, context.BatchId))
                return "日历计划或派发占用已变化";
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.connect-plan-recheck", error, context.Token);
            return "日历计划无法重新读取";
        }
        return null;
    }

    private void NoteCalendarNotSent(CalendarLaunchContext context, RdpChannelSession session, string commandId)
    {
        if (context.BatchId.Length == 0 || _runBatch.Id != context.BatchId)
        {
            FailureLog.Write("calendar.connect-stale-batch", correlation: commandId,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return;
        }
        if (!context.TryBindSession(session.InstanceId))
        {
            FailureLog.Write("calendar.connect-stale-session", correlation: commandId,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return;
        }
        if (!BindCalendarSession(session, context, context.BatchId))
        {
            FailureLog.Write("calendar.connect-stale-session", correlation: commandId,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return;
        }
        if (!context.TryBindCommand(commandId) ||
            (session.HasCommand && !string.Equals(session.CommandId, commandId, StringComparison.Ordinal)))
        {
            FailureLog.Write("calendar.connect-stale-command", correlation: commandId,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return;
        }
        try
        {
            if (!CalendarPlans.NoteBatch(context.Token, context.BatchId, CalendarRunDispatchFailed,
                    preserveDispatchFailure: true))
            {
                FailureLog.Write("calendar.connect-stale-batch", correlation: commandId,
                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                return;
            }
        }
        catch (Exception error) { FailureLog.Write("calendar.connect-record-failure", error, context.Token); }
        var message = context.Rejected ? "代理拒收本轮指令" : context.SendFailed ? "指令下发失败，送达状态不明，不自动重发" : "本轮未发送指令";
        var mode = context.ExecutionScope switch
        {
            CalendarExecutionScope.Weekly => "每周循环",
            CalendarExecutionScope.Daily => "每日循环",
            _ => "指定日期",
        };
        AppendLog($"[今日安排][{mode}][通道：{session.DisplayName}] {message}（{commandId}）。");
    }

    // A queue is for connection initiation only. Online channels do not wait on it, and
    // the 45-second online wait is outside the gate. Do not repair or log off accounts.
    private async Task<string?> BeginCalendarConnectionAsync(RdpChannelSession session, CalendarLaunchContext context,
        string commandId)
    {
        if (context.BatchId.Length == 0 || _runBatch.Id != context.BatchId)
            return "批次归属已变化，未继续连接";
        if (!context.TryBindSession(session.InstanceId)) return "会话已变化，未继续连接";
        if (!context.TryBindCommand(commandId)) return "指令归属已变化，未继续连接";
        if (!BindCalendarSession(session, context, context.BatchId))
            return "日历会话绑定失败，未继续连接";
        var channel = session.Channel!;
        var tag = session.DisplayName;
        session.SetStatusText("正在连接通道…");
        MirrorSessionIfActive(session);
        AppendLog($"[通道：{tag}] 正在准备自动连接，指令 {commandId} 尚未发送。");
        return await CalendarChannelPreparation.WithConnectionGateAsync(_calendarConnectionGate,
            TimeSpan.FromSeconds(AgentOnlineTimeoutSeconds),
            checkPlan => CalendarLaunchIssue(session, context, checkPlan: checkPlan),
            () => _agentSessions.IsOnline(channel),
            () => Task.Run(() => RdpSingleSessionPolicy.Read(commandId).Proven),
            async (proven, elapsed, deadline) =>
            {
                // Existing manually initiated sessions are reused. No policy write, repair dialog,
                // UAC automation, or automatic logoff is done on this path.
                const string policyIssue = "连接需要处理同一账户单会话策略，请手动连接确认";

                if (UsesMstscaxMode)
                {
                    if (_channelMstscax.TryGetValue(channel.Id, out var surface) &&
                        surface.State is MstscaxSurfaceState.Connecting or MstscaxSurfaceState.Connected)
                    {
                        if (!_mstscaxTargets.TryGetValue(channel.Id, out var target) ||
                            !ReferenceEquals(target.Connection, surface) ||
                            !string.Equals(target.Host, RdpTargets.Normalize(channel.Host), StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(target.User, channel.User, StringComparison.OrdinalIgnoreCase))
                            return "现有远程画面绑定的目标不同";
                        AppendLog($"[通道：{tag}] 复用现有 mstscax 连接。");
                        return null;
                    }
                    if (!proven) return policyIssue;
                    return StartMstscaxChannel(channel.Id, App.MainWindow?.NativeHandle ?? IntPtr.Zero,
                        _mstscaxConnectWidth, _mstscaxConnectHeight, out var error) ? null : "mstscax 连接失败：" + error;
                }
                if (IsEmbeddedMode)
                {
                    if (_embeds.TryGetValue(channel.Id, out var conn) && conn.Client is { } client &&
                        client.State is RdpClientState.Connecting or RdpClientState.Connected)
                    {
                        if (!string.Equals(conn.LastHost, RdpTargets.Normalize(channel.Host), StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(conn.User, channel.User, StringComparison.OrdinalIgnoreCase))
                            return "现有内嵌连接的目标不同";
                        AppendLog($"[通道：{tag}] 复用现有内嵌连接。");
                        return null;
                    }
                    if (!proven) return policyIssue;
                    return TryStartEmbeddedConnect(channel.Id, channel.Host, channel.User, channel.DesktopWidth,
                        channel.DesktopHeight, out var error,
                        () => CalendarLaunchIssue(session, context) is null) ? null : "内嵌连接失败：" + error;
                }

                var key = CalendarChannelTargetKey(channel);
                // A manual independent-window connection may be in its background account check.
                // It owns that attempt; do not initiate a second one while it completes.
                if (_independentConnectPending.Contains(key))
                {
                    AppendLog($"[通道：{tag}] 等待已发起的连接。");
                    return null;
                }
                while (IsRdpBusy)
                {
                    if (CalendarLaunchIssue(session, context, checkPlan: false) is { } waitIssue) return waitIssue;
                    if (elapsed.Elapsed >= deadline) return "等待其他连接操作超时";
                    await Task.Delay(250);
                }
                if (CalendarLaunchIssue(session, context) is { } beforeProbe) return beforeProbe;
                if (_agentSessions.IsOnline(channel)) return null;

                bool existing = false;
                if (RdpTargets.IsLocal(channel.Host))
                    existing = await Task.Run(() => RdpSessionService.TryGetReusableSession(channel.User, out var found) && found is not null)
                        .WaitAsync(TimeSpan.FromSeconds(20));
                if (CalendarLaunchIssue(session, context) is { } afterProbe) return afterProbe;
                if (_agentSessions.IsOnline(channel)) return null;
                if (existing || _independentConnectPending.Contains(key) || HasLiveCalendarMstsc(channel))
                {
                    AppendLog($"[通道：{tag}] 复用已登录会话或正在连接的远程桌面。");
                    return null;
                }
                if (!proven) return policyIssue;
                if (elapsed.Elapsed >= deadline || IsRdpBusy) return "等待连接入口超时";
                NotifyUuFixRelevantAction("今日安排自动连接");
                IsRdpBusy = true;
                try
                {
                    return StartChannelMstsc(channel, RdpTargets.Normalize(channel.Host), out var error)
                        ? null : "远程桌面连接失败：" + error;
                }
                finally { IsRdpBusy = false; }
            },
            error => FailureLog.Write("calendar.connect-initiation", error, commandId));
    }

    private bool HasLiveCalendarMstsc(RdpChannel channel)
    {
        if (!_channelMstsc.TryGetValue(channel.Id, out var entry) ||
            !string.Equals(entry.Host, RdpTargets.Normalize(channel.Host), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(entry.User, channel.User, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var process = Process.GetProcessById(entry.Client.Pid);
            return MstscClientIdentity.TryCapture(process, channel.Id) == entry.Client;
        }
        catch (ArgumentException error)
        {
            FailureLog.Write("calendar.connect-existing-mstsc-exited", error, channel.Id, level: FailureLog.Level.Warning, localOnly: true);
            return false;
        }
        catch (Exception error)
        {
            FailureLog.Write("calendar.connect-existing-mstsc", error, channel.Id);
            // Unknown identity is not authority to launch a duplicate.
            return true;
        }
    }
}
