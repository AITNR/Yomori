namespace Yomori.Contracts;

public static class Protocol
{
    public const int Major = 1, Minor = 78, MaxBytes = 1024 * 1024;
    public const int PageSize = 50;
    public static readonly string[] Capabilities = ["snapshot", "changes", "calendar-v2", "local-exe", "history", "settings", "notices", "shutdown", "recovery", "undo", "import-v2", "agent-v1", "mstsc", "calendar-rules", "parallel-queues", "workspace-config", "steps", "activity", "ax-host", "embedded-host", "gpu-view", "run-notices", "script-logs", "packages", "workspace-policy", "history-findings", "manual-gesture", "script-arguments", "stats-page", "workspace-wizard", "slot-order", "calendar-copy", "dual-view", "pointer-hold", "channel-settings", "paired-build", "auto-exit", "keyboard-hold", "channel-target", "revoke-mcp", "today-edit", "manual-grant", "queue-preflight", "stop-script", "relative-motion", "agent-shots", "update-download", "desktop-prompt", "surface-prompt", "agent-repair", "launcher-monitor", "local-replay", "startup-rights", "sky-inspection", "sky-target-review", "sky-observe", "picture-progress", "agent-replay", "task-archive", "wait-keep-game", "background-picture", "task-picture", "remove-watchdog", "sky-progress", "task-game", "agent-game", "task-stall", "sky-preview", "sky-navigation", "replace-monitor", "create-entry", "sky-sequence", "sky-live-control"];
}

public sealed record Hello(Guid Workspace, int Major, int Minor, string[] Required, string? Build = null, string Role = "control");
public sealed record Welcome(Guid Workspace, int Major, int Minor, Guid Epoch, int Pid, string[] Capabilities, string? Error, string? Build = null, string Role = "control");
public sealed record Cursor(Guid Epoch, long Sequence);
public sealed record TaskPaths(string? Program, string? Log, bool Changed);
public sealed record ArgumentView(string Program, string Text, bool Approved, Guid? Confirmation = null);
public sealed record ChildInfo(string Id, string Name, bool Enabled, string Kind, int DelaySeconds, string? Executable, string? Locator = null);
public sealed record LogSettings(string Encoding, string View, string Keywords, bool FollowTail);
public sealed record ArchivedTask(string Id, string Name);
public sealed record TaskInfo(string Id, string Name, bool Enabled, long Version, string? Executable,
    ChildInfo[]? Children = null, int TimeoutMinutes = 0, string? Log = null, LogSettings? LogOptions = null, string TimeoutAction = "kill_and_continue", string WaitMode = "direct_process", string? MonitorProgram = null, string? MonitorKeyword = null, bool CloseGameOnScriptExit = false,
    bool PictureEnabled = false, bool PictureForceStop = false, int? PictureSeconds = null, bool LegacyWatchdog = false,
    int LegacyWindows = 0, int LegacyProcesses = 0, bool LegacyOk = false);
public sealed record FindingView(string Phase, ScriptLine[] Rows);
public sealed record ScriptLine(string Channel, string Task, string Text, string Kind, string Time);
public sealed record ActivityInfo(string Channel, int Index, string Name, string State, DateTimeOffset At,
    long? DurationMs, int? ExitCode, string? Child);
