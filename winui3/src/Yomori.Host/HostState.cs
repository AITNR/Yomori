using Yomori.Domain.Skydive;
using Yomori.Backend;
using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed record Entry(Command Intent, string State, RunInfo? Run = null, string? ObjectId = null,
    long? Revision = null, Fault? Error = null, DesktopInstance? Desktop = null, PackageView? Package = null);

// Exactly one serialization point for edits, admission, timer ticks and settlement. Pipe I/O,
// process waits and client timeouts never run under the gate.
internal sealed partial class HostState : IDisposable
{
    private const int MaxChanges = 128;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Workspace _workspace;
    private readonly LocalCalendar _calendar;
    private bool _readingReplay;
    private readonly WorkspaceConfiguration _config;
    private readonly WorkspacePackages _packages;
    private PackageView? _seenPackage;
    private void TickPackages()
    {
        if (!_packages.Busy) return;
        var done = _packages.Finished;
        var view = _packages.View!;
        if (done)
        {
            var entry = _entries[view.Operation];
            bool uncertain = view.Phase == "uncertain";
            Save(entry with { Package = view, State = uncertain ? "uncertain" : "completed" });
            if (entry.Intent.Method == "update-download") _packages.ForgetDownload(view.Operation);
            _packages.Collect();
            if (uncertain) Block();
        }
        if (done || _seenPackage != view) { _seenPackage = view; Changed("package", view.Operation.ToString("N")); }
    }
    private DateOnly Today => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
    private readonly RunOwner _owner;
    private readonly Inbox _inbox;
    private WorkspaceTray? _tray;
    internal void AttachNotifications(WorkspaceTray tray)
    {
        _tray = tray;
        _inbox.Deliver = tray.Post;
    }
    private void DrainTasks()
    {
        foreach (var (batch, row) in _activity.TakeTaskResults())
            if (row.Channel.Length == 0 ? _config.LocalTaskNotices : _config.TaskNotices)
                _inbox.TaskCompleted(batch, row);
    }
    private readonly WorkspaceFindings _findings;
    private readonly ExecutionLog _activity;
    private long _observed;
    private readonly TimeProvider _clock;
    private static readonly Func<int, long?> ReadFrontend = InspectFrontend;
    private static readonly Func<Task<int?>> RequestPowerOff = RequestWindowsPowerOffAsync;
    private readonly Dictionary<Guid, Entry> _entries = new();
    private readonly Queue<Change> _tail = new();
    private readonly bool _allowLocal;
    private readonly WorkspaceAgents? _agent;
    private readonly WorkspaceDesktop _desktop;
    private readonly DesktopTarget? _target;
    private DesktopInstance? _window;
    private DesktopPrompt? _desktopPrompt;
    private DesktopView? Desktop => (_window?.Target ?? _target) is { } t
        ? new(t.Host, t.Port, t.User, t.Width, t.Height, _window?.Pid, _window?.Created) : null;
    private readonly Dictionary<string, AgentInfo> _online = new();
    private AgentInfo InspectAgent(WorkspaceAgent agent) => new(agent.Channel, agent.Online, _config.AgentReadiness(agent),
        _agent?.AllowFinish == true ? agent.FinishGeneration : null, _agent?.AllowFinish == true ? agent.FinishTarget : null,
        agent.CleanupGeneration, agent.SeparateSession ? agent.FinishTarget : null);
    private string? _today;
    private string DayKey => _clock.GetLocalNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    private readonly string _settingsPath, _holdPath;
    private Settings _settings;
    private long _sequence;
    private Guid? _active;
    private bool _maintenance, _blocked;
    private string? _warning;
    internal Guid Epoch { get; } = Guid.NewGuid();
    internal bool ShuttingDown { get; private set; }
    private (Guid Operation, long Started)? _autoExit;
    private long? _autoClosing;
    internal bool AutoExitReady => _autoClosing is long since && _clock.GetElapsedTime(since) >= TimeSpan.FromSeconds(4);
    private void CancelAutoExit()
    {
        if (_autoExit is not { } pending) return;
        _autoExit = null;
        Changed("auto-exit-cancelled", _entries.GetValueOrDefault(pending.Operation)?.Run?.Batch);
    }
    private void CheckAutoExit()
    {
        if (_autoExit is not { } pending) return;
        if (!_config.AutoExit || _maintenance || _blocked || ShuttingDown || _inputOperation.HasValue ||
            _owner.ActiveBatch != null || _active.HasValue || _packages.Busy || _surfaces.Count != 0 || _window != null ||
            ExitProtectionActive || !_entries.TryGetValue(pending.Operation, out var entry) || entry.Run?.State != "completed")
        {
            CancelAutoExit();
            return;
        }
        // Keep the Host available for cancellation until the power plan is resolved.
        if (ShutdownPending) return;
        if (_clock.GetElapsedTime(pending.Started) < TimeSpan.FromSeconds(5))
        {
            Changed("auto-exit-countdown", entry.Run.Batch);
            return;
        }
        if (!FrontendsReady(entry.Run.Batch, requireFrontend: false))
        {
            CancelAutoExit();
            Warn("无法确认所有界面均无草稿和未决操作，已取消自动退出。");
            return;
        }
        _config.CheckCurrent();
        _autoExit = null;
        _maintenance = ShuttingDown = true;
        _autoClosing = _clock.GetTimestamp();
    }
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private volatile string _mcpMode = "off";
    private sealed record McpLimit(long Start, TimeSpan Lifetime, DateTimeOffset Until);
    private volatile McpLimit? _mcpLimit;
    private bool McpExpired => _mcpLimit is { } deadline &&
        (_clock.GetElapsedTime(deadline.Start) >= deadline.Lifetime || _clock.GetUtcNow() >= deadline.Until);
    internal string McpMode { get => McpExpired ? "off" : _mcpMode; set => _mcpMode = value; }
    internal int? ListeningMcpPort { get; set; }
    internal Action? StopMcp { private get; set; }
    internal bool DesktopAllowed { get; private set; }
    internal bool? TrayInstalled { get; set; }
    internal bool TryExitWhenIdle()
    {
        if (!_gate.Wait(0)) return false;
        try
        {
            if (!CanRequestExit() || _maintenance || _surfaces.Count > 0 || _window != null || _autoExit.HasValue) return false;
            _maintenance = ShuttingDown = true;
            return true;
        }
        finally { _gate.Release(); }
    }
    private Cursor Position => new(Epoch, _sequence);
    private bool Unresolved(Entry entry) => (entry.State == "pending" && _inputOperation != entry.Intent.Operation && _repairOperation != entry.Intent.Operation) || entry.State == "uncertain" ||
        (entry.State == "transferring" && (!_packages.Busy || _packages.View?.Operation != entry.Intent.Operation)) ||
        (entry.State == "running" && _active != entry.Intent.Operation);
    private Guid? FirstUnresolved => _entries.Values.Where(Unresolved).Select(e => (Guid?)e.Intent.Operation).Order().FirstOrDefault();
    private static RunInfo Interrupted(RunInfo run) => run with
    {
        State = "uncertain", Finished = null, ExitCode = null,
        Channels = run.Channels?.Select(c => c.State == "running" ? c with { State = "uncertain" } : c).ToArray()
    };
    private IEnumerable<RunInfo> Runs => _entries.Values.Where(e => e.Run != null)
        .Select(e => Unresolved(e) ? Interrupted(e.Run!) : e.Run!)
        .OrderByDescending(r => r.Started);

