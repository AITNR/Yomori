using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal sealed record QueueTarget(string task_id, string channel_id, string binding_digest);
    internal sealed record QueueRequest(string controller_id, string operation_id, string contract, string revision,
        string finish_digest, QueueTarget[] tasks,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? scope_channel = null);
    private sealed record QueueRow(string task_id, string channel_id, string task_ref, string binding_digest);
    private sealed record ManagedQueuePin(string Revision, string Arguments, string EntryPath);
    private sealed record QueuePlan(string Revision, string Finish, QueueRow[] Rows, ExecutionPlan? Frozen,
        AgentSessionGateway? Gateway, string? Generation, string? Blocker,
        IReadOnlyDictionary<string, ManagedQueuePin> ManagedPins, List<object> Issues, object[] Details, string[] Skipped);
    private sealed record BoundQueue(QueueOperation Operation, AgentSessionGateway Gateway, string ChannelId, string Generation,
        IReadOnlyDictionary<string, ManagedQueuePin> ManagedPins)
    {
        internal string? CommandId { get; set; }
        internal QueueTaskReceipt[] Progress { get; set; } = [];
        internal bool ProgressDirty { get; set; }
    }

    private readonly string _conditionalOwner = Guid.NewGuid().ToString("N");
    private ConditionalQueueJournal? _conditionalJournal;
    private IReadOnlyDictionary<string, BoundQueue>? _boundQueues;
    private BoundQueue? BoundQueueFor(RdpChannelSession session) => _boundQueues?.GetValueOrDefault(session.ChannelId);
    private ConditionalQueueJournal QueueJournal => _conditionalJournal ??= new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori",
        "ConditionalQueue", ConditionalQueueJournal.Digest(AppPaths.ConfigPath.ToUpperInvariant()), "receipts.json"));

    private bool BlocksManualQueueStart()
    {
        try { return _resolvingQueue || _boundQueues is not null || QueueJournal.IsPending(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mcp.conditional-queue.pending-check", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return true;
        }
    }

    private QueuePlan BuildConditionalPlan(string? scopeChannel = null, string[]? selected = null)
    {
        var all = Tasks.ToArray();
        var channels = Config.Rdp.Channels.ToArray();
        var validScope = ConditionalQueueScope.IsValid(scopeChannel, channels.Select(c => c.Id));
        var positions = all.Select((t, index) => (t, index))
            .Where(x => validScope && ConditionalQueueScope.Includes(scopeChannel, x.t.ChannelId)).ToArray();
        var selection = selected?.ToHashSet(StringComparer.Ordinal);
        var skipped = positions.Where(x => x.t.IsScriptTask && x.t.McpTaskId is { } id && selection is not null && !selection.Contains(id))
            .Select(x => x.t.McpTaskId!).ToArray();
        if (selection is not null)
            positions = positions.Where(x => !x.t.IsScriptTask || x.t.McpTaskId is { } id && selection.Contains(id)).ToArray();
        var scopedTasks = positions.Select(x => x.t).ToArray();
        if (scopeChannel is not null)
            channels = channels.Where(c => validScope && ConditionalQueueScope.Includes(scopeChannel, c.Id)).ToArray();
        var scopedRows = positions.Where(x => x.t.Enabled && x.t.IsScriptTask);
        if (scopeChannel is not null) scopedRows = scopedRows.OrderBy(x => x.t.Order).ThenBy(x => x.index);
        var managedPins = new Dictionary<string, ManagedQueuePin>(StringComparer.Ordinal);
        var invalidManagedBinding = false;
        var rows = scopedRows
            .Select(x =>
            {
                var binding = x.t.Clone();
                binding.Enabled = true;
                binding.Order = 1;
                binding.Name = "";
                var digest = ConditionalQueueJournal.Digest(binding);
                if (!TryPinManagedQueueTask(x.t, out var pin)) invalidManagedBinding = true;
                else if (pin is not null)
                {
                    if (!managedPins.TryAdd(x.t.McpTaskId!, pin) || all.Count(task =>
                        string.Equals(task.McpTaskId, x.t.McpTaskId, StringComparison.OrdinalIgnoreCase)) != 1)
                        invalidManagedBinding = true;
                    digest = ConditionalQueueJournal.Digest(new { binding = digest, managed_settings = pin.Revision });
                }
                return new QueueRow(x.t.McpTaskId ?? "", x.t.ChannelId, ScriptSetup.LegacyTaskRef(x.index, x.t), digest);
            }).ToArray();
        var finish = scopedTasks.Where(t => t.IsFinishTask && t.Enabled)
            .Select(t => new { channel_id = t.ChannelId, action = t.PostTaskAction, t.Order }).ToArray();
        var finishDigest = ConditionalQueueJournal.Digest(finish);
        var flags = new { RdpSettings.Enabled, Config.LocalExecutionEnabled, Config.ShutdownAfterDone,
            Config.AutoExitAfterDone, RdpSettings.AutoReturnToControllerSession, RdpSettings.UuSessionFixEnabled,
            Config.EnableTimeoutScreenshot, Config.EnableLogErrorScreenshot };
        var configDigest = ConditionalQueueJournal.Digest(new { rows, finishDigest, flags, selected = selection is not null, policy = "keep-v2",
            order = scopedTasks.Select(t => new { t.Order, t.Enabled, t.McpTaskId, t.TaskKind }),
            channelDigests = channels.Select(c => ConditionalQueueJournal.Digest(c.Clone())) });
        string? blocker = null;
        var issues = new List<object>();
        void Reject(string legacy, string code, string message, string field, object? current, bool retry = false,
            string? channel = null, string? task = null, string? action = null)
        {
            blocker ??= legacy;
            issues.Add(new { code, category = retry ? "temporary" : "configuration", field, current, message,
                scope = task is not null ? "task" : channel is not null ? "channel" : "controller",
                channel_id = channel, task_id = task, retryable = retry, retry_after_ms = retry ? 1000 : (int?)null,
                user_action_required = !retry, suggested_action = action ?? (retry ? "等待操作结束后重新预检" : "核对配置后重新预检"),
                next_tool = "yomori_conditional_queue", dispatch_stage = "not_dispatched" });
        }
        if (!validScope) Reject("invalid_scope_channel", "invalid_scope_channel", "通道不存在或不唯一", "scope_channel", scopeChannel);
        if (selected is not null && (scopeChannel is null || !ConditionalQueueScope.ValidSelection(selected)
            || !selection!.SetEquals(rows.Select(r => r.task_id))))
            Reject("invalid_selection", "invalid_selection", "只能选择当前通道已启用且唯一的脚本任务", "task_ids", selected.Length, channel: scopeChannel);
        if (rows.Length is < 1 or > 128)
            Reject("task_ids_unavailable", rows.Length == 0 ? "no_enabled_scripts" : "task_limit", "需要 1 至 128 个已启用脚本", "tasks", rows.Length, channel: scopeChannel);
        foreach (var row in rows.Where(r => !ConditionalQueueJournal.Token(r.task_id) || all.Count(t => t.IsScriptTask &&
            string.Equals(t.McpTaskId, r.task_id, StringComparison.OrdinalIgnoreCase)) != 1))
            Reject("task_ids_unavailable", "task_identity_invalid", "脚本任务 ID 缺失或重复", "task_id", null,
                channel: row.channel_id, task: row.task_id, action: "使用 prepare 准备任务标识，授权冲突需手动核对");
        if (IsRunning || IsRdpBusy || _pendingScriptStarts > 0 || ScriptTransferGate.BlocksStart)
            Reject("queue_busy", "queue_busy", "队列、连接、启动或脚本传输尚未完成", "busy", true, true);
        if (!RdpSettings.Enabled) Reject("unsupported_side_effect", "rdp_disabled", "远程桌面通道未开启", "rdp.enabled", false);
        // Conditional dispatch never schedules a fix or returns the console. An independent connection may still own a fix.
        if (_uuFixScheduler.IsRunning || _uuFixScheduler.IsWaiting)
            Reject("unsupported_side_effect", _uuFixScheduler.IsRunning ? "uu_fix_running" : "uu_fix_pending",
                "连接触发的 UU 会话修正尚未结束", "rdp.uu_session_fix_enabled", RdpSettings.UuSessionFixEnabled, true);
        foreach (var item in finish.Where(t => t.action != SessionFinishModes.Keep))
            Reject("unsupported_side_effect", "finish_not_keep", "条件队列只支持保持会话", "post_task_action", item.action, channel: item.channel_id);
        foreach (var t in scopedTasks.Where(t => t.Enabled && !SupportsQueueTask(t)))
            Reject("unsupported_side_effect", "unsupported_task_kind", "队列包含不支持的任务类型", "task_kind", t.TaskKind, channel: t.ChannelId, task: t.McpTaskId);
        if (invalidManagedBinding || (managedPins.Count > 0 && ReadManagedScriptSettingsBaseline() is null))
            Reject("managed_script_binding_invalid", "managed_script_binding_invalid", "脚本授权或配置版本不匹配", "managed_settings", null, channel: scopeChannel);
        var plan = RdpChannelPlanner.Plan(scopedTasks.Select(t =>
        {
            var frozen = t.Clone();
            if (frozen.Enabled && frozen.IsScriptTask && frozen.McpTaskId is { } id && managedPins.TryGetValue(id, out var pin))
            {
                frozen.UseArgs = true;
                frozen.Args = pin.Arguments;
            }
            return frozen;
        }), channels.Select(c => c.Clone()).ToArray(), RdpSettings.Enabled, localEnabled: Config.LocalExecutionEnabled);
        // First integration deliberately proves one already-online local channel before multi-channel rollout.
        if (rows.Length > 0 && (rows.Select(x => x.channel_id).Distinct(StringComparer.Ordinal).Count() != 1
            || plan.LocalTasks.Count != 0 || plan.Skipped.Count != 0 || plan.ToLaunch.Count != 1
            || plan.ToLaunch[0].Tasks.Count(t => t.IsScriptTask) != rows.Length
            || !plan.ToLaunch[0].Tasks.Where(t => t.IsScriptTask).Select(t => t.McpTaskId)
                .SequenceEqual(rows.Select(r => r.task_id))))
            Reject("unsupported_queue_scope", "unsupported_queue_scope", "任务调度结果与单通道清单不一致", "scope_channel", scopeChannel);
        AgentSessionGateway? gateway = null;
        string? generation = null;
        if (plan.ToLaunch.Count == 1 && rows.Length > 0)
        {
            var channel = plan.ToLaunch[0].Channel;
            gateway = _agentSessions.FindExisting(channel);
            generation = gateway?.Server.CurrentGeneration;
            if (!RdpTargets.IsLocal(channel.Host) || channel.Id != rows[0].channel_id || !channel.CredentialSaved)
                Reject("channel_agent_not_ready", "channel_identity_invalid", "需要已保存凭据的本机副会话", "channel_id", channel.Id, channel: channel.Id);
            if (gateway is not { IsOnline: true } || generation is null)
                Reject("channel_agent_not_ready", "agent_offline", "代理未在线，请先检查连接", "agent_online", false, channel: channel.Id);
            else if (!SupportsApprovedTasks(gateway, plan.ToLaunch[0].Tasks))
                Reject("channel_agent_not_ready", "agent_capability_missing", "代理不支持所需任务能力，请更新代理", "agent_version", gateway.Server.AgentVersion, channel: channel.Id);
        }
        var revision = scopeChannel is null
            ? ConditionalQueueJournal.Digest(new { configDigest, generation })
            : ConditionalQueueJournal.Digest(new { configDigest, generation, scope_channel = scopeChannel });
        var details = scopedRows.Select(x =>
        {
            var t = x.t;
            var project = LaunchPresetStore.Library.Projects.FirstOrDefault(p => p.Id == t.ScriptProjectId);
            var pin = managedPins.GetValueOrDefault(t.McpTaskId ?? "");
            return (object)new { task_id = t.McpTaskId, channel_id = t.ChannelId, name = t.Name, game = project?.Game,
                project_hint = ScriptSetup.ProjectHint(LaunchPresetStore.Library, t),
                script = project?.Name, project_id = t.ScriptProjectId, preset_id = t.LaunchPresetId, enabled = t.Enabled,
                order = t.Order, timeout_minutes = t.TimeoutMinutes, managed = pin is not null, settings_revision = pin?.Revision };
        }).ToArray();
        return new(revision, finishDigest, rows, blocker is null ? plan : null, gateway, generation, blocker, managedPins, issues, details, skipped);
    }

    private bool TryPinManagedQueueTask(TaskConfig task, out ManagedQueuePin? pin)
    {
        pin = null;
        if (string.IsNullOrEmpty(task.McpTaskId)) return true;
        var enrolled = Config.ManagedScriptProfiles?.Where(profile => profile is not null
            && string.Equals(profile.TaskId, task.McpTaskId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (enrolled is null || enrolled.Length == 0) return true;
        if (enrolled.Length != 1) return false;
        var profile = enrolled[0];
        if (ManagedScriptSettings.Conflict(task, profile) is not null) return false;

        try
        {
            if (!ManagedScriptSettings.CheckEntry(profile, task.ScriptPath)) return false;
            var revision = ManagedScriptSettings.Revision(profile);
            var args = ManagedScriptSettings.Arguments(profile);
            pin = new(revision, args, task.ScriptPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            FailureLog.Write("mcp.conditional-queue.managed-entry", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
        }
    }

    private bool RecheckManagedQueuePins(BoundQueue run, RdpCommand command)
    {
        if (run.ManagedPins.Count > 0 && ReadManagedScriptSettingsBaseline() is null) return false;
        var found = 0;
        foreach (var task in command.Tasks.Where(t => t.Enabled && t.IsScriptTask))
        {
            var id = task.McpTaskId;
            if (id is null) continue;
            if (!run.ManagedPins.TryGetValue(id, out var pin))
            {
                if (Config.ManagedScriptProfiles?.Any(profile => profile is not null
                    && string.Equals(profile.TaskId, id, StringComparison.OrdinalIgnoreCase)) is true) return false;
                continue;
            }
            var live = Tasks.Where(t => string.Equals(t.McpTaskId, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (live.Length != 1 || !live[0].Enabled || !TryPinManagedQueueTask(live[0], out var current)
                || current != pin || task.ChannelId != run.ChannelId || task.ScriptPath != pin.EntryPath
                || !task.UseArgs || task.Args != pin.Arguments) return false;
            found++;
        }
        return found == run.ManagedPins.Count;
    }

    private static bool SupportsQueueTask(TaskConfig task)
        => ConditionalQueueScope.SupportsTaskKind(task.IsScriptTask, task.IsFinishTask);

    private bool SupportsApprovedTasks(AgentSessionGateway gateway, IEnumerable<TaskConfig> tasks)
    {
        var server = gateway.Server;
        if (server.Implementation != "rust" || !server.SupportsMcpDesktop || !server.SupportsConditionalTerminal)
            return false;
        var scripts = tasks.Where(t => t.IsScriptTask).ToArray();
        return (!scripts.Any(t => t.UsesScriptExitCleanup) || AgentVersionInfo.IsAtLeast(server.AgentVersion, "3.2.3"))
            && (!scripts.Any(t => t.UsesOkWindowMonitor) || AgentVersionInfo.IsAtLeast(server.AgentVersion, "3.2.7"))
            && (!Config.EnableLogErrorScreenshot || !scripts.Any(t => t.ExternalLogActive)
                || AgentVersionInfo.IsAtLeast(server.AgentVersion, "3.2.5"))
            && (!scripts.Any(t => t.HasEnabledSubtasks) || AgentVersionInfo.IsAtLeast(server.AgentVersion, "3.0.4"));
    }

    internal object ConditionalIdentity() => new { controller_id = QueueJournal.Controller() };

    internal object ConditionalSnapshot(bool prepare = false, string? scopeChannel = null, string[]? selected = null)
    {
        if (prepare && CanEditMcpConfiguration && !ScriptTransferGate.Busy && ConditionalQueueScope.IsValid(scopeChannel, Config.Rdp.Channels.Select(c => c.Id))
            && !ScriptTaskIdentity.Migrate(Tasks, Config.ManagedScriptProfiles?.Select(p => p?.TaskId) ?? [], scopeChannel,
                () => SaveConfigNow(false, syncStartup: false)))
            throw new IOException("Task identity migration could not be persisted.");
        var snapshot = BuildConditionalPlan(scopeChannel, selected);
        var blocked = BlocksManualQueueStart();
        return new { contract = ConditionalQueueJournal.Contract, controller_id = QueueJournal.Controller(),
            revision = snapshot.Revision, finish_digest = snapshot.Finish, tasks = snapshot.Rows,
            executable = snapshot.Frozen is not null && !blocked,
            blocker = snapshot.Blocker ?? (blocked ? "unresolved_operation" : null),
            blockers = QueueIssues(snapshot, blocked, false), task_details = snapshot.Details, skipped_task_ids = snapshot.Skipped,
            selection_mode = selected is null ? "all_enabled" : "selected_tasks_v1",
            effective_policy = new { shutdown = false, auto_exit = false, return_to_controller = false, schedule_uu_fix = false },
            finish_policy = "keep", max_channels = 1, scope_channel = scopeChannel };
    }

    private static object[] QueueIssues(QueuePlan plan, bool blocked, bool sameSession)
    {
        var result = plan.Issues.ToList();
        if (blocked || sameSession) result.Add(new { code = blocked ? "unresolved_operation" : "group_session_not_distinct",
            message = blocked ? "请先核对已有操作的回执" : "请使用不同副会话", retryable = false, user_action_required = true,
            suggested_action = blocked ? "recovery_list" : "group_snapshot", next_tool = "yomori_conditional_queue" });
        return result.ToArray();
    }

    internal object? ConditionalStart(QueueRequest request, bool selected = false)
    {
        if (_resolvingQueue || !ValidQueueRequest(request)) return null;
        var snap = BuildConditionalPlan(request.scope_channel, selected ? request.tasks.Select(t => t.task_id).ToArray() : null);
        var eligible = _boundQueues is null && MatchesPlan(request, snap);
        var (op, run) = QueueJournal.Reserve(request.controller_id, request.operation_id,
            ConditionalQueueJournal.Digest(request), _conditionalOwner, eligible, FreezeRecovery(snap));
        if (!run || op is null) return op?.Public(_conditionalOwner);
        var plan = snap.Frozen!;
        var id = plan.ToLaunch[0].Channel.Id;
        _boundQueues = new Dictionary<string, BoundQueue>(StringComparer.Ordinal)
            { [id] = new(op, snap.Gateway!, id, snap.Generation!, snap.ManagedPins) };
        // The same UI callback owns compare, durable reservation and frozen dispatch.
        // No interactive repair, reconnect, or preflight dialogs in this restricted entry point.
        StartCore(plan);
        return QueueJournal.Read(op.Controller, op.OperationId)?.Public(_conditionalOwner);
    }

    private static bool ValidQueueRequest(QueueRequest request) => ConditionalQueueJournal.Token(request.operation_id)
        && ConditionalQueueJournal.Token(request.controller_id) && request.contract == ConditionalQueueJournal.Contract
        && request.tasks is { Length: >= 1 and <= 128 } && !request.tasks.Any(t => t is null)
        && request.revision is { Length: 64 } && request.finish_digest is { Length: 64 };

    private static bool MatchesPlan(QueueRequest request, QueuePlan snap) => snap.Frozen is not null
        && request.revision == snap.Revision && request.finish_digest == snap.Finish
        && request.tasks.SequenceEqual(snap.Rows.Select(r => new QueueTarget(r.task_id, r.channel_id, r.binding_digest)));

    private static bool DistinctLiveSessions(QueuePlan[] plans)
        => ConditionalQueueScope.DistinctLiveSessions(plans.Select(p => p.Gateway?.Server.CurrentWindowsSession(p.Generation)).ToArray());

    internal object? ConditionalGroupSnapshot(string?[] ids)
    {
        if (!ConditionalQueueScope.ValidGroup(ids)) return null;
        var controller = QueueJournal.Controller();
        var blocked = BlocksManualQueueStart();
        var plans = ids.Select(id => BuildConditionalPlan(id)).ToArray();
        var groupBlocked = plans.All(p => p.Frozen is not null) && !DistinctLiveSessions(plans);
        var rows = ids.Select((id, i) =>
        {
            var snap = plans[i];
            return new { scope_channel = id, revision = snap.Revision, finish_digest = snap.Finish, tasks = snap.Rows,
                blockers = QueueIssues(snap, blocked, groupBlocked), task_details = snap.Details,
                executable = snap.Frozen is not null && !blocked && !groupBlocked,
                blocker = snap.Blocker ?? (blocked ? "unresolved_operation" : groupBlocked ? "group_session_not_distinct" : null) };
        }).ToArray();
        return new { controller_id = controller, contract = ConditionalQueueJournal.Contract, finish_policy = "keep",
            max_channels = ConditionalQueueJournal.GroupChannels, executable = rows.All(row => row.executable), channels = rows };
    }

    internal object? ConditionalGroupStart(QueueRequest[] requests)
    {
        if (_resolvingQueue || requests.Length != ConditionalQueueJournal.GroupChannels || requests.Any(r => r is null || !ValidQueueRequest(r))
            || !ConditionalQueueScope.ValidGroup(requests.Select(r => r.scope_channel).ToArray())
            || requests.Select(r => r.controller_id).Distinct(StringComparer.Ordinal).Count() != 1
            || requests.Select(r => r.operation_id).Distinct(StringComparer.Ordinal).Count() != requests.Length)
            return null;
        var drafts = requests.Select(r => BuildConditionalPlan(r.scope_channel)).ToArray();
        var groupSignature = ConditionalQueueJournal.Digest(new { group = requests });
        var members = requests.Select((r, i) => new ConditionalQueueJournal.GroupMember(r.operation_id,
            ConditionalQueueJournal.Digest(new { groupSignature, operation = r.operation_id }), FreezeRecovery(drafts[i]))).ToArray();
        var controller = requests[0].controller_id;
        var eligible = _boundQueues is null &&
            requests.Zip(drafts, (r, draft) => MatchesPlan(r, draft)).All(ok => ok) &&
            DistinctLiveSessions(drafts);
        var (records, dispatch) = QueueJournal.ReserveGroup(controller, members, _conditionalOwner, eligible);
        if (records is null) return null;
        if (dispatch)
        {
            var launch = drafts.Select(d => d.Frozen!.ToLaunch[0]).ToArray();
            _boundQueues = drafts.Select((draft, i) => new BoundQueue(records[i], draft.Gateway!,
                launch[i].Channel.Id, draft.Generation!, draft.ManagedPins)).ToDictionary(run => run.ChannelId, StringComparer.Ordinal);
            StartCore(new ExecutionPlan([], launch, []));
        }
        return new { controller_id = controller, max_channels = ConditionalQueueJournal.GroupChannels,
            channels = requests.Select((r, i) => new { scope_channel = r.scope_channel,
                receipt = (QueueJournal.Read(controller, r.operation_id) ?? records[i]).Public(_conditionalOwner) }).ToArray() };
    }

    internal object? ConditionalReceipt(string controller, string operationId, string? expectedRun)
    {
        if (!ConditionalQueueJournal.Token(operationId)) return null;
        var receipt = QueueJournal.Read(controller, operationId);
        if (receipt is { Terminal: false } && _boundQueues?.Values.FirstOrDefault(q => q.Operation.RunId == receipt.RunId
            && q.Operation.OperationId == receipt.OperationId && q.CommandId == receipt.CommandId) is { } active)
            receipt = receipt with { TaskReceipts = active.Progress };
        return receipt is not null && receipt.MatchesRun(expectedRun) ? receipt.Public(_conditionalOwner) : null;
    }

    internal object? ConditionalCancel(string controller, string operationId, string? run)
    {
        var receipt = QueueJournal.Cancel(controller, operationId, run, _conditionalOwner);
        if (receipt is null) return null;
        var active = _boundQueues?.Values.SingleOrDefault(r => r.Operation.OperationId == operationId && r.Operation.Controller == controller);
        if (active is not null)
        {
            if (active.CommandId is { } command && !receipt.Terminal)
            {
                // A run-bound request must never fall through to an unbound stop.
                if (active.Gateway.Server.SendConditionalStop(active.Generation, command))
                    _runStoppedOrError = true;
                else
                    AppendLog("[MCP] 无法向原任务发送停止；未决保护保持。");
                RaisePanelChanged();
            }
            else if (active.CommandId is null && receipt.Terminal &&
                ActiveRunForScope(active.ChannelId) is { CommandId: null } session && ReferenceEquals(session.Gateway, active.Gateway))
            {
                RequestScopeStop(session);
                RaisePanelChanged();
            }
        }
        return QueueJournal.Read(controller, operationId)?.Public(_conditionalOwner);
    }

    private bool BindConditionalCommand(RdpChannelSession session, RdpCommand command, IReadOnlyList<TaskConfig> approvedTasks)
    {
        if (_boundQueues is null) return true;
        if (BoundQueueFor(session) is not { } run) return false;
        if (run.ChannelId != session.ChannelId || !ReferenceEquals(run.Gateway, session.Gateway)
            || !run.Gateway.Server.IsCurrentGeneration(run.Generation)
            || !SupportsApprovedTasks(run.Gateway, approvedTasks) || session.StopBeforeCommand
            || command.ShutdownAfterDone || command.Tasks.Any(t => t.Enabled && t.IsFinishTask && t.PostTaskAction != SessionFinishModes.Keep)
            || command.Tasks.Any(t => t.Enabled && !SupportsQueueTask(t))) return false;
        if (!RecheckManagedQueuePins(run, command))
        {
            FailureLog.Write("mcp.conditional-queue.managed-pin-stale", correlation: command.Id,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
        }
        try
        {
            if (!QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                x => x.CommandId is null ? x with { CommandId = command.Id,
                    TaskReceipts = run.Progress = command.Tasks.Where(t => t.Enabled && t.IsScriptTask).OrderBy(t => t.Order)
                        .Select(t => new QueueTaskReceipt(t.McpTaskId!, ConditionalQueueJournal.Token(t.ScriptProjectId) ? t.ScriptProjectId : null)).ToArray() } : null)) return false;
            run.CommandId = command.Id;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mcp.conditional-queue.bind-command", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return false;
        }
    }

    private void NoteConditionalNoWrite(BoundQueue run, string commandId)
    {
        try
        {
            QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => ConditionalQueueJournal.RecordNoWrite(row, commandId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mcp.conditional-queue.no-write", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            AppendLog("[MCP] 未派发回执无法持久化；保留未决保护。");
        }
    }

    private void NoteConditionalSend(BoundQueue? run, string commandId)
    {
        if (run is null || run.CommandId != commandId) return;
        try
        {
            QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => row.CommandId == commandId ? row with { Sent = true } : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mcp.conditional-queue.send", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            AppendLog("[MCP] 已尝试下发；无法落盘发送确认，未决操作不会重发。");
        }
    }

    private bool ObserveConditionalAck(RdpChannelSession session, string commandId)
    {
        if (BoundQueueFor(session) is not { } run || run.CommandId != commandId
            || !ReferenceEquals(run.Gateway, session.Gateway)) return false;
        var ack = run.Gateway.Server.ReadConditionalAck(run.Generation, commandId);
        if (ack is null) return false;
        try
        {
            QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => ConditionalQueueJournal.FromAck(row, commandId, ack.Ok));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mcp.conditional-queue.ack", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            AppendLog("[MCP] 未能持久化代理回执；未决操作不自动重发。");
        }
        return !ack.Ok;
    }

    private void ObserveQueueProgress(RdpChannelSession session, RdpChannelTick tick)
    {
        if (tick.AwaitingAgent || tick.Status is not { } status || BoundQueueFor(session) is not { } run
            || run.CommandId is null || run.CommandId != session.CommandId || status.CommandId != run.CommandId
            || !ReferenceEquals(session.Gateway, run.Gateway) || status.SourceGeneration != run.Generation
            || !run.Gateway.Server.IsCurrentGeneration(run.Generation)) return;
        var rows = run.Progress;
        if (status.Phase == "running" && status.Progress > 0 && status.Progress <= rows.Length)
        {
            var index = status.Progress - 1;
            if (rows[index].stage is "unknown" or "running")
            {
                run.ProgressDirty |= rows[index].stage == "unknown";
                rows[index] = rows[index] with { stage = "running", elapsed_seconds = status.ElapsedSeconds };
            }
        }
        // RdpChannelTick already deduplicates by event sequence. Never reopen a finished slot.
        foreach (var item in tick.NewEvents.Where(e => e.Kind == RdpEventKinds.TaskDone && e.Index > 0 && e.Index <= rows.Length))
        {
            var index = item.Index - 1;
            if (rows[index].stage is not ("unknown" or "running")) continue;
            var result = item.Result;
            rows[index] = rows[index] with { stage = result.Stage, elapsed_seconds = item.ElapsedSeconds,
                reason_code = result.Code, reason = result.Reason, is_abnormal = item.IsAbnormal };
            run.ProgressDirty = true;
        }
        if (!run.ProgressDirty) return;
        try
        {
            run.ProgressDirty = !QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => row.CommandId == run.CommandId ? row with { TaskReceipts = rows.ToArray() } : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            FailureLog.Write("mcp.conditional-queue.progress", code: ex.HResult, localOnly: true, coalesce: true);
        }
    }

    private bool UpdateConditionalReceipt(RdpChannelSession session, string? commandId, RdpChannelTick tick)
    {
        if (_boundQueues is null) return true;
        if (BoundQueueFor(session) is not { } run || !ReferenceEquals(session.Gateway, run.Gateway)) return false;
        var status = tick.Status;
        if (run.CommandId is null || commandId != run.CommandId || status?.CommandId != run.CommandId
            || status.SourceGeneration != run.Generation
            || !run.Gateway.Server.IsCurrentGeneration(run.Generation)) return false;
        var final = ConditionalQueueJournal.TerminalFromAgent(status.Phase, status.TerminalOutcome);
        if (final is null) return false;
        if (final == "completed" && run.Progress.Any(t => t.is_abnormal == true)) final = "failed";
        try
        {
            return QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => row.CommandId == commandId ? row with { Status = final, Running = false,
                    TaskReceipts = run.Progress.Select(t => t.stage == "running" ? t with { stage = "unknown" } : t).ToArray() } : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mcp.conditional-queue.terminal", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            AppendLog("[MCP] 回执持久化失败；保留运行保护并等待有效回执。");
            return false;
        }
    }

    private void EndConditionalBatch()
    {
        if (_boundQueues is not { } runs) return;
        try
        {
            foreach (var run in runs.Values)
            {
                try
                {
                    if (run.CommandId is null)
                        QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                            row => row with { Status = _runAbortRequested ? "cancelled" : "failed", NeverDispatched = true });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    FailureLog.Write("mcp.conditional-queue.end", code: ex.HResult,
                        level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    AppendLog("[MCP] 未能持久化任务状态；未决操作不会自动重发。");
                }
            }
        }
        finally { _boundQueues = null; }
    }
}