public sealed record ChannelTotals(string Channel, int Completed, int Failed, int Stopped, int Uncertain, long DurationMs);
public sealed record ShotInfo(string Channel, string Stage, long Size);
public sealed record QueueCheck(string Channel, int Steps, string? Problem, int AgentWaitSeconds = 0);
public sealed record QueueInfo(string Channel, bool Enabled, string[] Tasks, int[]? Waits = null, bool[]? EnabledEntries = null, bool[]? BeforeConnect = null, string Finish = "keep");
public sealed record SlotInfo(string Id, string? Time, string[] Tasks, string[] Channels, QueueInfo[]? Queues = null);
public sealed record CalendarView(string Scope, bool Defined, long Revision, SlotInfo[] Slots);
// Sent only in the response to the original viewer. Never include this in a snapshot or journal.
public sealed record SkyInstruction(Guid Operation, Guid Request, string Text, string Strategy)
{
    public override string ToString() => "Skydive instruction";
}
public sealed record SkyLivePipe(string Pipe, string Secret, int ServerPid, long ServerStarted, long AdapterLuid,
    int Width, int Height, string Channel, string Generation)
{
    public override string ToString() => "Skydive local video";
}
public sealed record SkyInspection(string Program, int Width, int Height, Guid? Review = null, bool Observe = false, bool Preview = false, string? Navigation = null, bool Frames = false, int ReaderPid = 0);
public sealed record ControlLiveRequest(string Commands, int Width, int Height, bool Relative, long Sequence, long CapturedAtMs)
{
    public override string ToString() => "ControlLiveRequest";
}
public sealed record ControlLiveResult(Guid OperationId, string Delivery, bool Released, bool Evidence, int Completed, long ReleaseTicks, long FrameTicks, string ReasonCode)
{
    public override string ToString() => OperationId == Guid.Empty ? "ControlLiveResult" : $"ControlLiveResult operation={OperationId:N}";
}
public sealed record AgentInspection(string Channel, string Payload, string Logon, string Readiness, Guid? Confirmation = null, string? RepairTarget = null,
    bool? DeploymentVerified = null, string? ListenerId = null);
public sealed record AgentInfo(string Channel, bool Online, string Readiness = "unknown", string? FinishGeneration = null, string? FinishTarget = null, string? CleanupGeneration = null, string? CleanupTarget = null);
public sealed record ChannelRun(string Channel, string? Claim, string? CommandId, string? Generation, string State,
    int? ExitCode = null, string? Reason = null, DateTimeOffset? Finished = null, bool CanPause = false, bool CanResume = false);
public sealed record ProfileChannel(string Id, string Name, bool Enabled, string Credential, string? Host = null,
    string? Account = null, int Width = 0, int Height = 0, bool InputLocked = false, int AgentPort = 0);
public sealed record GpuView(Guid Binding, string Texture, string Sid, uint Width, uint Height,
    string Phase, ulong Sequence = 0, string? Error = null);
public sealed record ManualGesture(long Window, long Issued, string Kind, double X, double Y, int Key = 0);
public sealed record PictureProgress(ulong Sequence, long SampleMs, long ObservedMs, int StableTiles);
public sealed record SurfaceView(Guid Instance, string Channel, string Mode, string State, int Pid,
    long? Capture, bool Mounted, bool LoggedIn, string? Error, int Viewers = 0, bool PictureQuiet = false, bool BackgroundPicture = false, bool PictureFresh = false, Guid Observation = default, bool Muted = false);
public sealed record WorkspacePolicy(string Startup, bool WizardPending, bool? UploadChoice, bool UploadActive,
    string Mcp, int HostPid, DateTimeOffset Started, int Pending, int Viewers, bool AgentEnabled, bool DesktopEnabled, DateTimeOffset? McpUntil = null,
    bool Replay = false, bool AgentRepair = false, bool AutoConnect = false, bool SessionFinish = false, bool Shots = false, bool AgentReplay = false);
public sealed record OperationInfo(Guid Id, string Method, string State, string? Batch, string? Error);
public sealed record ProfileView(string Version, string Theme, bool Local, bool ChannelNotices, bool Migrated,
    ProfileChannel[] Channels, bool TaskNotices = false, bool LogModel = false, bool ModelInstalled = false, string UpdateChannel = "stable", bool ScriptMirror = false, WorkspacePolicy? Policy = null, bool AnalyzeHistory = false, bool AutoExit = false, SkyPreferences? Sky = null,
    WindowPreferences? Window = null, UiPreferences? Preferences = null);
public sealed record SkyPreferences(bool Enabled, bool Control, bool External, bool Voice, string DeviceHash, string Model, string Effort);
public sealed record CatalogItem(string Id, string Name, string Game, bool Download, bool Mirror, string[] Entries);
public sealed record PackageView(Guid Operation, string? Project, string Phase, string Message, string? Version = null,
    string? Installed = null, string? Source = null, string[]? Programs = null, int Percent = 0);
public sealed record RemovalView(string Version, long Revision, string Id, string Name, int References, int EnabledToday,
    string[] Targets);
public sealed record Settings(long Revision, bool Notifications);
public sealed record Notice(string Id, string Title, string Message, bool Read, string? Batch = null,
    DateTimeOffset? CreatedAt = null, string? Kind = null);