    internal HostState(Workspace workspace, bool allowLocal, TimeProvider clock, WorkspaceAgents? agent, bool allowDesktop, bool allowGraphics,
        string? launchApproval = null, bool restorePlans = false)
    {
        _workspace = workspace;
        _webInputHold = new(workspace.Root);
        if (WebInputFrozen) Warn(WebInputHold.Warning);
        _desktop = new WorkspaceDesktop(workspace);
        DesktopAllowed = allowDesktop;
        _target = allowDesktop ? _desktop.ReadTarget() : null;
        _clock = clock;
        _allowLocal = allowLocal;
        _allowGraphics = allowGraphics;
        _agent = agent;

        _config = new(workspace, agent);
        _packages = new(workspace, _config);
        _calendar = new(workspace, allowLocal, agent, _config, PictureAvailable, StallSession);
        if (allowLocal || agent != null)
        {
            RestoreProgramApprovals(allowLocal, agent != null, launchApproval);
            if (_approvedProgramCount == 0) _warning = "没有已核准的启动程序，自动计划暂停。请从设置重新核对程序及授权。";
        }
        _activity = new(workspace, clock);
        _findings = new(workspace);
        _inbox = new(workspace);
        _settingsPath = Path.Combine(workspace.Root, "host-settings.json");
        _holdPath = Path.Combine(workspace.Root, "recovery-hold.json");
        _maintenance = File.Exists(_holdPath);
        _settings = File.Exists(_settingsPath) ? Workspace.Load<Settings>(_settingsPath) : new(0, true);
        foreach (var path in Directory.EnumerateFiles(workspace.Operations, "*.json"))
        {
            var entry = Workspace.Load<Entry>(path);
            RejectMirrorIntent(entry.Intent);
            RejectLiveIntent(entry.Intent);
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) ||
                entry.Intent.Operation != id || !_entries.TryAdd(id, entry)) throw new InvalidDataException("操作记录身份冲突。");
            if (entry.Intent.Method == "update-download" && entry.State is "pending" or "transferring")
            {
                var recovered = _packages.RecoverDownload(entry.Intent);
                Save(entry with { State = recovered.Phase == "downloaded" ? "completed" : "interrupted",
                    ObjectId = id.ToString("N"), Package = recovered });
                _packages.ForgetDownload(id);
                _warning = recovered.Message;
            }
            else if (entry.State == "transferring" && entry.Intent.Method != "package-install")
                Save(entry with { State = "interrupted", Package = entry.Package! with { Phase = "cancelled", Message = "查询中断，请重新检查。" } });
            else if (entry.State is "pending" or "running" or "uncertain" or "transferring") Block();
            if (entry.Desktop is { } window && entry.State == "desktop-open")
            {
                if (id != window.Operation) throw new InvalidDataException("窗口操作记录不匹配。");
                if (_desktop.IsAlive(window))
                {
                    if (_window != null) throw new InvalidDataException("存在多个未关闭的系统客户端。");
                    _window = window;
                }
                else RetireDesktop(window);
            }
        }
        RestorePlans(restorePlans && launchApproval == null, _calendar.Read());
        if (_activePlans is { } plans)
            _calendar = new(workspace, plans.Targets.ContainsKey(""), _planAgents, _config, PictureAvailable, StallSession)
                { ValidatePlanClaim = ValidatePlanClaim, CheckPlanVersion = CheckPlanVersion };
        _owner = new(_calendar, new LocalExecutor(workspace, agent ?? _planAgents, _activity, ResumeAsync, AdmitAgentAsync), clock);
    }
    private void RetireDesktop(DesktopInstance window)
    {
        Save(_entries[window.Operation] with { State = "desktop-exited" });
        _desktop.Release(window);
        _window = null;
        Changed("desktop-exited", window.Operation.ToString("N"));
    }
    private void Block()
    {
        _blocked = true;
        CancelPostRunActions();
        Warn("存在未确认的操作，已暂停启动和编辑。请按操作 ID 核对工作区中的执行记录。");
    }
    private void Warn(string message) { _warning = message; Changed("warning", null); }
    private void Changed(string kind, string? id)
    {
        if (_tail.Count == MaxChanges) _tail.Dequeue();
        _tail.Enqueue(new(++_sequence, kind, id));
    }
    private void Save(Entry entry)
    {
        RejectMirrorIntent(entry.Intent);
        RejectLiveIntent(entry.Intent);
        var id = entry.Intent.Operation;
        Workspace.Save(Path.Combine(_workspace.Operations, id.ToString("N") + ".json"), entry);
        _entries[id] = entry;
    }
    private Reply Failure(Guid id, string code, string stage, string message, string action, bool uncertain = false) =>
        new(id, Position, new(code, stage, message, action, uncertain));
    private Reply Describe(Guid id, Entry entry)
    {
        bool uncertain = Unresolved(entry);
        var error = !uncertain ? entry.Error : entry.Intent.Method is "manual-input" or "sky-navigation" or "sky-probe" or "control.live"
            ? new Fault("uncertain", "input-recovery", "键鼠投递或释放结果待核实。", "请先断开原工作区画面，核对远端按键和鼠标按钮状态，勿重复输入。", true)
            : new Fault("uncertain", "recovery", "操作已记录，执行结果待核实。", "请核实原进程，不要重复启动。", true);
        var run = uncertain && entry.Run is { } previous ? Interrupted(previous) : entry.Run;
        if (uncertain && run != null && _activity.RecoveryHold(run.Batch) is { } hold)
            error = new Fault("uncertain", "process-observation", hold, "请保留维护状态并稍后重试。", true);
        return new(id, Position, error, Run: run, ObjectId: entry.ObjectId, Revision: entry.Revision,
            Package: _packages.View?.Operation == entry.Intent.Operation ? _packages.View : entry.Package);
    }
    private async Task<Reply> InspectInstallationAsync(Guid id, Command c, int peer, CancellationToken wait)
    {
        if (_agent == null || c.Enabled != true || c.Operation != Guid.Empty || string.IsNullOrEmpty(c.Channel))
            return Failure(id, "denied", "agent", "请选择已启用的本机代理通道。", "请先检查后台启动权限。");
        var agent = _agent.All.SingleOrDefault(a => a.Channel == c.Channel);
        bool Current()
        {
            if (agent == null || _maintenance || ShuttingDown || _blocked || _config.WizardPending ||
                _config.Version != c.Version || _config.AgentReadiness(agent) is "disabled" or "target" or "manifest") return false;
            try { _config.CheckCurrent(); return true; }
            catch (InvalidOperationException) { return false; }
        }
        Reply Stale() => Failure(id, "stale", "agent", "通道不可用或配置已改变。", "请重新核对目标通道。");
        if (!Current()) return Stale();
        // DispatchAsync owns the gate. Always restore that ownership before unwinding.
        WorkspaceAgent.InstallationCheck result;
        var ambiguous = _config.AmbiguousLogonTask(agent!);
        var propose = peer > 0 && CanRepair(agent!, c);
        WorkspaceAgent.RepairProposal? proposal = null;
        _gate.Release();
        try
        {
            result = await Task.Run(() => agent!.InspectInstallation(ambiguous), wait);
            if (propose) proposal = await Task.Run(() => agent!.ProposeRepair(), wait);
        }
        finally { await _gate.WaitAsync(); }
        if (!Current()) return Stale();
        Guid? token = null;
        if (proposal != null && CanRepair(agent!, c))
        {
            token = Guid.NewGuid();
            _repairPrompt = new(token.Value, peer, c.Version!, c.Revision, agent!, proposal, Environment.TickCount64);
        }
        return new(id, Position, Inspection: new(agent!.Channel, result.Payload, result.Logon, _config.AgentReadiness(agent),
            token, token.HasValue ? agent.FinishTarget : null, result.DeploymentVerified, agent.DiagnosticId));
    }
    private Reply Preflight(Guid id, Command c)
    {
        if (c.Operation != Guid.Empty || c.Target == null || c.Scope == null || c.Version != _config.Version)
            return Failure(id, "invalid", "preflight", "缺少时段或工作区已改变。", "请刷新安排后重试。");
        if (_config.WizardPending) return Failure(id, "setup-required", "preflight", "未完成工作区引导。", "请先完成引导。");
        if (_blocked || _maintenance || _active.HasValue || _inputOperation.HasValue || _packages.Busy) return Busy(id);
        try { return new(id, Position, Checks: _calendar.Preflight(c.Target, c.Revision, _clock.GetLocalNow(), c.Channel, c.Scope, c.Name)); }
        catch (InvalidOperationException error)
        { return Failure(id, "stale", "preflight", error.Message, "请重新核对所选时段。"); }
    }
    private static bool IsWebReadCommand(Command? command)
    {
        // Compare the complete record so new fields are denied until explicitly allowed here.
        return command?.Method switch
        {
            "health" => command == new Command("health"),
            "snapshot" => command.Offset >= 0 && command == new Command("snapshot", Offset: command.Offset),
            "changes" => command.After is { Epoch: var epoch, Sequence: >= 0 } && epoch != Guid.Empty &&
                command == new Command("changes", After: command.After),
            "history" => command.Offset >= 0 && command == new Command("history", Offset: command.Offset),
            "activity" => command.Offset >= 0 && !string.IsNullOrWhiteSpace(command.Target) && command.Target.Length <= 160 &&
                command == new Command("activity", Target: command.Target, Offset: command.Offset),
            _ => false
        };
    }

    internal async Task<Reply> DispatchAsync(Request request, int peer, CancellationToken wait, bool webReadOnly = false)
    {
        // Enforce the Web role before every shortcut, including field-triggered credential requests.
        if (webReadOnly && !IsWebReadCommand(request.Command))
            return Failure(request.Id, "denied", "web", "网页端只允许读取工作区状态和记录。", "请在主控电脑执行此操作。");
        if ((request.Command?.Method is "task-editor" or "task-edit" || request.Command?.TaskEdit != null) &&
            (webReadOnly || !IsTaskEditorPeer(peer)))
            return Failure(request.Id, "denied", "task-editor", "仅限配套桌面界面编辑任务。", "请从原窗口重新打开。");
        if (request.Command is { } editorRequest && !TaskEditorWire.ValidEnvelope(editorRequest))
            return Failure(request.Id, "invalid", "request", "任务编辑字段与请求不匹配。", "请重新读取任务。");
        if (request.Command is { } incoming && !ValidLiveEnvelope(incoming))
            return Failure(request.Id, "invalid", "request", "实时控制字段与请求不匹配。", "请重新核对输入请求。");
        if (request.Command?.Method is "wizard-status" or "wizard-cancel")
            return await WizardControlAsync(request, peer, wait);
        if (IsChannelRequest(request.Command)) return await ChannelRequestAsync(request, peer, wait);
        if (IsMirrorRequest(request.Command)) return await MirrorCredentialAsync(request, peer, wait);
        if (IsSettingsRequest(request.Command)) return await SettingsRequestAsync(request, peer, wait);
        if (request.Command?.Method == "manual-input") return await ManualAsync(request, peer, wait);
        await _gate.WaitAsync(wait);
        try
        {
            var id = request.Id;
            var c = request.Command;
            if (request.Epoch != Epoch) return Failure(id, "resync", "identity", "后端已重启。", "请重新读取快照。");
            if (ShuttingDown) return Failure(id, _autoClosing.HasValue ? "auto-exit" : "closing", "admission", "后端正在退出。", "请稍后重连。");
            if (id == Guid.Empty || c == null || c.Gesture != null || (c.ViewerWindow != null && c.Method is not ("sky-local" or "sky-inspect" or "sky-review" or "sky-progress" or "sky-live-prepare" or "sky-live-open" or "sky-live-instruction" or "control.live")) || (c.LogOptions != null && c.Method != "task-log") || string.IsNullOrEmpty(c.Method) || c.Offset < 0 ||
                (c.Endpoint != null) != (c.Method == "channel-target") || c.Endpoint?.Account?.Length > 128 || c.Endpoint?.Host?.Length > 160 ||
                c.Channel?.Length > 64 || c.FromChannel?.Length > 64 || c.Scope?.Length > 10 || c.Version?.Length > 64 || c.Child?.Length > 64 ||
                c.Index < 0 || c.Destination < 0 || c.Target?.Length > 160 || c.Name?.Length > (c.Method is "arguments" or "grant-arguments" ? 2048 : c is { Method: "profile", Target: "sky-device" } ? 512 : c is { Method: "profile", Target: "sky-profile" or "window-layout" } ? 12000 : 120) || (c.CleanupGeneration != null && (c.Method is not ("task-game" or "task-stall") || c.CleanupGeneration.Length > 180)) || (c.FinishGeneration != null && c.Method != "queue-finish") || c.FinishGeneration?.Length > 180 || c.Executable?.Length > 180 || c.Time?.Length > 5)
                return Failure(id, "invalid", "request", "无效请求。", "请核对参数。");
            if (_repairOperation.HasValue && c.Method is not ("health" or "snapshot" or "operation" or "changes" or "repair-agent" or "history" or "revoke-mcp" or "cancel-auto-exit" or "cancel-shutdown"))
                return Busy(id);
            switch (c.Method)
            {
                case "sky-profiles": return ReadSkyProfiles(id, c, peer);
                case "sky-local": return await LocalSkyAsync(id, c, peer, wait);
                case "health": case "snapshot":
                    if (!webReadOnly && c.Method == "snapshot" && c.Offset == 0) ObserveFrontend(peer, id);
                    return Project(id, c.Offset, !webReadOnly && c.Method == "snapshot" &&
                        _frontends.TryGetValue(peer, out var desktop) && desktop.Created is > 0);
                case "adaptation-check": case "adaptation-part": return ScriptAdaptationRequest(id, c, peer);
                case "task-editor": return ReadTaskEditor(id, c);
                case "task-edit": return Write(id, c, false, peer);
                case "sky-live-instruction": return LocalInstruction(id, c, peer);
                case "sky-live-open": return await OpenLocalLiveAsync(id, c, peer, wait);
                case "control.live": return WebInputFrozen ? Busy(id) : await ControlLiveAsync(id, c, peer, wait);
                case "sky-live-prepare":
                case "sky-inspect": return await InspectSkyAsync(id, c, peer, wait);
                case "sky-progress":
                    ExpireSkyReview();
                    if (c.Operation != Guid.Empty || c.Enabled != null || !Guid.TryParseExact(c.Target, "N", out var ticket) || ticket == Guid.Empty)
                        return Failure(id, "invalid", "sky", "核对编号无效。", "请重新检查目标。");
                    if (NavigationResult(ticket, c, peer) is { } completed) return new(id, Position, ObjectId: completed);
                    if (_skyReview is not { Approved: true, Observe: true, Viewer: { } bound } progress || progress.Code != ticket ||
                        progress.Peer != peer || bound.Instance != c.Instance || bound.Lease != c.Lease || bound.Channel != c.Channel ||
                        bound.Binding != c.Binding || bound.ViewerWindow != c.ViewerWindow)
                        return new(id, Position, ObjectId: "ended");
                    if (progress.LocalLive) progress.Touch(Environment.TickCount64);
                    return new(id, Position, ObjectId: _navigationStop != null ? _navigationStop.IsCancellationRequested ? "releasing" : "executing" :
                        progress.Paused ? "paused" : progress.Sequence is { } sequence ? $"armed:{sequence.Delivered}/{sequence.Count}" : progress.Navigation != null ? "armed" : progress.ReaderPid != 0 ? "video" : progress.Frames ? $"frames:{5 - progress.Remaining}/5" : progress.Preview ? "sharing" : "observing");
                case "sky-review":
                    ExpireSkyReview();
                    // A stale local stop is harmless after automatic expiry or the last poll.
                    if (c.Enabled == false && c.Operation == Guid.Empty && Guid.TryParseExact(c.Target, "N", out var stopCode) &&
                        stopCode != Guid.Empty && _skyReview?.Code != stopCode) return new(id, Position);
                    if (_skyReview is not { Viewer: { } viewer } review || review.Peer != peer || ((review.LocalLive || review.Approved) && c.Enabled != false) ||
                        (c.Enabled == true && (review.Paused || (review.ReaderPid != 0 ? c.Name != $"confirm-video-{review.ReaderPid}" : review.Navigation != null ? c.Name != ReviewedPointer.Confirmation(review.Navigation) : review.Frames ? c.Name != "confirm-five-previews" : review.Preview ? c.Name != "confirm-window-preview" : c.Name != null))) ||
                        c.Operation != Guid.Empty || c.Enabled == null || c.Target != review.Code.ToString("N") ||
                        viewer.Instance != c.Instance || viewer.Lease != c.Lease || viewer.Channel != c.Channel ||
                        viewer.Binding != c.Binding || viewer.ViewerWindow != c.ViewerWindow)
                        return Failure(id, "denied", "sky", "确认已过期或画面已变化。", "请重新检查目标。");
                    if (c.Enabled == true) _skyReview = review with { Approved = true, Sequence = review.Sequence?.Resume(), FrameTicket = review.Frames ? Guid.NewGuid() : Guid.Empty };
                    else EndSkyReview(review.Approved ? "handed_off" : "declined");
                    return new(id, Position);
                case "inspect-agent": return await InspectInstallationAsync(id, c, peer, wait);
                case "repair-agent": return await RepairAgentAsync(id, c, peer);
                case "preflight":
                    return Preflight(id, c);
                case "calendar-rule":
                    try
                    {
                        var doc = _calendar.Read();
                        var slots = LocalCalendar.Rule(doc, c.Scope);
                        return new(id, Position, Calendar: new(c.Scope ?? "daily", slots != null, doc.Revision,
                            slots?.Skip(c.Offset).Take(Protocol.PageSize).Select(ProjectSlot).ToArray() ?? []),
                            More: slots?.Count - c.Offset > Protocol.PageSize);
                    }
                    catch (InvalidOperationException ex)
                    { return Failure(id, "invalid", "calendar-rule", ex.Message, "请检查日期或每周规则。"); }
                case "surface-invite": return ClaimConnection(id, c, peer);
                case "decline-invite":
                    if (_connectionRequest is { } retiring && retiring.Peer == peer && retiring.Review.ToString("N") == c.Target)
                        FinishConnectionRequest("declined");
                    return new(id, Position);
                case "surface-prompt":
                case "desktop-prompt":
                    bool graphics = c.Method == "surface-prompt";
                    if (c.Operation != Guid.Empty || peer <= 0 || _config.WizardPending ||
                        (graphics ? !_allowGraphics || c.Instance == Guid.Empty : _target == null || _window != null))
                        return Failure(id, "denied", "desktop", "目标尚未授权或已有窗口。", "请核对引导、权限和目标。");
                    if (_active.HasValue || _inputOperation.HasValue || _blocked || _maintenance) return Busy(id);
                    if (graphics)
                    {
                        try
                        {
                            var promptTarget = _config.Target(c.Channel, c.Name);
                            if (c.Version != promptTarget.Version || (_surfaces.TryGetValue(c.Instance, out var prepared) &&
                                (prepared.Target != promptTarget || prepared.View.State != "ready")))
                                return Failure(id, "stale", "graphics", "通道或图形进程已改变。", "请重新核对画面。");
                        }
                        catch (InvalidOperationException ex) { return Failure(id, "stale", "graphics", ex.Message, "请刷新工作区。"); }
                    }
                    if (c.Revision != _calendar.Revision || (!graphics && !_desktop.IsCurrent(_target!)))
                        return Failure(id, "stale", "desktop", "日历或远程目标已改变。", "请刷新日历，修改远程目标后需重启后台。");
                    if (_desktopPrompt is { } waiting && waiting.Current(Environment.TickCount64) && waiting.Peer != peer)
                        return Failure(id, "busy", "desktop", "另一界面正在确认目标。", "请在原窗口取消或等待一分钟。");
                    if (graphics && c.Target != null && !InviteMatches(c, peer, false))
                        return Failure(id, "stale", "graphics", "外部连接申请已失效。", "请重新核对申请。");
                    _desktopPrompt = graphics
                        ? new(Guid.NewGuid(), peer, c.Revision, Environment.TickCount64, c.Instance, c.Channel, c.Name, c.Version)
                        : new(Guid.NewGuid(), peer, c.Revision, Environment.TickCount64);
                    if (graphics && c.Target != null) _connectionRequest = _connectionRequest! with { Prompt = _desktopPrompt.Operation };
                    return new(id, Position, ObjectId: _desktopPrompt.Operation.ToString("N"));
                case "dismiss-desktop":
                    if (_desktopPrompt is { } pending && pending.Operation == c.Instance && pending.Peer == peer)
                        _desktopPrompt = null;
                    return new(id, Position);
                case "limit-mcp":
                    if (c.Seconds is not (>= 1 and <= 86400) || McpMode == "off")
                        return Failure(id, "invalid", "mcp", "请核对本次 MCP 访问和剩余时间。", "只能缩短已开启的访问时间。");
                    var lifetime = TimeSpan.FromSeconds(c.Seconds.Value);
                    var deadline = new McpLimit(_clock.GetTimestamp(), lifetime, _clock.GetUtcNow() + lifetime);
                    if (_mcpLimit is { } previousLimit && (deadline.Until >= previousLimit.Until ||
                        _clock.GetElapsedTime(previousLimit.Start, deadline.Start) + lifetime >= previousLimit.Lifetime))
                        return Failure(id, "stale", "mcp", "已有更早的关闭时间。", "请刷新后核对剩余时间。");
                    _mcpLimit = deadline;
                    Changed("mcp-limited", null);
                    return new(id, Position, ObjectId: McpMode);
                case "revoke-mcp":
                    // The pipe epoch scopes this one-way reduction. Never wait for HTTP workers under _gate.
                    if (c.Enabled != false || c.Target is not ("write" or "all"))
                        return Failure(id, "invalid", "mcp", "只能撤销已有授权。", "请选择撤销写权限或关闭访问。");
                    FinishConnectionRequest("revoked");
                    RevokeDelegation();
                    if (_skyReview?.Navigation != null || c.Target == "all" && _skyReview?.LocalLive != true) EndSkyReview("revoked");
                    if (c.Target == "all")
                    {
                        if (McpMode != "off") { McpMode = "off"; Changed("mcp-revoked", null); }
                        StopMcp?.Invoke();
                    }
                    else if (McpMode == "write")
                    {
                        if (_skyReview?.Tool == "workspace_video") EndSkyReview("revoked");
                        McpMode = "read";
                        Changed("mcp-read-only", null);
                    }
                    return new(id, Position, ObjectId: McpMode);
                case "release-manual":
                    if (_manualGrant is { } manual && manual.Matches(c.Target, peer, manual.Window, c.Instance,
                            c.Lease, c.Binding, Environment.TickCount64)) _manualGrant = null;
                    return new(id, Position);
                case "confirm-idle": return ConfirmIdle(id, c, peer);
                case "cancel-shutdown": return CancelShutdown(id, c, peer);
                case "cancel-auto-exit":
                    if (c.Target == null || c != new Command("cancel-auto-exit", Target: c.Target))
                        return Failure(id, "invalid", "exit", "自动退出请求无效。", "请核对批次。");
                    if (_autoExit is not { } pendingExit || _entries[pendingExit.Operation].Run?.Batch != c.Target)
                        return Failure(id, "stale", "exit", "此次自动退出已失效。", "请刷新工作区。");
                    InvalidateIdleObservation(peer, c.Target);
                    CancelAutoExit();
                    return new(id, Position);
                case "changes":
                    if (c.After is not { } cursor || cursor.Epoch != Epoch || cursor.Sequence > _sequence ||
                        cursor.Sequence < _sequence - _tail.Count)
                        return Failure(id, "resync", "subscription", "游标失效。", "请重取完整快照。");
                    return new(id, Position, Changes: _tail.Where(x => x.Sequence > cursor.Sequence).ToArray());
                case "operation":
                    return _entries.TryGetValue(c.Operation, out var record) ? Describe(id, record) :
                        Failure(id, "unknown", "lookup", "没有找到操作记录。", "请核对原操作 ID，不能据此推断未执行。");
                case "acknowledge-interruption":
                    if (_inputOperation.HasValue) return Busy(id);
                    if (!_entries.TryGetValue(c.Operation, out var prior) || c.Enabled != true ||
                        c.Target != prior.Run?.Batch || _active.HasValue || _owner.ActiveBatch != null)
                        return Failure(id, "invalid", "recovery", "记录或批次不匹配。", "请先核实原操作和进程。");
                    if (prior.Intent.Method is "manual-input" or "sky-navigation" or "sky-probe" or "control.live" && _surfaces.ContainsKey(prior.Intent.Instance) ||
                        prior.Intent.Method == "control.live" && (_videoPipe != null || _videoOpening != null || !VideoAvailable() ||
                            prior.Intent.Channel is { } liveChannel && _gpu.ContainsKey(liveChannel)))
                        return Failure(id, "busy", "input", "原输入的释放结果未知。", "请先断开该工作区画面并核实远端按键状态。");
                    if (prior.State == "acknowledged") return new(id, Position, Run: prior.Run);
                    if (!Unresolved(prior)) return Failure(id, "stale", "recovery", "记录无需处置。", "请刷新。");
                    if (prior.Run is { } interrupted && _activity.RecoveryHold(interrupted.Batch) is { } reason)
                        return Failure(id, "busy", "recovery", reason, "保留维护状态，核实后重试。", true);
                    // Never manufacture a successful settlement, retry the write, or free a calendar claim.
                    var acknowledged = prior with { State = "acknowledged",
                        Run = prior.Run == null ? null : Interrupted(prior.Run) with { State = "acknowledged", Finished = null,
                            ExitCode = null, Reason = "已人工核实中断，原结果未知。" },
                        Error = new Fault("interrupted", "recovery", "原操作结果未知，已人工核实。", "请检查工作区当前数据。") };
                    Workspace.Save(_holdPath, c.Operation);
                    Save(acknowledged);
                    _recoveryWarnings.Remove(c.Operation);
                    _blocked = FirstUnresolved.HasValue;
                    _warning = _blocked ? "仍有待核实记录。" : null;
                    _maintenance = true;
                    Changed("acknowledged", c.Operation.ToString("N"));
                    return new(id, Position, Run: acknowledged.Run);
                case "findings": case "release-findings":
                    if (c.Lease == Guid.Empty || c.Target == null || !Guid.TryParseExact(c.Target, "N", out _))
                        return Failure(id, "invalid", "history", "缺少批次或查看编号。", "请重新打开运行记录。");
                    if (c.Method == "release-findings")
                    {
                        _findings.Release(c.Target, peer, c.Lease);
                        return new(id, Position);
                    }
                    var historyRun = Runs.FirstOrDefault(r => r.Batch == c.Target);
                    if (historyRun == null) return Failure(id, "unknown", "history", "批次不存在。", "请刷新历史。");
                    if (historyRun.Finished == null || _maintenance || _blocked) return Busy(id);
                    var findings = _findings.Read(c.Target, peer, c.Lease, _activity.Panel.Read(c.Target));
                    return new(id, Position, Findings: findings with { Rows = findings.Rows.Reverse().Skip(c.Offset).Take(Protocol.PageSize).ToArray() },
                        ObjectId: c.Target, More: findings.Rows.Length - c.Offset > Protocol.PageSize);
                case "shots": case "shot-part":
                    if (_agent?.AllowShots != true) return Failure(id, "denied", "shots", "本次后台未授权异常截图。", "请核对启动授权。");
                    var shotRun = Runs.FirstOrDefault(r => r.Batch == c.Target);
                    if (shotRun?.Finished == null || _maintenance || _blocked) return Busy(id);
                    if (c.Method == "shots") return new(id, Position, Shots: WorkspaceShots.List(_workspace, shotRun).ToArray());
                    var shotCommand = shotRun.Channels?.SingleOrDefault(ch => ch.Channel == c.Channel)?.CommandId;
                    if (shotCommand == null || c.Name is not ("before_kill" or "after_kill" or "log_error"))
                        return Failure(id, "invalid", "shots", "选中的截图来源无效。", "请重新选择批次和通道。");
                    try { return new(id, Position, ImageChunk: WorkspaceShots.Read(_workspace, shotCommand, c.Name, c.Offset)); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                    { return Failure(id, "stale", "shots", "图片已改变或无法读取。", "请刷新并检查工作区权限。"); }
                case "script-lines":
                    var sourceRun = c.Target == null ? Runs.FirstOrDefault() : Runs.FirstOrDefault(r => r.Batch == c.Target);
                    if (sourceRun == null && c.Target != null) return Failure(id, "unknown", "script-lines", "批次不存在。", "请核对批次。");
                    var lines = sourceRun == null ? Array.Empty<ScriptLine>() : _activity.Panel.Read(sourceRun.Batch);
                    return new(id, Position, Lines: lines.Reverse().Skip(c.Offset).Take(Protocol.PageSize).ToArray(),
                        More: lines.Length - c.Offset > Protocol.PageSize, ObjectId: sourceRun?.Batch);
                case "stats-page": case "activity":
                    var selected = c.Target == null ? Runs.FirstOrDefault() : Runs.FirstOrDefault(r => r.Batch == c.Target);
                    if (selected == null && c.Target != null) return Failure(id, "unknown", "activity", "批次不存在。", "请核对批次。");
                    var stats = c.Method == "stats-page";
                    var rows = selected == null ? Array.Empty<ActivityRow>() : stats ? _activity.ReadStats(selected.Batch) : _activity.Read(selected.Batch);
                    // Stats are append-only within a batch, so earlier pages remain stable during execution.
                    return new(id, Position, Activity: (stats ? rows.AsEnumerable() : rows.Reverse()).Skip(c.Offset).Take(Protocol.PageSize)
                        .Select(a => new ActivityInfo(a.Channel, a.Index, a.Name, a.State, a.At, a.DurationMs, a.ExitCode, a.Child)).ToArray(),
                        More: rows.Length - c.Offset > Protocol.PageSize, ObjectId: selected?.Batch, Run: selected);
                case "totals":
                    var totals = Runs.SelectMany(r => (r.Channels ?? [new ChannelRun(r.Channel, r.Claim, r.CommandId, r.Generation,
                        r.State, r.ExitCode, r.Reason, r.Finished)]).Select(c => (Channel: c, r.Started)))
                        .Where(t => t.Channel.State != "running").GroupBy(t => t.Channel.Channel, StringComparer.Ordinal)
                        .OrderBy(g => g.Key, StringComparer.Ordinal).Skip(c.Offset).Take(Protocol.PageSize + 1)
                        .Select(g => new ChannelTotals(g.Key, g.Count(t => t.Channel.State == "completed"),
                            g.Count(t => t.Channel.State is "timeout" or "failed"), g.Count(t => t.Channel.State == "stopped"),
                            g.Count(t => t.Channel.State is "uncertain" or "acknowledged"),
                            g.Sum(t => t.Channel.Finished is { } end ? Math.Max(0L, (long)(end - t.Started).TotalMilliseconds) : 0L))).ToArray();
                    return new(id, Position, Totals: totals.Take(Protocol.PageSize).ToArray(), More: totals.Length > Protocol.PageSize);
                case "history":
                    var page = Runs.Skip(c.Offset).Take(Protocol.PageSize + 1).ToArray();
                    return new(id, Position, History: page.Take(Protocol.PageSize).ToArray(), More: page.Length > Protocol.PageSize);
                case "diagnostics":
                    var operations = _entries.Values.OrderByDescending(Unresolved).ThenBy(e => e.Intent.Operation)
                        .Skip(c.Offset).Take(Protocol.PageSize + 1).ToArray();
                    return new(id, Position, Operations: operations.Take(Protocol.PageSize).Select(e =>
                        new OperationInfo(e.Intent.Operation, e.Intent.Method, Unresolved(e) ? "uncertain" : e.State,
                            e.Run?.Batch, e.Error?.Code)).ToArray(), More: operations.Length > Protocol.PageSize);
                case "notices":
                    return HistoryNotices(id);
                case "history-folder":
                    return HistoryFolder(id, c);
                case "legacy-stats":
                    return LegacyHistoryPage(id, c);
                case "preview-removal":
                    try
                    {
                        var calendar = _calendar.Read();
                        var removal = _config.Preview(c.Channel, calendar, Today);
                        return new(id, Position, Removal: new(_config.Version, calendar.Revision, removal.Id,
                            removal.Name, removal.References, removal.EnabledToday, removal.Targets));
                    }
                    catch (InvalidOperationException ex)
                    { return Failure(id, "invalid", "preview-removal", ex.Message, "请核对通道和配置。"); }
                case "preview-import":
                    try
                    {
                        var preview = _calendar.PreviewImport();
                        return new(id, Position, Preview: new(preview.Digest, preview.Tasks, preview.Slots, preview.Channels, _config.Version));
                    }
                    catch (InvalidOperationException ex)
                    { return Failure(id, "invalid-import", "preview", ex.Message, "请核对工作区内的 import.v2.json。"); }
                case "catalog":
                    var found = WorkspacePackages.Catalog(c.Name);
                    return new(id, Position, Catalog: found.Skip(c.Offset).Take(Protocol.PageSize).ToArray(), More: found.Length - c.Offset > Protocol.PageSize);
                case "package-cancel":
                    if (!_packages.Busy || c.Enabled != true || _packages.View?.Operation != c.Instance) return Busy(id);
                    _packages.Cancel(c.Instance);
                    return new(id, Position, Package: _packages.View);
                case "update-download": case "update-check": case "package-inspect": case "package-check": case "package-install":
                    return Write(id, c, false, peer);
                case "read-task-paths":
                    try { return new(id, Position, Paths: _calendar.Paths(c)); }
                    catch (InvalidOperationException ex) { return Failure(id, "stale", "paths", ex.Message, "请刷新并重新选择通道。"); }
                case "preview-replay": case "grant-replay":
                    if (WebInputFrozen) return Busy(id);
                    if ((string.IsNullOrEmpty(c.Channel) ? !_workspace.AllowReplay || !_allowLocal : !_workspace.AllowAgentReplay || _agent == null) || peer <= 0 || _config.WizardPending || c.Operation != Guid.Empty)
                        return Failure(id, "denied", "replay", "未授权对应的本机或通道回放。", "请核对工作区后台启动选项。");
                    if (_maintenance || _blocked || _active.HasValue || _packages.Busy || _inputOperation.HasValue) return Busy(id);
                    if (_readingReplay && !(c.Method == "grant-replay" && c.Enabled == false)) return Busy(id);
                    async Task ReadReplayAsync(Action read)
                    {
                        var version = _config.Version;
                        _readingReplay = true;
                        _gate.Release();
                        try { await Task.Run(read, wait); }
                        finally { await _gate.WaitAsync(); _readingReplay = false; }
                        wait.ThrowIfCancellationRequested();
                        if (ShuttingDown || _maintenance || _blocked || _active.HasValue || _packages.Busy ||
                            _inputOperation.HasValue || _repairOperation.HasValue || _config.WizardPending || version != _config.Version)
                            throw new InvalidOperationException("后台状态已改变，请重新核对回放。");
                        _config.CheckCurrent();
                    }
                    try
                    {
                        var replayView = await _calendar.ReplayAsync(c, peer, ReadReplayAsync);
                        return new(id, Position, Arguments: replayView);
                    }
                    catch (InvalidOperationException error) { return Failure(id, "invalid", "replay", error.Message, string.IsNullOrEmpty(c.Channel)
                        ? "请重新检查回放文件。" : "请核对通道、工作区代理和回放文件后重新授权。"); }
                case "read-arguments": case "grant-arguments":
                    try
                    {
                        var grant = c.Method == "grant-arguments";
                        if (grant && c.Enabled == true && _config.WizardPending)
                            return Failure(id, "setup-required", "arguments", "工作区引导未完成。", "请先核对工作区授权。");
                        if (grant && (_maintenance || _blocked || _active != null || _packages.Busy)) return Busy(id);
                        if (grant && c.Enabled == true && (c.Channel == "" ? !_allowLocal : _agent == null))
                            return Failure(id, "denied", "arguments", "此实例未授权该执行环境。", "请重新核对启动权限。");
                        var arguments = _calendar.Arguments(c, grant);
                        if (grant) Changed("arguments-grant", c.Target);
                        return new(id, Position, Arguments: arguments);
                    }
                    catch (InvalidOperationException ex) { return Failure(id, "invalid", "arguments", ex.Message, "请核对脚本和启动参数。"); }
                case "scripts":
                    Workspace.CheckPath(_workspace.Scripts);
                    var files = _workspace.Programs().Order(StringComparer.OrdinalIgnoreCase).Skip(c.Offset).Take(Protocol.PageSize + 1).ToArray();
                    return new(id, Position, Scripts: files.Take(Protocol.PageSize).ToArray(), More: files.Length > Protocol.PageSize);
                case "prepare-shutdown": case "resume": case "shutdown":
                    if (c.Method != "resume" && ShutdownPending) return Busy(id);
                    if (c.Method == "prepare-shutdown" && _webInput?.Occupied == true &&
                        (!await _webInput.TakeOverLockedAsync() || wait.IsCancellationRequested || ShuttingDown)) return Busy(id);
                    if (_inputOperation.HasValue || _packages.Busy || (_owner.ActiveBatch != null && c.Method != "resume") || (_blocked && c.Method == "resume")) return Busy(id);
                    if (c.Method != "resume" && !CanRequestExit(peer)) return Busy(id);
                    if (c.Method == "shutdown" && !_maintenance)
                        return Failure(id, "prepare-first", "shutdown", "请先进入维护状态。", "先发送 prepare-shutdown。");
                    if (c.Method == "resume") File.Delete(_holdPath);
                    CancelAutoExit();
                    _maintenance = c.Method != "resume";
                    ShuttingDown = c.Method == "shutdown";
                    Changed(c.Method, null);
                    return new(id, Position);
                case "pause-run": case "resume-run":
                    return await PauseRunAsync(id, c, wait);
                case "stop-script":
                    if (c.Target == null || string.IsNullOrEmpty(c.Channel) || string.IsNullOrEmpty(c.Name) || c.Enabled != true ||
                        _agent?.All.FirstOrDefault(a => a.Channel == c.Channel) is not { } endpoint ||
                        !_owner.StopScript(c.Target, c.Channel, c.Name, endpoint.CanStopScript))
                        return Failure(id, "stale", "stop", "当前命令已变化或代理不支持仅停脚本。", "请刷新并确认使用 Rust 3.2.29 或更新的代理。");
                    Changed("script-stop-requested", c.Target);
                    return new(id, Position, ObjectId: c.Target);
                case "stop":
                    if (c.Target == null || !_owner.Stop(c.Target, c.Channel))
                        return Failure(id, "stale", "stop", "该批次或通道未运行。", "请刷新后核对批次。");
                    Changed("stop-requested", c.Target);
                    return new(id, Position, ObjectId: c.Target);
                case "surface-mount": case "surface-renew": case "surface-unmount": case "surface-close": case "surface-released": case "surface-observe": case "surface-mute":
                    if (c.Method is "surface-close" or "surface-unmount" && _webInput?.Holds(c.Instance) == true &&
                        (c.Channel == null || !_surfaces.TryGetValue(c.Instance, out var held) || held.Target.Channel != c.Channel ||
                         (c.Method == "surface-close" ? c.Enabled != true || c.Target != null && !InviteMatches(c, peer, true) :
                             _viewers.GetValueOrDefault(c.Instance) != peer || !held.Owns(c.Lease)) ||
                         !await _webInput.TakeOverLockedAsync() || wait.IsCancellationRequested || ShuttingDown ||
                         _surfaces.GetValueOrDefault(c.Instance) != held)) return Busy(id);
                    var surfaceReply = SurfaceControl(id, c, peer);
                    if (_skyReview is { LocalLive: true } live && live.Viewer?.Instance == c.Instance) ExpireSkyReview();
                    return surfaceReply;
                case "surface-prepare": case "surface-connect":
                case "complete-wizard": case "profile": case "configure-channel": case "channel-target": case "remove-channel": case "open-desktop":
                case "copy-slot": case "copy-task": case "edit-wait":
                case "append-wait": case "toggle-entry": case "save-child": case "save-replay": case "delete-child": case "move-child": case "timeout": case "replace-monitor-keep": case "replace-monitor": case "wait-mode": case "wait-keep-game": case "task-stall": case "task-game": case "remove-watchdog": case "task-picture": case "task-paths": case "task-log": case "arguments":
                case "rest-day": case "reset-rule": case "append-entry": case "move-entry": case "remove-entry": case "toggle-queue": case "queue-finish":
                case "undo": case "archive-task": case "delete-task": case "delete-slot": case "import-calendar": case "retime-slot": case "move-slot":
                case "create-entry": case "save-task": case "save-slot": case "automatic": case "settings": case "read-notice": case "start":
                    return Write(id, c, false, peer);
                default: return Failure(id, "unsupported", "request", "不支持此操作。", "请检查后端能力。");
            }
        }
        finally { _gate.Release(); }
    }
    private static SlotInfo ProjectSlot(Yomori.Models.CalendarSlot slot) => new(slot.Id, slot.Time,
        slot.Queues.SelectMany(q => q.Entries).Select(e => e.TaskId).ToArray(), slot.Queues.Select(q => q.ChannelId).ToArray(),
        slot.Queues.Select(q => new QueueInfo(q.ChannelId, q.Enabled, q.Entries.Select(e => e.TaskId).ToArray(),
            q.Entries.Select(e => e.TaskId.Length == 0 ? e.WaitSeconds : 0).ToArray(), q.Entries.Select(e => e.Enabled).ToArray(),
            q.Entries.Select(e => e.TaskId.Length == 0 && e.WaitTiming == "before_connect").ToArray(), q.Finish)).ToArray());
    private Reply Project(Guid id, int offset, bool desktopAdaptations = false)
    {
        var doc = _calendar.Read();
        var now = _clock.GetLocalNow();
        var slots = doc.Resolve(DateOnly.FromDateTime(now.DateTime));
        var agents = _agent?.All.Select(InspectAgent).ToArray() ?? [];
        var first = agents.FirstOrDefault();
        var tasks = doc.Library.Where(t => !t.Archived).ToList();
        var archived = doc.Library.Where(t => t.Archived).ToList();
        var activeRun = ProjectActiveRun();
        var view = new Snapshot(Position, doc.Revision, doc.CalendarMode, _settings,
            tasks.Skip(offset).Take(Protocol.PageSize).Select(t => new TaskInfo(t.Id, t.Task.Name, t.Task.Enabled,
                t.Version, _workspace.ProgramKey(t.Task.ScriptPath), t.Task.Subtasks.Select(child =>
                    new ChildInfo(child.Id, child.Name, child.Enabled, child.Kind, child.DelaySeconds,
                        child.Kind == "gui_click" ? Path.GetFileName(child.ProfilePath) : _workspace.ProgramKey(child.ScriptPath),
                        child.Kind == "gui_click" ? child.Locator : null)).ToArray(),
                t.Task.TimeoutMinutes, t.Task.ExternalLogActive ? _workspace.LogKey(t.Task.ExternalLogPath) : null,
                new LogSettings(t.Task.ExternalLogEncoding, t.Task.ExternalLogView, t.Task.ExternalLogKeywordsText,
                    t.Task.ExternalLogFollowTail), t.Task.TimeoutAction, t.Task.WaitMode,
                t.Task.WaitMode == Yomori.Models.WaitModes.ProcessName ? Path.GetFileName(t.Task.WaitProcessName) : null,
                t.Task.WaitMode is Yomori.Models.WaitModes.WindowTitle or Yomori.Models.WaitModes.CmdlineKeyword ? t.Task.WaitProcessName : null,
                t.Task.CloseGameOnScriptExit, t.Task.PreviewStallEnabled, t.Task.PreviewStallForceStop,
                t.Task.PreviewStallSeconds, t.Task.EnableWatchdog, t.Task.WindowKeywords.Count, t.Task.ProcessKeywords.Count,
                t.Task.WindowProcessKeyword != null)).ToArray(),
            slots.Skip(offset).Take(Protocol.PageSize).Select(ProjectSlot).ToArray(),
            activeRun, Runs.FirstOrDefault(), _inbox.Center.UnreadCount,
            _maintenance, RecoveryWarning ?? PlanWarningText() ?? (_allowLocal || HasActivePlanApproval ? null : "未授权运行本机程序。"), FirstUnresolved, _allowLocal,
            TrayInstalled, _calendar.LastEdit(doc.Revision), first?.Channel, first?.Online == true, Desktop,
            agents, now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            new(_config.Version, _config.Theme, _config.Local, _config.ChannelNotices, _config.Migrated,
                _config.Channels().Select(c => new ProfileChannel(c.Id, c.Name, c.Enabled, c.Credential, c.Host, c.Account, c.Width, c.Height, c.InputLocked, c.AgentPort)).ToArray(), _config.TaskNotices, _config.AnalyzeLogs, _config.ModelInstalled, _config.UpdateChannel, _config.ScriptMirror,
                new(_config.Startup.Status(), _config.WizardPending, _config.UploadChoice, false, McpMode, Environment.ProcessId,
                    _started, _entries.Values.Count(Unresolved), _surfaces.Values.Sum(s => s.View.Viewers), _agent != null, DesktopAllowed, McpMode == "off" ? null : _mcpLimit?.Until,
                    _workspace.AllowReplay, _agent?.AllowRepair == true, _agent?.AllowAutoConnect == true,
                    _agent?.AllowFinish == true, _agent?.AllowShots == true, _workspace.AllowAgentReplay), _config.AnalyzeHistory, _config.AutoExit, _config.SkyPreferences, Window: _config.Window,
                    Preferences: _config.Preferences with { ListeningMcpPort = McpMode == "off" ? null : ListeningMcpPort }),
            _surfaces.Values.Select(PictureView).ToArray(), _allowGraphics, _packages.View, AllowInput,
            _autoExit is { } pending ? _entries[pending.Operation].Run?.Batch : null, doc.EffectiveScope(DateOnly.FromDateTime(now.DateTime)),
            archived.Skip(offset).Take(Protocol.PageSize).Select(t => new ArchivedTask(t.Id, t.Task.Name)).ToArray(),
            ShutdownBatch: _shutdown?.Batch, ShutdownSeconds: _shutdownSeconds,
            Adaptations: desktopAdaptations ? _adaptations : null);
        return new(id, Position, Snapshot: view, More: Math.Max(archived.Count, Math.Max(tasks.Count, slots.Count)) - offset > Protocol.PageSize);
    }
    private Reply Busy(Guid id) => Failure(id, "busy", "admission", "当前有任务或处于维护状态。", "请先核对当前批次及维护状态。");
    private Reply Write(Guid id, Command c, bool automatic, int peer = 0, WebAdmission? web = null,
        Func<bool>? editCurrent = null)
    {
        bool videoEdit = c is { Method: "profile", Target: "mcp_window_video_enabled" or "video-fps" };
        if (videoEdit && (automatic || web != null || !ValidMcpVideoEdit(c, peer)))
            return Failure(id, "denied", "settings", "无法确认窗口视频偏好请求。", "请在配套设置页重新核对。");
        if (c is { Method: "profile", Target: "settings-import" } &&
            (automatic || web != null || !IsTaskEditorPeer(peer) || c.Name is not { Length: 64 } ||
             !c.Name.All(char.IsAsciiHexDigitUpper) || c != new Command("profile", c.Operation, c.Revision,
                 "settings-import", c.Name, Version: c.Version)))
            return Failure(id, "denied", "settings", "偏好导入未获确认。", "请从设置页重新核对备份。");
        if (c is { Method: "profile", Target: "sky-profile" } &&
            (web != null || automatic || !ValidSkyProfileEdit(c, peer)))
            return Failure(id, "denied", "sky", "无法确认窗口配置请求。", "请在原窗口重新核对。");
        if (c.Operation == Guid.Empty) return Failure(id, "missing-operation", "admission", "缺少操作 ID。", "请为本次意图生成唯一 ID。");
        var intent = c.Method == "arguments" || c is { Method: "profile", Target: "sky-device" or "sky-profile" or "window-layout" or "update-proxy-url" } ? c with { Name = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(c.Name ?? ""))) } : c;
        if (c.Method == "task-edit" || c.TaskEdit != null)
        {
            if (automatic || web != null || !TaskEditorWire.ValidEnvelope(c) || !IsTaskEditorPeer(peer))
                return Failure(id, "denied", "task-editor", "不允许提交此编辑。", "请从原窗口重新打开。");
            intent = TaskEditorWire.Journal(c);
        }
        if (c.Method == "wait-mode" && c.Name is "window_title" or "cmdline_keyword" && c.Executable != null)
            intent = c with { Executable = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(c.Executable))) };
        if (c.Method == "channel-target")
        {
            if (c.Target != null || c.Endpoint == null || c.Enabled != true)
                return Failure(id, "denied", "channel", "尚未确认目标。", "请重新核对主机与账户。");
            // Keep the operation comparable across restarts without duplicating account details in the journal.
            intent = c with { Endpoint = null, Target = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(c.Endpoint))) };
        }
        if (c.Method == "complete-wizard" && (automatic || web != null ||
            (c.Instance == Guid.Empty ? !PairedControl(peer) : !IsTaskEditorPeer(peer))))
            return Failure(id, "denied", "wizard", "无法核实发起引导确认的程序。", "请从配套程序重新确认。");
        if (_entries.TryGetValue(c.Operation, out var prior))
            return prior.Intent == intent ? Describe(id, prior) : Failure(id, "conflict", "admission", "操作 ID 与原参数冲突。", "请先查询原操作。");
        if (c is { Method: "profile", Target: "mcp-port" } && McpMode != "off")
            return Failure(id, "busy", "settings", "当前 MCP 仍在监听。", "请先关闭本次接入再修改端口。");
        if (c.Method == "complete-wizard" && !CanCompleteWizard(c, peer))
            return Failure(id, "stale", "wizard", "后台或初始化检查结果已变化。", "请在原窗口重新检测。");
        if (c.Method == "start" && WebInputFrozen) return Busy(id);
        if (_powerRequest != null) return Busy(id);
        if (_repairOperation.HasValue || _inputOperation.HasValue || _maintenance || _blocked || (_active != null && c.Method != "read-notice")) return Busy(id);
        if (_packages.Busy && c.Method == "task-edit") return Busy(id);
        if (_packages.Busy && c.Method is "profile" or "configure-channel" or "channel-target" or "remove-channel" or "package-inspect" or "package-check" or "package-install" or "update-check" or "update-download") return Busy(id);
        if (c.Method is "package-inspect" or "package-check" or "package-install" or "update-check" or "update-download" && (c.Version != _config.Version || c.Enabled != true))
            return Failure(id, "denied", "package", "配置已改变或操作尚未确认。", "请刷新并核对项目。");
        if (c.Method == "open-desktop" && (_target == null || _window != null || c.Enabled != true))
            return Failure(id, "denied", "desktop", "目标未授权或已有窗口。", "请核对目标和客户端状态。");
        if (c.Method == "start" && !_allowLocal && _agent == null && !AllowsScheduledStart(c, automatic))
            return Failure(id, "denied", "preflight", automatic ? _planWarning ?? _warning ?? PlanDisabled : "此实例禁止手动启动程序。",
                "请核对设置中的程序和计划授权。");
        if (c.Method == "open-desktop" || (c.Method == "surface-connect" && _allowGraphics && c.Enabled == true))
        {
            if (_connectionRequest?.Prompt == c.Operation) CheckInvitation();
            if (_desktopPrompt is not { } prompt || (c.Method == "open-desktop"
                ? !prompt.Matches(c.Operation, peer, c.Revision, Environment.TickCount64)
                : c.Instance == Guid.Empty || !prompt.Matches(c.Operation, peer, c.Revision, Environment.TickCount64,
                    c.Instance, c.Channel, c.Name, c.Version)))
                return Failure(id, "stale", "desktop", "远程桌面确认已失效。", "请在原界面重新核对目标。");
            _desktopPrompt = null;
        }
        if (c.Method is "surface-prepare" or "surface-connect" && (!_allowGraphics || c.Enabled != true))
            return Failure(id, "denied", "graphics", "独立图形宿主未获授权。", "请核对工作区和图形授权。");
        if (c.Method is "configure-channel" or "channel-target" or "remove-channel" && _surfaces.Values.Any(s => s.Target.Channel == c.Channel)) return Busy(id);
        if (_config.WizardPending && (c.Method is "start" or "surface-prepare" or "surface-connect" or "open-desktop" or "package-install" or "update-download" ||
            c.Method == "automatic" && c.Enabled == true))
            return Failure(id, "setup-required", "admission", "工作区尚未完成引导。", "请先在界面核对工作区权限、隐私和自动运行状态。");
        if ((c.Method is "create-entry" or "complete-wizard" or "profile" or "configure-channel" or "channel-target" or "remove-channel" or "surface-prepare" or "surface-connect" ||
            (c.Method is "start" or "toggle-queue" or "move-entry") && c.Version != null) && c.Version != _config.Version)
            return Failure(id, "revision", "profile", "工作区设置已经改变。", "请刷新后再操作。");
        long revision = c.Method == "settings" ? _settings.Revision : _calendar.Revision;
        if (c.Method != "read-notice" && c.Revision != revision)
            return Failure(id, "revision", "admission", "数据已改变，草稿未覆盖。", "请重新获取当前修订。") with { Revision = revision };
        if (c.ExpectedDay != null)
        {
            var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
            if (c.ExpectedDay != today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ||
                c.Version != _config.Version || c.Scope != _calendar.Read().EffectiveScope(today))
                return Failure(id, "revision", "calendar", "今天的日期、规则或通道已改变。", "请重新核对今日安排。");
        }
        var entry = new Entry(intent, "pending");
        try { Save(entry); } // Must be durable before any side effect.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(id, "storage", "journal", "无法写入操作记录，未执行。", "检查磁盘和工作区权限。");
        }
        try
        {
            CancelPostRunActions();
            string? key = c.Target;
            switch (c.Method)
            {
                case "update-download": case "update-check": case "package-inspect": case "package-check": case "package-install":
                    _packages.Start(c, !_allowLocal && _agent == null && !_planResources);
                    entry = entry with { State = "transferring", ObjectId = c.Operation.ToString("N"), Package = _packages.View };
                    Save(entry);
                    Changed("package", entry.ObjectId);
                    return Describe(id, entry);
                case "surface-prepare": case "surface-connect":
                    key = StartSurface(c);
                    if (c.Method == "surface-connect" && _connectionRequest?.Prompt == c.Operation)
                        FinishConnectionRequest("connect_requested");
                    break;
                case "open-desktop":
                    _window = _desktop.Open(c.Operation, _target!);
                    entry = entry with { Desktop = _window, State = "desktop-open", ObjectId = c.Operation.ToString("N") };
                    Save(entry);
                    Changed("desktop-open", entry.ObjectId);
                    return Describe(id, entry);
                case "task-edit":
                    key = _calendar.ApplyTaskEdit(c, Today);
                    break;
                case "create-entry": case "save-task": case "save-slot": case "automatic": case "undo":
                case "copy-slot": case "copy-task": case "edit-wait":
                case "append-wait": case "toggle-entry": case "save-child": case "save-replay": case "delete-child": case "move-child": case "timeout": case "replace-monitor-keep": case "replace-monitor": case "wait-mode": case "wait-keep-game": case "task-stall": case "task-game": case "remove-watchdog": case "task-picture": case "task-paths": case "task-log": case "arguments":
                case "rest-day": case "reset-rule": case "append-entry": case "move-entry": case "remove-entry": case "toggle-queue": case "queue-finish":
                case "archive-task": case "delete-task": case "delete-slot": case "import-calendar": case "retime-slot": case "move-slot":
                    if (c.Method == "task-stall" && (string.IsNullOrEmpty(c.Channel) || c.Binding == Guid.Empty ||
                        !_surfaces.TryGetValue(c.Instance, out var observed) || observed.Observation != c.Binding ||
                        StallSession(c.Channel) != observed))
                        throw new InvalidOperationException("请核对当前通道的后台画面监测和输入状态。");
                    if (c.Method is "task-game" or "task-stall" && (_config.WizardPending || c.Channel == null ||
                        (c.Channel == "" ? !_allowLocal || c.CleanupGeneration != null : _agent == null) ||
                        McpMode == "write" || c.Child != null || _packages.Busy))
                        throw new InvalidOperationException("请完成引导、开启对应执行权限并关闭外部写入，核对脚本和会话后重试。");
                    if (c.Method == "create-entry" && c.Channel == null)
                        throw new InvalidOperationException("请明确选择目标通道。");
                    key = _calendar.Edit(c.Operation, revision, c.Method, c.Target, c.Name, c.Executable, c.Time, c.Enabled,
                        c.Channel ?? "", c.Scope, c.FromChannel, c.Index, c.Destination, c.Seconds, c.Child, c.LogOptions, c.Version, c.FinishGeneration, c.CleanupGeneration, c.Binding, editCurrent);
                    break;
                case "complete-wizard":
                    if (c.Enabled != true || c.Name != (_calendar.Read().CalendarMode ? "automatic" : "manual"))
                        throw new InvalidOperationException("请明确确认当前日历自动运行状态。");
                    _config.CompleteWizard(_clock.GetUtcNow());
                    break;
                case "profile":
                    // A failed save must not revive a previous approval or an in-flight open.
                    if (videoEdit && _skyReview?.Tool == "workspace_video") EndSkyReview("revoked");
                    _config.Edit(c.Operation, c.Target, c.Name, c.Enabled);
                    if (c.Target?.StartsWith("sky-", StringComparison.Ordinal) == true)
                    {
                        if (!MayDelegate) RevokeDelegation();
                        ExpireSkyReview();
                        CheckInvitation();
                    }
                    break;
                case "channel-target":
                    key = _config.SaveChannelTarget(c.Channel, c.Name, c.Endpoint!);
                    _calendar.RevokeChannelGrants(key);
                    break;
                case "configure-channel":
                    _config.ConfigureChannel(c.Channel, c.Name, c.Target, c.Enabled);
                    key = c.Channel;
                    break;
                case "remove-channel":
                    if (c.Enabled != true) throw new InvalidOperationException("请先核对删除影响。");
                    _calendar.RemoveConfiguredChannel(revision, c.Channel, c.Target, Today);
                    key = c.Channel;
                    break;
                case "settings":
                    var settings = new Settings(checked(revision + 1), c.Enabled ?? throw new InvalidOperationException("缺少开关值。"));
                    Workspace.Save(_settingsPath, settings);
                    _settings = settings;
                    break;
                case "read-notice":
                    ApplyHistoryNotice(c);
                    break;
                case "start":
                    _desktopPrompt = null;
                    _manualGrant = null;
                    EndSkyReview("revoked");
                    var batch = Guid.NewGuid().ToString("N");
                    void Guard(IReadOnlyList<Work> plans, bool bound)
                    {
                        if (web == null || CheckWebLaunch(web, c.Operation, batch, plans, bound)) return;
                        // The owner has not scheduled any executor. The exact claims were released.
                        entry = new Entry(intent, "pending");
                        throw new InvalidOperationException("任务授权或运行计划已改变。");
                    }
                    var powerGrant = ShutdownAuthorization(c.Operation, automatic, web != null, peer);
                    _owner.Start(batch, c.Target ?? "", revision, automatic, plans =>
                    {
                        Guard(plans, bound: false);
                        var work = plans[0];
                        var channels = plans.Select(w => new ChannelRun(w.Channel, w.Claim, w.Command, w.Generation, "running")).ToArray();
                        entry = entry with { Run = new(c.Operation, batch, work.Slot, "running", _clock.GetUtcNow(), Claim: plans.Count == 1 ? work.Claim : null,
                            Channel: plans.Count == 1 ? work.Channel : "", CommandId: plans.Count == 1 ? work.Command : null,
                            Generation: plans.Count == 1 ? work.Generation : null, Channels: channels),
                            State = "running", ObjectId = batch, Revision = revision };
                        Save(entry);
                    }, (b, result) => _ = FinishAsync(b, result), c.Channel, c.Scope, c.Name,
                        web == null ? null : plans => Guard(plans, bound: true));
                    _active = c.Operation;
                    _shutdownAuthorization = powerGrant;
                    Changed("started", batch);
                    return Describe(id, entry);
            }
            entry = entry with { State = "completed", ObjectId = key, Revision = c.Method == "settings" ? _settings.Revision : _calendar.Revision };
            Save(entry);
            Changed(c.Method, key);
            return Describe(id, entry);
        }
        catch (InvalidOperationException error) when (entry.Run == null)
        {
            entry = entry with { State = "rejected", Error = new Fault("rejected", c.Method, error.Message, "请检查目标、日历和能力后重试。") };
            Save(entry);
            return Describe(id, entry);
        }
        catch
        {
            Block();
            return Failure(id, "uncertain", c.Method, "操作中断，结果待核实。", "请先查询原操作。", true);
        }
    }
    private static int Severity(ChannelRun channel) => channel.State switch
    {
        "completed" => 0, "stopped" => 1, "timeout" => 2, "failed" => 3, _ => 4
    };
    private async Task<bool> ResumeAsync(Work work, CancellationToken stop)
    {
        await _gate.WaitAsync(stop);
        try { return _owner.ActiveBatch == work.Batch && _calendar.CanResume(work, Today); }
        finally { _gate.Release(); }
    }
    private async Task FinishAsync(Work work, Completion result)
    {
        await _gate.WaitAsync();
        try
        {
            if (_active is not Guid operation || !_owner.Settle(work, result, out var final)) return;
            var entry = _entries[operation];
            var now = _clock.GetUtcNow();
            var channels = entry.Run!.Channels!.Select(c => c.Channel == work.Channel && c.Claim == work.Claim
                ? c with { State = result.State, Finished = now, ExitCode = result.ExitCode, Reason = result.Reason } : c).ToArray();
            var run = entry.Run with { Channels = channels };
            DrainTasks();
            if (!final)
            {
                Save(entry with { Run = run });
                Changed("channel-settled", work.Channel);
                if (_config.ChannelNotices) _inbox.ChannelCompleted(work.Batch, work.Channel, result);
                return;
            }
            _active = null;
            if (channels.Any(c => c.State == "running")) throw new InvalidDataException("通道结果缺失。");
            var worst = channels.MaxBy(Severity)!;
            run = run with { State = worst.State, Finished = now, ExitCode = worst.ExitCode, Reason = worst.Reason };
            Save(entry with { Run = run, State = run.State });
            if (run.State == "uncertain") Block();
            Changed("settled", work.Batch);
            if (_config.ChannelNotices) _inbox.ChannelCompleted(work.Batch, work.Channel, result);
            if (_settings.Notifications) _inbox.Completed(work.Batch, new(run.State, run.ExitCode, run.Reason));
            if (!_planResources && _config.AutoExit && run.State == "completed" && _surfaces.Count == 0 && _window == null)
                _autoExit = (operation, _clock.GetTimestamp());
            BeginShutdownCountdown(run);
        }
        catch (Exception) { Block(); }
        finally { _gate.Release(); }
    }
    internal async Task TickAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_mcpMode != "off" && McpExpired)
            {
                McpMode = "off";
                RevokeDelegation();
                if (_skyReview?.LocalLive != true) EndSkyReview("expired");
                Changed("mcp-expired", null);
                StopMcp?.Invoke();
            }
            TickRecovery();
            TickPackages();
            TickScriptAdaptations();
            _findings.Sweep(_maintenance || _blocked);
            if (_tray?.Available is bool available && TrayInstalled != available)
            {
                TrayInstalled = available;
                Changed("tray", null);
            }
            TickSurfaces();
            if (_connectionRequest != null) CheckInvitation();
            if (_desktopPrompt is { } pendingDesktop && (!pendingDesktop.Current(Environment.TickCount64) || _maintenance || _blocked))
                _desktopPrompt = null;
            ExpireManualGrant();
            ExpireSkyReview();
            ExpireLocalSky();
            if (_window is { } window && !_desktop.IsAlive(window)) RetireDesktop(window);
            var observed = _activity.Sequence;
            DrainTasks();
            if (_observed != observed) { _observed = observed; Changed("activity", _owner.ActiveBatch); }
            ProjectActiveRun();
            var today = DayKey;
            if (_today != today) { if (_today != null) Changed("day", today); _today = today; }
            if (_agent != null)
                foreach (var agent in _agent.All)
                {
                    var online = InspectAgent(agent);
                    if (_online.GetValueOrDefault(agent.Channel) == online) continue;
                    if (_online.TryGetValue(agent.Channel, out var prior) && prior.Online != online.Online)
                        Yomori.Services.FailureLog.Write(online.Online ? "workspace.agent.online" : "workspace.agent.offline",
                            correlation: agent.DiagnosticId, level: Yomori.Services.FailureLog.Level.Info, localOnly: true);
                    _online[agent.Channel] = online;
                    Changed("agent", agent.Channel);
                }
            ReleasePlanResources();
            if (!_config.WizardPending && !_inputOperation.HasValue && !WebInputFrozen && !_repairOperation.HasValue && !_maintenance && !_blocked && !ShuttingDown &&
                (_approvedProgramCount > 0 && (_allowLocal || _agent != null) || HasActivePlanApproval))
                await _calendar.AdvanceAsync(_clock.GetLocalNow(), (slot, revision) =>
                {
                    var reply = Write(Guid.NewGuid(), new Command("start", Guid.NewGuid(), revision, slot), true);
                    if (reply.Error != null) Warn(reply.Error.Message);
                }, Warn);
            CheckShutdown();
            CheckAutoExit();
            if (!ct.IsCancellationRequested) TickStartupUpdates();
        }
        catch (Exception) { Block(); }
        finally { _gate.Release(); }
    }
}
