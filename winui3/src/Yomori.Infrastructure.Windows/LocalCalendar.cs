using System.Globalization;
using Yomori.Domain.Calendar;
using QueueCheck = Yomori.Contracts.QueueCheck;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.Backend.Windows;

public sealed partial class LocalCalendar(Workspace workspace, bool allowLocal, WorkspaceAgents? agent, WorkspaceConfiguration config, Func<string, bool> pictureAvailable, Func<string, GraphicsSession?> stallSession) : ICalendar
{
    private readonly Workspace _workspace = workspace;
    private readonly WorkspaceAgents? _agents = agent;
    private readonly string _directory = workspace.Root;
    private readonly CalendarStore _store = new(Path.Combine(workspace.Root, "daily_orchestration.v2.json"));
    private readonly CalendarScheduler _scheduler = new();
    private bool _running;
    private sealed record StallGrant(long Version, string Script, int Seconds, string Generation, string Profile, Guid Observation);
    private readonly Dictionary<(string Task, string Channel), StallGrant> _stallGrants = [];
    private static bool CanGuard(TaskConfig task) => task.WaitMode == WaitModes.DirectProcess && !task.UsesScriptExitCleanup &&
        !task.Subtasks.Any(c => c.Enabled && c.Kind == SubtaskConfig.GuiClickKind);
    private sealed record GameGrant(long Version, string Script, string Game, string? Generation, string? Profile);
    private readonly Dictionary<(string Task, string Channel), GameGrant> _gameGrants = [];
    private void RevokeGames(Func<(string Task, string Channel), bool> match)
    {
        foreach (var key in _gameGrants.Keys.Where(match).ToArray()) _gameGrants.Remove(key);
    }
    public CalendarDocument Read() => _store.Read();
    public long Revision => Read().Revision;
    private TaskConfig NewTask(string? name, string? executable) => new()
    {
        Name = ValidName(name), ScriptPath = _workspace.ProgramPath(executable),
        CloseGameOnScriptExit = false, WaitSeconds = 0,
    };
    private static string ValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
            throw new InvalidOperationException("请输入有效的任务名。");
        return name.Trim();
    }
    public string SaveTask(long revision, string? id, string? name, string? executable)
    {
        var library = new TaskLibrarySession(_store);
        if (library.Document.Revision != revision) throw new InvalidOperationException("任务库已改变。");
        if (id == null)
        {
            library.Create(NewTask(name, executable));
        }
        else
        {
            library.Select(id);
            library.Draft!.Name = ValidName(name);
            if (executable != null) library.Draft.ScriptPath = _workspace.ProgramPath(executable);
        }
        library.Save();
        return library.SelectedId ?? throw new InvalidDataException("任务未保存。");
    }
    public string SaveSlot(long revision, string? slotId, string? taskId, string? time, bool? enabled, string channel, string? scope)
    {
        var doc = Read();
        if (doc.Revision != revision || !doc.Library.Any(t => t.Id == taskId && !t.Archived))
            throw new InvalidOperationException("任务不存在或修订已改变。");
        CheckPlanChannel(channel);
        var slots = Rule(doc, scope, create: true)!;
        ValidateTime(slots, slotId, time);
        var slot = slotId == null ? new CalendarSlot() : RequireSlot(slots, slotId);
        if (slotId != null && (slot.Queues.Count != 1 || slot.Queues[0].ChannelId != channel || slot.Queues[0].Entries.Count != 1))
            throw new InvalidOperationException("无法用单任务修改覆盖多通道或多任务时段。");
        if (slotId == null)
        {
            slot.Queues.Add(new CalendarQueue { ChannelId = channel, Entries = [new CalendarEntry { WaitSeconds = 0 }] });
            slots.Add(slot);
        }
        slot.Time = time;
        slot.Queues[0].Entries[0].TaskId = taskId!;
        if (enabled.HasValue) slot.Queues[0].Enabled = enabled.Value;
        Persist(doc, revision);
        return slot.Id;
    }
    private static void ValidateTime(List<CalendarSlot> slots, string? slotId, string? time)
    {
        if (time == null) return;
        if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidOperationException("时段必须使用 HH:mm。");
        if (slots.Any(s => s.Id != slotId && s.Time == time))
            throw new InvalidOperationException("该时刻已有安排，请追加到已有时段。");
    }
    public void RemoveConfiguredChannel(long revision, string? id, string? destination, DateOnly today)
    {
        var doc = Read();
        if (doc.Revision != revision) throw new InvalidOperationException("日历已改变，请重新预览。");
        config.Remove(id, destination, doc, today);
        _scheduler.AdvanceCalendarGeneration(reload: true);
    }
    public void SetAutomatic(long revision, bool enabled)
    {
        var doc = Read();
        doc.CalendarMode = enabled;
        Persist(doc, revision);
        _running = false;
    }
    private void Persist(CalendarDocument document, long revision, Func<bool>? stillCurrent = null)
    {
        if (document.Revision != revision || !(stillCurrent == null ? _store.Save(document, revision) :
            _store.SaveGuarded(document, revision, stillCurrent))) throw new InvalidOperationException("日历已改变，请刷新。");
        _scheduler.AdvanceCalendarGeneration(reload: true);
    }
    // Keep references for restore, but never connect or run finish actions for an archived-only queue.
    private static bool OnlyArchived(CalendarQueue queue, HashSet<string> archived) =>
        queue.Entries.Any(e => e.Enabled && archived.Contains(e.TaskId)) &&
        !queue.Entries.Any(e => e.Enabled && e.TaskId.Length != 0 && !archived.Contains(e.TaskId));
    private (CalendarDocument Document, DateOnly Day, CalendarSlot Slot, List<CalendarQueue> Queues) SelectQueues(
        string slot, long revision, bool automatic, DateTimeOffset now, string? channel, string? day, string? rule)
    {
        var doc = Read();
        config.CheckCurrent();
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        if (day != null && day != today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            throw new InvalidOperationException("日期已变化，请重新预览。");
        var scope = rule switch
        {
            null or "date" => CalendarExecutionScope.Date,
            "weekly" when !automatic => CalendarExecutionScope.Weekly,
            "daily" when !automatic => CalendarExecutionScope.Daily,
            _ => throw new InvalidOperationException("不支持此执行规则。")
        };
        var error = CalendarCoordinator.ValidateCalendarStart(doc, today, slot, revision, automatic, now,
            scope, out var selected);
        if (error != null || selected == null) throw new InvalidOperationException(error ?? "时段无效。");
        var archived = doc.Library.Where(t => t.Archived).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var queues = selected.Queues.Where(q => q.Enabled && (channel == null || q.ChannelId == channel)).ToList();
        if (queues.Count == 0) throw new InvalidOperationException("请先启用所选时段的队列。");
        if (queues.Select(q => q.ChannelId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != queues.Count)
            throw new InvalidOperationException("所选时段包含重复通道，请核对队列。");
        queues.RemoveAll(q => OnlyArchived(q, archived));
        if (queues.Count == 0)
            throw new InvalidOperationException("所选队列中启用的任务均已归档，请恢复任务或添加可执行任务。");
        return (doc, today, selected, queues);
    }
    public QueueCheck[] Preflight(string slot, long revision, DateTimeOffset now, string? channel, string day, string? rule = null)
    {
        var (doc, _, _, queues) = SelectQueues(slot, revision, false, now, channel, day, rule);
        return queues.Select(queue =>
        {
            try
            {
                var work = Prepare(queue, doc, "", slot);
                return new QueueCheck(queue.ChannelId, work.Steps.Count, null, work.AgentWaitSeconds);
            }
            catch (InvalidOperationException error) { return new QueueCheck(queue.ChannelId, 0, error.Message); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { return new QueueCheck(queue.ChannelId, 0, "无法读取程序或日志，请核对工作区文件和权限。"); }
        }).ToArray();
    }
    public IReadOnlyList<Work> Claim(string batch, string slot, long revision, bool automatic, DateTimeOffset now,
        string? channel, string? day, string? rule)
    {
        var (doc, today, selected, queues) = SelectQueues(slot, revision, automatic, now, channel, day, rule);
        var guard = ValidatePlanClaim;
        if (guard != null && (!automatic || channel != null || day != null || rule != null))
            throw new InvalidOperationException("长期计划授权仅限原时段的自动执行。");
        using var configPin = guard == null ? null : config.PinCurrent();
        guard?.Invoke(doc, today, slot);
        // Validate every program and agent before the first durable claim.
        var plans = queues.Select(queue => Prepare(queue, doc, batch, slot, today, automatic)).ToArray();
        var claims = CalendarSchedule.Claim<Work>(plans, today, selected, now, w => w.Channel,
            w => w.Steps.Select(step => step.Name), w => w.Channel.Length == 0 ? "本机" : w.Channel,
            pending => _store.TryClaimMany(pending.Select(p => p.Run).ToArray(), revision,
                allowHistoricalRepeat: !automatic, requireAll: true,
                validateCurrent: guard == null ? null : current => guard(current, today, slot)));
        if (claims.Claims.Count != plans.Length) throw new InvalidOperationException("本时段已认领或计划已改变。");
        var persisted = Read();
        return claims.Claims.Select(pair =>
        {
            if (!CalendarCoordinator.CanContinueClaim(persisted, revision, pair.Run.Token, today, slot, pair.Plan.Channel, batch))
                throw new InvalidDataException("认领已失效。");
            return pair.Plan with { Claim = pair.Run.Token };
        }).ToArray();
    }
    private readonly Dictionary<(string Slot, string Channel), (string Action, string Version, string Generation)> _finishGrants = new();
    private void SetFinish(CalendarDocument before, string? target, string? scope, string channel, string? action,
        bool? confirmed, string? version, string? generation)
    {
        if (confirmed != true || version != config.Version || channel.Length == 0 ||
            action is not (SessionFinishModes.Keep or SessionFinishModes.Disconnect or SessionFinishModes.Logoff))
            throw new InvalidOperationException("请核对通道和收尾方式。");
        var doc = before.Copy();
        var slot = RequireSlot(Rule(doc, scope) ?? throw new InvalidOperationException("规则已变化。"), target);
        var queue = slot.Queues.SingleOrDefault(q => q.ChannelId == channel) ?? throw new InvalidOperationException("队列已改变。");
        if (action != SessionFinishModes.Keep)
        {
            config.CheckCurrent();
            config.CheckChannel(channel);
            if (_agents?.AllowFinish != true || generation == null || generation != _agents.Require(channel).Check(channel) ||
                generation != _agents.Require(channel).FinishGeneration || !queue.Entries.Any(e => e.Enabled && e.TaskId.Length > 0))
                throw new InvalidOperationException("请启用独立会话收尾授权，核对非主控代理和脚本。");
        }
        queue.Finish = action;
        Persist(doc, before.Revision);
        _finishGrants.Remove((slot.Id, channel));
        if (generation != null && action != SessionFinishModes.Keep)
            _finishGrants[(slot.Id, channel)] = (action, version!, generation);
    }
    private Work Prepare(CalendarQueue queue, CalendarDocument doc, string batch, string slot, DateOnly today = default, bool automatic = false)
    {
        var channel = queue.ChannelId;
        config.CheckChannel(channel, ValidatePlanClaim == null ? null : _agents);
        if (channel.Length == 0 && !allowLocal) throw new InvalidOperationException("未授权本机运行。");
        string? generation = null;
        int waitSeconds = 0;
        bool connect = false;
        if (channel.Length > 0)
        {
            var endpoint = _agents?.Require(channel) ?? throw new InvalidOperationException("独立通道未启用。");
            if (endpoint.WaitForAgentSeconds > 0 && endpoint.Readiness() == "offline" && queue.Finish == SessionFinishModes.Keep)
            {
                waitSeconds = endpoint.WaitForAgentSeconds;
                connect = automatic && _agents.AllowAutoConnect && endpoint.AutoConnectHost != null;
                if (connect) _ = config.AutomaticTarget(channel);
            }
            else generation = endpoint.Check(channel);
        }
        if (queue.Finish != SessionFinishModes.Keep &&
            (channel.Length == 0 || _agents?.AllowFinish != true ||
             !_finishGrants.TryGetValue((slot, channel), out var grant) || grant.Action != queue.Finish ||
             grant.Version != config.Version || grant.Generation != generation || grant.Generation != _agents.Require(channel).FinishGeneration ||
             !queue.Entries.Any(e => e.Enabled && e.TaskId.Length > 0)))
            throw new InvalidOperationException("请重新确认通道收尾、目标代理和启用的脚本。");
        if (CalendarEntryRules.InvalidBeforeConnectWaitCount(queue.Entries) != 0)
            throw new InvalidOperationException("连接前等待只能放在第一条启用的步骤，时长为 1 至 3600 秒。");
        var steps = new List<Launch>();
        foreach (var entry in queue.Entries.Where(x => x.Enabled))
        {
            if (entry.TaskId.Length == 0)
            {
                var prefix = CalendarEntryRules.IsBeforeConnectWait(entry) ? "连接前等待" : "等待";
                steps.Add(new(null, 0, entry.WaitSeconds, $"{prefix} {entry.WaitSeconds} 秒", []));
                continue;
            }
            var item = doc.Library.SingleOrDefault(t => t.Id == entry.TaskId);
            if (item?.Archived == true) continue;
            if (item == null) throw new InvalidOperationException("缺少任务定义。");
            item = ResolvePaths(doc, item, channel);
            var task = item.Task;
            if (!task.Enabled || !task.IsScriptTask || task.IsLegacyMasTask ||
                task.WaitMode is not (WaitModes.DirectProcess or WaitModes.FireAndContinue or WaitModes.ProcessName or WaitModes.WindowTitle or WaitModes.CmdlineKeyword) ||
                (task.WaitMode == WaitModes.FireAndContinue && task.HasEnabledSubtasks) ||
                task.TimeoutMinutes is < 0 or > 10080)
                throw new InvalidOperationException("此任务需要尚未接入的执行能力，未启动。");
            if (LegacyMonitor(task))
                throw new InvalidOperationException("存在旧版目标监控。请在「设置脚本等待方式」中核对并转换，或保留原配置使用原入口。");
            if (task.EnableWatchdog)
                throw new InvalidOperationException("此任务保留了旧版看门狗设置。工作区不执行该监控，请核对后选择「移除旧版看门狗」或保留原配置。");
            GraphicsSession? monitorSession = null;
            Guid observation = Guid.Empty;
            int pictureSeconds = 0;
            if (channel.Length != 0 && task.PreviewStallEnabled && task.WaitMode != WaitModes.FireAndContinue)
            {
                if (task.PreviewStallForceStop)
                {
                    monitorSession = stallSession(channel);
                    observation = monitorSession?.Observation ?? Guid.Empty;
                    if (observation == Guid.Empty || generation == null || !CanGuard(task) ||
                        _agents?.Require(channel).CleanupGeneration != generation ||
                        !_stallGrants.TryGetValue((item.Id, channel), out var stallGrant) ||
                        stallGrant != new StallGrant(item.Version, task.ScriptPath, task.PreviewStallSeconds ?? 0, generation, config.Version, observation))
                        throw new InvalidOperationException("请重新授权当前通道静止强停，或改为只提醒。");
                }
                if (!pictureAvailable(channel))
                    throw new InvalidOperationException("请连接同一通道的 FreeRDP AVC444 画面并开启后台画面静止提醒，再预检。");
                pictureSeconds = task.PreviewStallSeconds is >= 60 and <= 3600 ? task.PreviewStallSeconds.Value : 60;
            }
            string? cleanup = null;
            if (task.UsesScriptExitCleanup)
            {
                if (!_gameGrants.TryGetValue((item.Id, channel), out var gameGrant) ||
                    gameGrant != new GameGrant(item.Version, task.ScriptPath, task.GameProcess, generation, channel == "" ? null : config.Version) ||
                    channel != "" && (generation == null || _agents?.Require(channel).CleanupGeneration != generation))
                    throw new InvalidOperationException("请在「退出清理」重新核对当前通道、代理和游戏程序，或在「设置脚本等待方式」中确认保留游戏。");
                cleanup = _workspace.ApprovedPath(gameGrant.Game);
                if (string.Equals(cleanup, task.ScriptPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("清理目标不能是脚本本身。");
            }
            var path = _workspace.ApprovedPath(_workspace.ProgramKey(task.ScriptPath));
            if (!string.Equals(task.ScriptPath, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("脚本不在当前工作区。");
            string? monitor = null;
            if (task.WaitMode == WaitModes.ProcessName)
            {
                if (task.HasEnabledSubtasks || string.IsNullOrWhiteSpace(task.WaitProcessName) ||
                    Path.GetFileName(task.WaitProcessName) != task.WaitProcessName)
                    throw new InvalidOperationException("目标进程监控仅支持无子任务且明确指定工作区程序的任务。");
                if (channel.Length != 0 && generation != null && _agents?.Require(channel).SupportsProcessMonitor(generation) != true)
                    throw new InvalidOperationException("目标进程监控需要 Rust 代理 3.2.33 或更高版本，请更新后重新连接。");
                monitor = _workspace.ApprovedPath(task.WaitProcessName);
            }
            string? keyword = null;
            if (task.WaitMode is WaitModes.WindowTitle or WaitModes.CmdlineKeyword)
            {
                if (task.HasEnabledSubtasks)
                    throw new InvalidOperationException("关键词监控仅支持无子任务的脚本。");
                if (channel.Length != 0 && generation != null && _agents?.Require(channel).SupportsScopedMonitor(generation) != true)
                    throw new InvalidOperationException("关键词监控需要 Rust 代理 3.2.32 或更高版本，请更新目标代理并重新连接。");
                keyword = MonitorKeyword(task.WaitProcessName);
            }
            var children = new List<Child>();
            foreach (var child in task.Subtasks.Where(c => c.Enabled))
            {
                if (child.Kind == SubtaskConfig.GuiClickKind)
                {
                    if (string.IsNullOrEmpty(child.Id) || children.Any(c => c.Id == child.Id) ||
                        task.Subtasks.Count(s => s.Id == child.Id) != 1 ||
                        (channel.Length == 0 ? !_workspace.AllowReplay : !_workspace.AllowAgentReplay || generation == null ||
                         task.WaitMode != WaitModes.DirectProcess || task.Subtasks.Count(s => s.Enabled) != 1))
                        throw new InvalidOperationException("请核对回放授权和子任务。通道回放须代理在线、直接等待父程序退出且只启用一个回放子任务。");
                    var replay = DescribeReplay(item, child, channel);
                    if (!_replays.Contains(replay)) throw new InvalidOperationException("请重新核对回放配置和父程序并授权。");
                    children.Add(new(child.Id, child.Name, child.ProfilePath, child.DelaySeconds, Locator: child.Locator, Fingerprint: replay.Digest));
                    continue;
                }
                if (child.Kind != SubtaskConfig.ScriptKind ||
                    children.Any(c => c.Id == child.Id) || child.Name.Length > 120 || child.Id.Length > 64)
                    throw new InvalidOperationException("子任务仅支持有唯一标识的脚本。");
                var file = _workspace.ApprovedPath(_workspace.ProgramKey(child.ScriptPath));
                if (!string.Equals(file, child.ScriptPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("子任务程序不在当前工作区。");
                children.Add(new(child.Id, child.Name, file, child.DelaySeconds, ApprovedArguments(item, child, channel)));
            }
            // WaitSeconds on an ordinary entry is a V2 default, not a delay before the script.
            string? log = null;
            if (task.ExternalLogEnabled)
            {
                log = _workspace.LogPath(_workspace.LogKey(task.ExternalLogPath));
                if (!string.Equals(log, task.ExternalLogPath, StringComparison.OrdinalIgnoreCase) || task.ExternalLogRecursive)
                    throw new InvalidOperationException("仅支持当前工作区中的单个日志文件。");
            }
            var arguments = ApprovedArguments(item, null, channel);
            if (task.WaitMode == WaitModes.CmdlineKeyword && !LocalExecutor.CommandMatches(path, arguments, keyword!))
                throw new InvalidOperationException("已授权的启动命令不含指定关键词，请核对程序路径和参数。");
            steps.Add(new(path, task.TimeoutMinutes, 0, task.Name, children, log, arguments,
                log == null ? null : new LogSource(task.ExternalLogEncoding, task.ExternalLogView, task.ExternalLogKeywords.ToArray(),
                    task.ExternalLogFollowTail, task.LaunchPresetId, task.ExternalLogPattern), task.TimeoutAction, task.WaitMode, monitor, keyword, pictureSeconds, cleanup, observation)
            { StallLive = monitorSession == null ? null : () => monitorSession.LiveObservation(observation) });
        }
        if (steps.Count == 0) throw new InvalidOperationException("没有启用的任务。");
        return new(batch, slot, "", steps, channel, generation, channel.Length == 0 ? null : Guid.NewGuid().ToString("N"),
            channel.Length != 0 && _agents?.AllowShots == true && config.TimeoutShots,
            channel.Length != 0 && _agents?.AllowShots == true && config.ErrorShots,
            CalendarEntryRules.IsBeforeConnectWait(queue.Entries.First(x => x.Enabled))
                ? new WaitGuard(doc.Revision, today, config.Version) : null, queue.Finish,
            waitSeconds > 0 ? new WaitGuard(doc.Revision, today, config.Version) : null, waitSeconds, connect);
    }
    public bool CanResume(Work work, DateOnly today)
    {
        if ((work.Admission ?? work.Before) is not { } guard || guard.Day != today || config.Version != guard.ConfigVersion) return false;
        config.CheckCurrent();
        config.CheckChannel(work.Channel, ValidatePlanClaim == null ? null : _agents);
        ValidatePlanClaim?.Invoke(Read(), today, work.Slot);
        if (work.Steps.Any(step => step.PictureSeconds > 0) && !pictureAvailable(work.Channel)) return false;
        if (work.Steps.Any(step => step.StallObservation != Guid.Empty && (step.StallObservation != stallSession(work.Channel)?.Observation ||
            work.Generation != _agents?.Require(work.Channel).CleanupGeneration))) return false;
        return CalendarCoordinator.CanContinueClaim(Read(), guard.Revision, work.Claim, today, work.Slot, work.Channel, work.Batch)
            && (work.Channel.Length == 0 || work.Admission != null || _agents?.Require(work.Channel).Check(work.Channel) == work.Generation);
    }
    public void Bind(Work work)
    {
        if (!_store.NoteBatch(work.Claim, work.Batch, "dispatched")) throw new InvalidDataException("认领绑定失败。");
    }
    public async Task AdvanceAsync(DateTimeOffset now, Action<string, long> due, Action<string> diagnostic)
    {
        var doc = Read();
        CheckPlanVersion?.Invoke(doc);
        var local = DateTime.SpecifyKind(now.LocalDateTime, DateTimeKind.Unspecified);
        var current = new CalendarTimeSnapshot(now, local, TimeZoneInfo.Local.Id, now.Offset);
        if (!_running || !doc.CalendarMode)
        {
            _scheduler.Reset(current);
            _running = doc.CalendarMode;
            return;
        }
        var tick = _scheduler.Advance(current, doc.Resolve);
        if (tick.Kind != CalendarTickKind.Normal)
        {
            _scheduler.AdvanceCalendarGeneration();
            _scheduler.Reset(current);
            diagnostic("本机时钟变化，未自动补跑错过的时段。");
            return;
        }
        if (tick.Missed.Count > 0) diagnostic("已错过日历时段，请检查运行记录。");
        await _scheduler.DrainAsync(a => { a(); return Task.CompletedTask; }, () => true,
            (day, id, currentSlot, token) =>
            {
                if (currentSlot() && !token.IsCancellationRequested && day == current.Day) due(id, doc.Revision);
                return Task.FromResult("");
            }, diagnostic);
    }
}