public sealed record RunInfo(Guid Operation, string Batch, string Slot, string State, DateTimeOffset Started,
    DateTimeOffset? Finished = null, int? ExitCode = null, string? Reason = null, string? Claim = null, string Channel = "", string? CommandId = null, string? Generation = null, ChannelRun[]? Channels = null);
public sealed record Snapshot(Cursor Position, long Revision, bool Automatic, Settings Settings,
    TaskInfo[] Tasks, SlotInfo[] Today, RunInfo? Active, RunInfo? Latest, int Unread, bool Maintenance, string? Warning,
    Guid? Unresolved = null, bool CanRunLocal = false, bool? TrayInstalled = null, Guid? LastEdit = null, string? AgentChannel = null, bool AgentOnline = false,
    DesktopView? Desktop = null, AgentInfo[]? Agents = null, string? TodayKey = null, ProfileView? Profile = null, SurfaceView[]? Surfaces = null, bool AllowGraphics = false, PackageView? Package = null, bool AllowInput = false, string? AutoExitBatch = null, string? TodayScope = null, ArchivedTask[]? Archived = null,
    string? ShutdownBatch = null, int ShutdownSeconds = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ScriptAdaptationState? Adaptations = null);
public sealed record DesktopView(string Host, int Port, string User, int Width, int Height, int? Pid, long? Created);
public sealed record ImportPreview(string Digest, int Tasks, int Slots, string[] Channels, string Version);
public sealed record Change(long Sequence, string Kind, string? Id);
public sealed record Fault(string Code, string Stage, string Message, string Action, bool MayHaveApplied = false);

// A request ID correlates a single reply. A write keeps its operation ID across connections.
public sealed record ChannelEndpoint(string Host, string Account);
public sealed record Command(string Method, Guid Operation = default, long Revision = -1, string? Target = null,
    string? Name = null, string? Executable = null, string? Time = null, bool? Enabled = null,
    Cursor? After = null, int Offset = 0, string? Channel = null, string? Scope = null,
    string? FromChannel = null, int? Index = null, int? Destination = null, string? Version = null, int? Seconds = null, string? Child = null, Guid Instance = default, Guid Lease = default, Guid Binding = default, long Adapter = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ManualGesture? Gesture = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ChannelEndpoint? Endpoint = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ExpectedDay = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? CleanupGeneration = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? FinishGeneration = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LogSettings? LogOptions = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long? ViewerWindow = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PictureProgress? Picture = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ControlLiveRequest? LiveControl = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? MirrorCredential = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TaskEditorChange? TaskEdit = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ChannelAction? ChannelAction = null)
{
    public override string ToString() => Operation == Guid.Empty ? "Command" : $"Command operation={Operation:N}";
}
public sealed record Request(Guid Id, Guid Epoch, Command Command);
public sealed record Reply(Guid Id, Cursor Position, Fault? Error = null, Snapshot? Snapshot = null,
    Change[]? Changes = null, RunInfo? Run = null, RunInfo[]? History = null, Notice[]? Notices = null,
    string? ObjectId = null, long? Revision = null, string[]? Scripts = null, bool More = false, ImportPreview? Preview = null, CalendarView? Calendar = null, RemovalView? Removal = null,
    ActivityInfo[]? Activity = null, ChannelTotals[]? Totals = null, SurfaceView? Surface = null, GpuView? Gpu = null, ScriptLine[]? Lines = null, CatalogItem[]? Catalog = null, PackageView? Package = null, OperationInfo[]? Operations = null, FindingView? Findings = null, ArgumentView? Arguments = null, QueueCheck[]? Checks = null, ShotInfo[]? Shots = null, byte[]? ImageChunk = null, AgentInspection? Inspection = null, TaskPaths? Paths = null, SkyInspection? Sky = null, SkyLivePipe? LivePipe = null, SkyInstruction? Instruction = null, ControlLiveResult? LiveResult = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TaskEditorChunk? TaskEditor = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ChannelDetails? ChannelDetails = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SkyProfilesChunk = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SkyLocalResult? SkyLocal = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LegacyStatsPage? LegacyStats = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ScriptAdaptationPart? AdaptationPart = null);
