using System.Diagnostics;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// Listening alone grants no repair or desktop rights. Product account keys are never used.
public sealed partial class WorkspaceAgent : IDisposable
{
    internal sealed record Target(string Channel, string Account, int Session, int Port, int WaitForAgentSeconds = 0,
        string? AutoConnectHost = null);
    private readonly Target _target;
    private readonly string _alternateManifest;
    private bool ConflictingTarget => File.Exists(_alternateManifest) || Directory.Exists(_alternateManifest);
    private readonly AgentSessionServer _server;
    private readonly FileStream _key;
    private readonly CancellationTokenSource _closed = new();
    private readonly Workspace _workspace;
    private readonly Task _drain;
    private readonly object _logGate = new();
    private WorkspaceLogs.Remote? _remote;
    private Work? _shotOwner;
    public sealed record PictureTask(string Batch, string Command, int Index, string Name, int Seconds, Guid InitialToken, string Generation, int Total)
    {
        internal WorkspaceStall? Guard { get; init; }
        internal Guid Observation { get; init; }
        internal CancellationToken Stop { get; init; }
        internal volatile WorkspaceStall.Binding? Binding;
        internal int Querying;
        internal long NextProbe;
        public Guid Token => Binding?.Token ?? InitialToken;
        public bool ForceRequested => Guard != null;
    }
    private int _stallUncertain;
    public bool TakeStallWarning() => Interlocked.Exchange(ref _stallUncertain, 0) != 0;
    private volatile PictureTask? _pictureTask;
    public PictureTask? CurrentPictureTask(string? batch)
    {
        var task = _pictureTask;
        if (task == null || task.Batch != batch || !_server.IsCurrentGeneration(task.Generation)) return null;
        var (ack, status) = _server.ReadConditionalResult(task.Generation, task.Command);
        return ack?.Ok == true && PictureTaskStatus.Matches(status, task.Command, task.Generation, task.Total,
            task.Index, task.Name, _target.Account, Environment.MachineName) ? task : null;
    }
    public string Channel => _target.Channel;
    public string DiagnosticId { get; } = Guid.NewGuid().ToString("N");
    internal int Port => _target.Port;
    public bool Online => _server.IsOnline;
    public int WaitForAgentSeconds => _target.WaitForAgentSeconds;
    public string? AutoConnectHost => _target.AutoConnectHost;
    public string ReadinessForDispatch => Readiness();
    public bool SeparateSession
    {
        get
        {
            using var host = Process.GetCurrentProcess();
            return _target.Session != host.SessionId && !string.Equals(_target.Account, Environment.UserName, StringComparison.OrdinalIgnoreCase);
        }
    }
    public string? FinishGeneration => SeparateSession ? _server.CurrentGeneration : null;
    public string FinishTarget => $"{_target.Account} · 会话 {_target.Session}";
    internal bool Matches(RdpChannel config) => config.Id == Channel && RdpTargets.IsLocal(config.Host) &&
        config.AgentPort == _target.Port && string.Equals(config.User, _target.Account, StringComparison.OrdinalIgnoreCase);
    internal WorkspaceAgent(Workspace workspace, Target target, bool multiple)
    {
        _workspace = workspace;
        _target = target;
        _alternateManifest = Path.Combine(workspace.Root, multiple ? "agent-target.json" : "agent-targets.json");
        if (string.IsNullOrWhiteSpace(Channel) || Channel.Length > 64 || Channel.Equals("local", StringComparison.OrdinalIgnoreCase) ||
            Channel.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) || _target.Session <= 0 ||
            _target.WaitForAgentSeconds is < 0 or > 300 ||
            (_target.AutoConnectHost != null && (_target.WaitForAgentSeconds == 0 || string.IsNullOrWhiteSpace(_target.AutoConnectHost) || !RdpTargets.IsLocal(_target.AutoConnectHost))) ||
            _target.Port is < 1024 or > 65535 || string.IsNullOrWhiteSpace(_target.Account))
            throw new InvalidDataException("独立通道配置不完整。");
        var key = Path.Combine(workspace.Root, multiple ? $"agent-{Channel}.key" : "agent.key");
        Workspace.CheckPath(key);
        _key = File.Open(key, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var material = AgentKeyStore.ReadKey(key);
            if (material == null || Convert.FromBase64String(material).Length != 32)
                throw new InvalidDataException("独立通道密钥无效。");
            _server = new AgentSessionServer(_target.Port, _target.Account, key, _ => { }, Channel, Path.Combine(workspace.Root, "logs"), "agent-" + _target.Port);
            _server.Start();
            _drain = DrainAsync();
        }
        catch { _key.Dispose(); throw; }
    }
    // Snapshot-based control uses the latest status. Drain the legacy channels even when no UI is attached.
    private async Task DrainAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (await timer.WaitForNextTickAsync(_closed.Token))
            {
                while (_server.Statuses.TryRead(out _)) { }
                while (_server.Stats.TryRead(out _)) { }
                lock (_logGate) { DrainShots(); DrainLogs(false); }
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
    }
    private void DrainShots()
    {
        while (_server.Shots.TryRead(out var shot))
            if (_shotOwner is { } work) WorkspaceShots.Save(_workspace, work, shot);
    }
    private void DrainLogs(bool final)
    {
        try
        {
            for (int i = 0; i < (final ? 8192 : 256) && _server.Logs.TryRead(out var frame); i++) _remote?.Offer(frame);
            _remote?.Tick(final);
        }
        catch (Exception error) { FailureLog.Write("workspace.agent-log", error, Channel, localOnly: true); }
    }
    public WorkspaceGpu OpenGpu(GraphicsTarget target, Guid lease)
    {
        var generation = _server.CurrentGeneration;
        if (generation == null || target.Channel != Channel || target.Mode != ClientModes.DirectGpu ||
            !string.Equals(_target.Account, target.User, StringComparison.OrdinalIgnoreCase) || !GpuCurrent(generation))
            throw new InvalidOperationException("直传需要本机目标会话的同版本高权限 Rust 代理，请核对通道和连接。");
        return new WorkspaceGpu(_server, generation, target, lease, () => GpuCurrent(generation));
    }
    private bool GpuCurrent(string generation)
    {
        var status = _server.LastStatus;
        return !ConflictingTarget && _server.Implementation == "rust" && _server.Integrity == "high" &&
            DirectGpuDesktopWait.SupportsNativeFlags(_server.AgentVersion) &&
            _server.CurrentWindowsSession(generation) == _target.Session &&
            (status == null ? _server.IsUnusedSession(generation) :
                status.SourceGeneration == generation &&
                string.Equals(status.AgentUser, _target.Account, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(status.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) &&
            _server.IsCurrentGeneration(generation);
    }
    internal string Readiness() => Readiness(_server.CurrentGeneration);
    private string Readiness(string? generation)
    {
        if (ConflictingTarget) return "manifest";
        if (generation == null || !_server.IsOnline) return "offline";
        if (_server.Implementation != "rust" || !_server.SupportsConditionalTerminal) return "incompatible";
        if (_server.Integrity != "high") return "privilege";
        if (_server.CurrentWindowsSession(generation) != _target.Session) return "session";
        var status = _server.LastStatus;
        if (status != null && (status.SourceGeneration != generation ||
            !string.Equals(status.AgentUser, _target.Account, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(status.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase))) return "identity";
        if (!_server.IsCurrentGeneration(generation)) return "offline";
        if (status == null) return _server.IsUnusedSession(generation) ? "ready" : "pending";
        return status.Phase is "idle" or "done" or "stopped" or "error" ? "ready" : "busy";
    }
    public string Check(string channel)
    {
        var generation = _server.CurrentGeneration;
        if (ConflictingTarget) throw new InvalidOperationException("存在两套代理通道配置，请退出后台并仅保留一套。");
        if (Channel != channel || generation == null || Readiness(generation) != "ready")
            throw new InvalidOperationException("目标代理离线、忙碌或会话和能力不匹配，请核对独立通道。");
        return generation;
    }
    // W4 only checks identity. An input lock grants no input and need not disable viewing.
    // The pinned manifest narrows the selection pipe ACL before a peer can connect.
    // The live agent and graphics target must still match at handshake and every check.
    public (string Account, int Session, string Generation)? ObservationPeer
    {
        get
        {
            var generation = _server.CurrentGeneration;
            return generation != null && SeparateSession && GpuCurrent(generation) && Readiness(generation) is "ready" or "busy"
                ? (_target.Account, _target.Session, generation) : null;
        }
    }

    public (string Generation, int Session)? ObservationIdentity(GraphicsTarget target)
    {
        var generation = _server.CurrentGeneration;
        if (generation == null || !SeparateSession || target.Mode != ClientModes.DirectGpu || target.Channel != Channel ||
            !RdpTargets.IsLocal(target.Host) || !string.Equals(target.User, _target.Account, StringComparison.OrdinalIgnoreCase) ||
            !GpuCurrent(generation) || Readiness(generation) is not ("ready" or "busy")) return null;
        return (generation, _target.Session);
    }
    public string? InspectionGeneration(GraphicsTarget target)
    {
        var generation = _server.CurrentGeneration;
        return generation != null && target.Channel == Channel && !target.InputLocked && RdpTargets.IsLocal(target.Host) &&
            string.Equals(target.User, _target.Account, StringComparison.OrdinalIgnoreCase) && SeparateSession &&
            GpuCurrent(generation) && Readiness(generation) == "ready" ? generation : null;
    }
    public async Task<(Yomori.Contracts.SkyInspection View, string Reference)> InspectForegroundAsync(string generation, CancellationToken stop, string? reference = null)
    {
        if (!SeparateSession || !GpuCurrent(generation) || _server.CaptureEpoch(generation) is not int epoch)
            throw new InvalidOperationException("代理会话已改变。");
        var (reply, _, _) = await _server.CaptureGpuAsync(new McpCallFrame { Op = "fullscreen_inspect", Key = reference ?? "" }, generation, stop, epoch);
        if (!reply.Ok || !GpuCurrent(generation) || _server.CaptureEpoch(generation) != epoch)
            throw new InvalidOperationException("前台目标检查已撤销。");
        var foreground = SkyWindowMetadata.Read(reply.Data).Where(row => row.Foreground).Take(2).ToArray();
        if (foreground.Length != 1) throw new InvalidOperationException("无法唯一确定前台窗口。");
        var target = foreground[0];
        return (new(target.Exe, target.Width, target.Height), target.Reference);
    }
    public string? MotionGeneration(GraphicsTarget target)
    {
        var generation = _server.CurrentGeneration;
        return generation != null && target.Channel == Channel && !target.InputLocked && RdpTargets.IsLocal(target.Host) &&
            string.Equals(target.User, _target.Account, StringComparison.OrdinalIgnoreCase) && SeparateSession && _server.SupportsRelativeMouse &&
            Readiness(generation) == "ready" ? generation : null;
    }
    public bool MoveRelative(GraphicsTarget target, string generation, int dx, int dy) =>
        MotionGeneration(target) == generation && _server.SendRelativeMouse(dx, dy, expectedGeneration: generation);
    public string? CleanupGeneration => SeparateSession && _server.CurrentGeneration is string generation &&
        _server.SupportsWorkspaceCleanup(generation) && Readiness(generation) == "ready" ? generation : null;
    internal bool CanReplay(string generation) => _workspace.AllowAgentReplay && SeparateSession &&
        _server.SupportsWorkspaceReplay(generation);
    public bool SupportsProcessMonitor(string generation) => _server.Implementation == "rust" &&
        Version.TryParse(_server.AgentVersion, out var version) && version >= new Version(3, 2, 33) &&
        _server.IsCurrentGeneration(generation);
    public bool SupportsScopedMonitor(string generation) => _server.Implementation == "rust" &&
        Version.TryParse(_server.AgentVersion, out var version) && version >= new Version(3, 2, 32) &&
        _server.IsCurrentGeneration(generation);
    public bool CanStopScript(string generation) => _server.Implementation == "rust" &&
        Version.TryParse(_server.AgentVersion, out var version) && version >= new Version(3, 2, 29) &&
        _server.SupportsConditionalTerminal && _server.IsCurrentGeneration(generation);
    public async Task<Completion> ExecuteAsync(Work work, CancellationToken stop, ExecutionLog log, Func<bool> scriptOnly)
    {
        var id = work.Command!;
        var generation = work.Generation!;
        var command = new CommandFrame { Id = id, CreatedAt = DateTimeOffset.Now.ToString("O"),
            ControllerUser = Environment.UserName, EnableTimeoutScreenshot = work.TimeoutShots,
            EnableLogErrorScreenshot = work.ErrorShots };
        try
        {
            if (Check(work.Channel) != generation) return new("failed", null, "目标会话已改变，未派发。");
            foreach (var step in work.Steps.Skip(work.Before == null ? 0 : 1))
            {
                if (step.File == null)
                {
                    var wait = TaskConfig.CreateWait(Channel, command.Tasks.Count + 1);
                    wait.WaitSeconds = step.WaitSeconds;
                    command.Tasks.Add(wait);
                    continue;
                }
                var file = _workspace.ApprovedPath(_workspace.ProgramKey(step.File));
                if (file != step.File) return new("failed", null, "程序身份已改变，未派发。");
                var children = new List<SubtaskConfig>();
                foreach (var child in step.Children)
                {
                    if (child.Locator != null)
                    {
                        if (!CanReplay(generation) || step.WaitMode != WaitModes.DirectProcess || step.Children.Count() != 1)
                            return new("failed", null, "通道回放授权或目标已改变，未派发。");
                        using var files = new Workspace.ReplayFiles(_workspace, file, child.File, child.Locator);
                        if (files.Digest != child.Fingerprint) return new("failed", null, "回放文件已改变，未派发。");
                        children.Add(new SubtaskConfig { Id = child.Id, Kind = SubtaskConfig.GuiClickKind, Name = child.Name,
                            DelaySeconds = child.DelaySeconds, Locator = child.Locator, ProfilePath = files.Profile,
                            WorkspaceReplayDigest = files.Digest });
                        continue;
                    }
                    var sub = _workspace.ApprovedPath(_workspace.ProgramKey(child.File));
                    if (sub != child.File) return new("failed", null, "子任务身份已改变，未派发。");
                    children.Add(new SubtaskConfig { Id = child.Id, Kind = SubtaskConfig.ScriptKind, Name = child.Name,
                        ScriptPath = sub, Args = child.Args, DelaySeconds = child.DelaySeconds });
                }
                if (step.Log != null && _workspace.LogPath(_workspace.LogKey(step.Log)) != step.Log)
                    return new("failed", null, "日志位置已改变，未派发。");
                if (step.WaitMode is WaitModes.WindowTitle or WaitModes.CmdlineKeyword &&
                    (!SupportsScopedMonitor(generation) || string.IsNullOrWhiteSpace(step.MonitorKeyword) || children.Count != 0 ||
                     step.WaitMode == WaitModes.CmdlineKeyword && !LocalExecutor.CommandMatches(file, step.Args, step.MonitorKeyword)))
                    return new("failed", null, "无法核实关键词或代理版本，未派发。请使用 Rust 代理 3.2.32 或更高版本。");
                if (step.WaitMode == WaitModes.ProcessName &&
                    (!SupportsProcessMonitor(generation) || children.Count != 0 || step.MonitorPath is not string path ||
                     _workspace.ApprovedPath(Path.GetFileName(path)) != path))
                    return new("failed", null, "目标程序或代理版本已改变，未派发。请核对程序并使用 Rust 代理 3.2.33 或更高版本。");
                if (step.CleanupTarget is string game && (generation != CleanupGeneration || step.WaitMode != WaitModes.DirectProcess ||
                    _workspace.ApprovedPath(Path.GetFileName(game)) != game || string.Equals(file, game, StringComparison.OrdinalIgnoreCase)))
                    return new("failed", null, "退出清理授权、代理代次或目标已改变，未派发。");
                if (step.StallObservation != Guid.Empty)
                {
                    if (step.PictureSeconds is < 60 or > 3600 || step.WaitMode == WaitModes.FireAndContinue ||
                        step.CleanupTarget != null || children.Any(c => c.Kind == SubtaskConfig.GuiClickKind) ||
                        generation != CleanupGeneration)
                        return new("failed", null, "通道静止强停目标或权限变化，未派发。");
                    (command.StallGuards ??= []).Add(new(command.Tasks.Count + 1, step.PictureSeconds));
                }
                command.Tasks.Add(new TaskConfig { WorkspaceCleanupPath = step.CleanupTarget, WorkspaceMonitorPath = step.MonitorPath, WorkspaceMonitorKeyword = step.MonitorKeyword, ScriptPath = file, Name = step.Name, ChannelId = Channel, Subtasks = children,
                    UseArgs = step.Args.Length != 0, Args = step.Args,
                    ExternalLogEnabled = step.Log != null, ExternalLogPath = step.Log ?? "", ExternalLogFollowTail = step.Source?.FollowTail ?? true,
                    ExternalLogView = step.Source?.View ?? ExternalLogViews.Panel, ExternalLogEncoding = step.Source?.Encoding ?? ExternalLogEncodings.Auto,
                    ExternalLogKeywords = step.Source?.Keywords.ToList() ?? [], LaunchPresetId = step.Source?.Preset ?? "",
                    ExternalLogPattern = step.Source?.Pattern ?? ExternalLogDefaults.Pattern,
                    WaitSeconds = step.WaitSeconds, CloseGameOnScriptExit = false, TimeoutMinutes = step.TimeoutMinutes, TimeoutAction = step.TimeoutAction, WaitMode = step.WaitMode,
                    Order = command.Tasks.Count + 1 });
            }
            if (work.Finish != SessionFinishModes.Keep)
            {
                if (work.Finish is not (SessionFinishModes.Disconnect or SessionFinishModes.Logoff) ||
                    generation != FinishGeneration || !command.Tasks.Any(t => t.IsScriptTask))
                    return new("failed", null, "无法确认收尾目标，未派发。");
                var finish = TaskConfig.CreateFinish(Channel, command.Tasks.Count + 1);
                finish.PostTaskAction = work.Finish;
                command.Tasks.Add(finish);
            }
        }
        catch (InvalidOperationException e) { return new("failed", null, e.Message); }
        stop.ThrowIfCancellationRequested();
        lock (_logGate)
        {
            _remote = new(log.Panel, work, command);
            _shotOwner = work.TimeoutShots || work.ErrorShots ? work : null;
        }
        try { return await DispatchAsync(command, generation, work, stop, log, scriptOnly); }
        finally
        {
            try
            {
                _pictureTask = null;
                _server.EndRawLogArchive(id);
                lock (_logGate)
                {
                    DrainShots();
                    _shotOwner = null;
                    DrainLogs(true);
                    var remote = _remote;
                    _remote = null;
                    remote?.Dispose();
                }
            }
            catch (Exception error) { FailureLog.Write("workspace.agent-log-close", error, id, localOnly: true); }
        }
    }
    private async Task<Completion> DispatchAsync(CommandFrame command, string generation, Work work, CancellationToken stop, ExecutionLog log, Func<bool> scriptOnly)
    {
        var id = command.Id;
        if (command.StallGuards != null && !await _server.ProbeTaskStallAsync(generation))
            return new("failed", null, "代理未确认支持本次任务强停，未派发。");
        if (Readiness(generation) != "ready") return new("failed", null, "派发前代理状态已改变，未发送命令。");
        if (work.Steps.Any(step => step.StallObservation != Guid.Empty && step.StallLive?.Invoke() != true))
            return new("failed", null, "派发前后台画面监测已失效，请重新授权。");
        var guards = new Dictionary<int, WorkspaceStall>();
        // SendCommand returns false only before session.Send. Once writing begins,
        // a transport exception cannot prove how much the peer received.
        stop.ThrowIfCancellationRequested();
        try
        {
            if (!_server.SendCommand(command, out _, generation))
                return new("failed", null, "代理连接或能力发生变化，命令未发送。请重新预检。");
        }
        catch (Exception error)
        {
            FailureLog.Write("workspace.agent-write", error, id, localOnly: true);
            return Unknown("代理写入中断，无法确认接收情况。");
        }
        var sent = Stopwatch.GetTimestamp();
        long? stopped = null;
        bool sentScriptOnly = false;
        var recorded = new HashSet<(int Index, string Kind)>();
        while (true)
        {
            if (!_server.IsCurrentGeneration(generation)) return Unknown("派发后代理连接已改变。");
            var (ack, status) = _server.ReadConditionalResult(generation, id);
            if (ack is { Ok: false }) return new("failed", null, "代理拒绝命令。");
            PictureTask? nextPicture = null;
            if (status?.SourceGeneration == generation && status.Id == id && _server.IsCurrentGeneration(generation) &&
                string.Equals(status.AgentUser, _target.Account, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(status.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var e in status.Events ?? [])
                {
                    if (e == null || e.Index < 1 || e.Index > command.Tasks.Count || e.Kind is not ("task_started" or "task_done") ||
                        !recorded.Add((e.Index, e.Kind))) continue;
                    var index = e.Index + (work.Before == null ? 0 : 1);
                    if (index > work.Steps.Count) continue; // Finish registration is not a script result.
                    if (e.Kind == "task_started") log.Record(work, index, "started");
                    else log.Record(work, index, e.IsAbnormal ? "failed" : "completed", Math.Max(0, e.ElapsedSeconds) * 1000L, e.ExitCode);
                }
                var stepIndex = status.Progress - 1 + (work.Before == null ? 0 : 1);
                if (!stop.IsCancellationRequested && ack?.Ok == true && status.Progress > 0 && stepIndex < work.Steps.Count &&
                    work.Steps[stepIndex] is { PictureSeconds: > 0 } observed &&
                    PictureTaskStatus.Matches(status, id, generation, command.Tasks.Count, status.Progress, observed.Name,
                        _target.Account, Environment.MachineName) && recorded.Contains((status.Progress, "task_started")) &&
                    !recorded.Contains((status.Progress, "task_done")))
                {
                    var observation = observed.StallObservation;
                    if (observation != Guid.Empty && !guards.ContainsKey(status.Progress))
                        guards.Add(status.Progress, new(id, status.Progress, command.Tasks.Count, observed.PictureSeconds, observation));
                    nextPicture = _pictureTask is { } current && current.Index == status.Progress ? current :
                        new(work.Batch, id, status.Progress, observed.Name, observed.PictureSeconds, Guid.NewGuid(), generation, command.Tasks.Count)
                        { Guard = guards.GetValueOrDefault(status.Progress), Stop = stop, Observation = observation };
                }
                if ((status.Phase, status.TerminalOutcome) == ("done", "completed")) return new("completed", null, null);
                if ((status.Phase, status.TerminalOutcome) == ("stopped", "cancelled")) return new("stopped", null, null);
                if ((status.Phase, status.TerminalOutcome) == ("error", "failed")) return new("failed", null, "代理报告执行失败。");
            }
            _pictureTask = nextPicture;
            if (stop.IsCancellationRequested && (stopped == null || (sentScriptOnly && !scriptOnly())))
            {
                sentScriptOnly = scriptOnly();
                if (!_server.SendConditionalStop(generation, id, sentScriptOnly)) return Unknown("停止请求未确认。");
                stopped = Stopwatch.GetTimestamp();
            }
            if (stopped is long at && Stopwatch.GetElapsedTime(at).TotalSeconds > 15) return Unknown("未收到停止终态。");
            if (stopped == null && ack == null && Stopwatch.GetElapsedTime(sent).TotalSeconds > 15) return Unknown("未收到命令回执。");
            await Task.Delay(100);
        }
        static Completion Unknown(string reason) => new("uncertain", null, reason + "请核实原进程，不要重新派发。");
    }
    public void Dispose()
    {
        _closed.Cancel();
        _server.Dispose();
        _drain.GetAwaiter().GetResult();
        _closed.Dispose();
        _key.Dispose();
    }
}
