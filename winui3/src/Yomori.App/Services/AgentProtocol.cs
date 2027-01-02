// -*- coding: utf-8 -*-
// 主控端与会话代理的 TCP/NDJSON 协议帧（v1，见 docs/agent-protocol.md）。
//
// 这是**纯 BCL** 传输层：不引用 WinUI、不引用 RdpBridge、不做任何文件 IO。
// 键名由 [JsonPropertyName] 固定为 camelCase；内层 tasks 沿用 TaskConfig 的 snake_case。

using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

public static class AgentMessageTypes
{
    public const string Challenge = "challenge";
    public const string Auth = "auth";
    public const string Hello = "hello";
    public const string HelloOk = "hello_ok";
    public const string HelloReject = "hello_reject";
    public const string Command = "command";
    public const string Ack = "ack";
    public const string Status = "status";
    public const string Log = "log";
    internal const string RawLogV1 = "raw_log_v1";
    public const string Stop = "stop";
    public const string SetPaused = "set_paused";
    public const string Stats = "stats";
    public const string Shot = "shot";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Bye = "bye";
    public const string McpCall = "mcp_call";
    public const string McpReply = "mcp_reply";
    public const string RelMouse = "rel_mouse";
}

public abstract class AgentFrame
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("id")]
    public string Id { get; set; } = "";
}

public sealed class ChallengeFrame : AgentFrame
{
    [JsonPropertyName("nonce")]
    public string Nonce { get; set; } = "";
}

public sealed class AuthFrame : AgentFrame
{
    [JsonPropertyName("mac")]
    public string Mac { get; set; } = "";

    [JsonPropertyName("agentNonce")]
    public string AgentNonce { get; set; } = "";
}

public sealed class HelloFrame : AgentFrame
{
    [JsonPropertyName("rawLogV1")] public bool RawLogV1 { get; set; }
    [JsonPropertyName("workspaceReplayV1")] public bool WorkspaceReplayV1 { get; set; }
    [JsonPropertyName("workspaceCleanupV1")] public bool WorkspaceCleanupV1 { get; set; }
    [JsonPropertyName("conditionalQueueTerminal")]
    public bool ConditionalQueueTerminal { get; set; }

    [JsonPropertyName("agentVersion")]
    public string AgentVersion { get; set; } = "";

    [JsonPropertyName("impl")]
    public string Impl { get; set; } = "";

    [JsonPropertyName("user")]
    public string User { get; set; } = "";

    [JsonPropertyName("sessionId")]
    public int SessionId { get; set; }

    [JsonPropertyName("integrity")]
    public string Integrity { get; set; } = "";

    [JsonPropertyName("pid")]
    public int Pid { get; set; }

    [JsonPropertyName("lastCommandId")]
    public string LastCommandId { get; set; } = "";

    [JsonPropertyName("activeCommandId")]
    public string ActiveCommandId { get; set; } = "";

    [JsonPropertyName("lastPhase")]
    public string LastPhase { get; set; } = "";

    [JsonPropertyName("supportsPause")]
    public bool SupportsPause { get; set; }

}

public sealed class HelloOkFrame : AgentFrame
{
    [JsonPropertyName("serverVersion")]
    public string ServerVersion { get; set; } = "";

    [JsonPropertyName("heartbeatSeconds")]
    public int HeartbeatSeconds { get; set; }
}

public sealed class HelloRejectFrame : AgentFrame
{
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";
}

public sealed class CommandFrame : AgentFrame
{
    [JsonPropertyName("rawLogV1")] public bool RawLogV1 { get; set; }
    [JsonPropertyName("stallGuards")] public List<TaskStallGuard>? StallGuards { get; set; }
    [JsonPropertyName("createdAt")]
    public string CreatedAt { get; set; } = "";

    [JsonPropertyName("controllerUser")]
    public string ControllerUser { get; set; } = "";

    [JsonPropertyName("tasks")]
    public List<TaskConfig> Tasks { get; set; } = new();

    [JsonPropertyName("shutdownAfterDone")]
    public bool ShutdownAfterDone { get; set; }

    [JsonPropertyName("shutdownDelaySeconds")]
    public int ShutdownDelaySeconds { get; set; } = 60;

    [JsonPropertyName("enableTimeoutScreenshot")]
    public bool EnableTimeoutScreenshot { get; set; } = true;

    [JsonPropertyName("enableLogErrorScreenshot")]
    public bool EnableLogErrorScreenshot { get; set; }

    [JsonPropertyName("enableModelLogErrorScreenshot")]
    public bool EnableModelLogErrorScreenshot { get; set; }

    [JsonPropertyName("preWaitDoneForOrder")]
    public int PreWaitDoneForOrder { get; set; }

    [JsonPropertyName("notifyOnTaskDone")]
    public bool NotifyOnTaskDone { get; set; }

    [JsonPropertyName("notifyOnAllDone")]
    public bool NotifyOnAllDone { get; set; }

    [JsonPropertyName("includeStatsRuns")]
    public bool IncludeStatsRuns { get; set; }
}

internal sealed class RawLogFrame : AgentFrame
{
    [JsonPropertyName("tail")] public ulong Tail { get; set; }
    [JsonPropertyName("seq")] public ulong Seq { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("file")] public ulong File { get; set; }
    [JsonPropertyName("offset")] public long Offset { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("data")] public string Data { get; set; } = "";
    [JsonPropertyName("complete")] public bool Complete { get; set; }
}

public sealed class AckFrame : AgentFrame
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }
}

public abstract class TaskStallFrame : AgentFrame
{
    [JsonPropertyName("requestId")] public string RequestId { get; set; } = "";
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("attemptId")] public string AttemptId { get; set; } = "";
}
public sealed class TaskStallFailFrame : TaskStallFrame
{
    [JsonPropertyName("ticket")] public string Ticket { get; set; } = "";
    [JsonPropertyName("observedMs")] public long ObservedMs { get; set; }
    [JsonPropertyName("stableTiles")] public int StableTiles { get; set; }
}
public sealed class TaskStallReplyFrame : TaskStallFrame
{
    [JsonPropertyName("result")] public string Result { get; set; } = "";
}
public sealed class StopFrame : AgentFrame
{
    [JsonPropertyName("emergency")]
    public bool Emergency { get; set; }

    [JsonPropertyName("stopScriptOnly")]
    public bool StopScriptOnly { get; set; }
}

public sealed class SetPausedFrame : AgentFrame
{
    [JsonPropertyName("paused")]
    public bool Paused { get; set; }
    [JsonPropertyName("pauseRevision")]
    public long? PauseRevision { get; set; }
}

internal sealed class CaptureLogErrorFrame : AgentFrame
{
    [JsonPropertyName("taskName")]
    public string TaskName { get; init; } = string.Empty;
    [JsonPropertyName("captureId")]
    public string CaptureId { get; init; } = string.Empty;
    [JsonPropertyName("tailToken")]
    public ulong TailToken { get; init; }
}

public sealed class StatusFrame : AgentFrame
{
    [JsonIgnore]
    internal string SourceGeneration { get; set; } = "";
    [JsonPropertyName("terminalOutcome")]
    public string TerminalOutcome { get; set; } = "";
    [JsonPropertyName("paused")]
    public bool? Paused { get; set; }
    [JsonPropertyName("pauseRevision")]
    public long? PauseRevision { get; set; }

    [JsonPropertyName("agentUser")]
    public string AgentUser { get; set; } = "";

    [JsonPropertyName("agentVersion")]
    public string AgentVersion { get; set; } = "";

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "idle";

    [JsonPropertyName("statusText")]
    public string StatusText { get; set; } = "";

    [JsonPropertyName("currentTask")]
    public string CurrentTask { get; set; } = "";

    [JsonPropertyName("progress")]
    public int Progress { get; set; }

    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("elapsedSeconds")]
    public int ElapsedSeconds { get; set; }

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = "";

    [JsonPropertyName("machine")]
    public string Machine { get; set; } = "";

    [JsonPropertyName("events")]
    public List<RdpTaskEvent> Events { get; set; } = new();

    [JsonPropertyName("liveLogProtocol")]
    public int LiveLogProtocol { get; set; } = 1;

    [JsonPropertyName("liveLogError")]
    public string LiveLogError { get; set; } = "";

    [JsonPropertyName("candidateProcesses")]
    public List<RdpCandidateProcess> CandidateProcesses { get; set; } = new();
}

public sealed class LogFrame : AgentFrame
{
    [JsonIgnore]
    internal IReadOnlyList<AnalyzedTaskError> AnalysisErrors { get; set; } = Array.Empty<AnalyzedTaskError>();
    [JsonIgnore] internal string? WorkspaceSource { get; set; }
    internal bool AnalysisComplete { get; set; }
    internal string AnalysisModelIdentity { get; set; } = string.Empty;
    internal long AnalysisModelGeneration { get; set; }
    internal string? CaptureConnectionGeneration { get; set; }

    [JsonPropertyName("captureTail")]
    public ulong CaptureTail { get; set; }

    [JsonPropertyName("rawCaptureId")]
    public string RawCaptureId { get; set; } = string.Empty;

    [JsonIgnore]
    public string? ArchiveMessage { get; set; }

    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    [JsonPropertyName("time")]
    public string Time { get; set; } = "";

    [JsonPropertyName("taskName")]
    public string TaskName { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("level")]
    public string Level { get; set; } = "info";

    [JsonPropertyName("isAbnormal")]
    public bool IsAbnormal { get; set; }

    [JsonPropertyName("compact")]
    public bool Compact { get; set; }

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";
}

/// <summary>
/// <c>stats.records[]</c> 的一项：历史统计 + 脚本名。
///
/// <para>为什么单独一个类型，不直接用 <see cref="RuntimeHistoryItem"/>：那个类是
/// <c>runtime_history.json</c> 的字典<strong>值</strong>，名字是键；整批压进数组后
/// 名字就丢了，主控按现格式落盘会把所有脚本并成一条（P0 冻结时登记的缺口 #1）。
/// 这里显式带 <c>Name</c>，字段顺序即协议顺序，Rust 侧照抄。</para>
/// </summary>
public sealed class StatsRecord
{
    [JsonPropertyName("Name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("Count")]
    public int Count { get; set; }

    [JsonPropertyName("TotalSeconds")]
    public long TotalSeconds { get; set; }

    [JsonPropertyName("AverageSeconds")]
    public double AverageSeconds { get; set; }

    [JsonPropertyName("AverageText")]
    public string AverageText { get; set; } = "";

    [JsonPropertyName("LastSeconds")]
    public long LastSeconds { get; set; }

    [JsonPropertyName("LastText")]
    public string LastText { get; set; } = "";

    [JsonPropertyName("LastTime")]
    public string LastTime { get; set; } = "";

    /// <summary>从历史字典的一项造一条记录（名字取字典键）。</summary>
    public static StatsRecord From(string name, RuntimeHistoryItem item) => new()
    {
        Name = name ?? "",
        Count = item.Count,
        TotalSeconds = item.TotalSeconds,
        AverageSeconds = item.AverageSeconds,
        AverageText = item.AverageText,
        LastSeconds = item.LastSeconds,
        LastText = item.LastText,
        LastTime = item.LastTime,
    };

    /// <summary>还原成历史项（主控落盘时用；名字由调用方当键）。</summary>
    public RuntimeHistoryItem ToHistory() => new()
    {
        Count = Count,
        TotalSeconds = TotalSeconds,
        AverageSeconds = AverageSeconds,
        AverageText = AverageText,
        LastSeconds = LastSeconds,
        LastText = LastText,
        LastTime = LastTime,
    };
}

public sealed class StatsFrame : AgentFrame
{
    [JsonPropertyName("records")]
    public List<StatsRecord> Records { get; set; } = new();

    [JsonPropertyName("runs")]
    public List<RuntimeRecord>? Runs { get; set; }
}

public sealed class ShotFrame : AgentFrame
{
    [JsonIgnore] internal string? WorkspaceSource { get; set; }
    [JsonPropertyName("taskName")]
    public string TaskName { get; set; } = "";

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "";

    [JsonPropertyName("captureId")]
    public string CaptureId { get; set; } = "";

    [JsonPropertyName("mime")]
    public string Mime { get; set; } = "image/png";

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("data")]
    public string Data { get; set; } = "";
}

public sealed class PingFrame : AgentFrame
{
    [JsonPropertyName("t")]
    public long T { get; set; }
}

public sealed class ByeFrame : AgentFrame
{
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";
}

public sealed class SkyGestureFrame
{
    [JsonPropertyName("button")] public string Button { get; init; } = "left";
    [JsonPropertyName("count")] public int Count { get; init; } = 1;
    [JsonPropertyName("shift")] public bool Shift { get; init; }
    [JsonPropertyName("wheelX")] public int WheelX { get; init; }
    [JsonPropertyName("cursor")] public int[]? Cursor { get; init; }
    [JsonPropertyName("path")] public int[][]? Path { get; init; }
}

public sealed class WindowInputFrame
{
    [JsonPropertyName("skyGesture"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SkyGestureFrame? SkyGesture { get; init; }
    [JsonPropertyName("controlSource"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ControlSource { get; init; }
    [JsonPropertyName("action")] public string Action { get; init; } = "";
    [JsonPropertyName("binding")] public string? Binding { get; init; }
    [JsonPropertyName("frameSeq")] public long? FrameSeq { get; init; }
    [JsonPropertyName("leaseId")] public string? LeaseId { get; init; }
}

public sealed class McpCallFrame : AgentFrame
{
    [JsonPropertyName("op")] public string Op { get; set; } = "";
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("endX")] public int EndX { get; set; }
    [JsonPropertyName("endY")] public int EndY { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("maxWidth")] public int MaxWidth { get; set; }
    [JsonPropertyName("delta")] public int Delta { get; set; }
    [JsonPropertyName("scancode")] public int Scancode { get; set; }
    [JsonPropertyName("extended")] public bool Extended { get; set; }
    [JsonPropertyName("holdMs")] public int HoldMs { get; set; }
    [JsonPropertyName("button")] public string Button { get; set; } = "";
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("processExe")] public string? ProcessExe { get; set; }
    [JsonPropertyName("windowInput")] public WindowInputFrame? WindowInput { get; set; }
    [JsonPropertyName("afterInputSequence")] public long? AfterInputSequence { get; set; }
    [JsonPropertyName("diagnostics")] public bool Diagnostics { get; set; }
    [JsonPropertyName("frameTiming")] public bool FrameTiming { get; set; }
    [JsonPropertyName("excludeCursor")] public bool ExcludeCursor { get; set; }
}

public sealed class McpReplyFrame : AgentFrame
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = "";
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("sourceWidth")] public int SourceWidth { get; set; }
    [JsonPropertyName("sourceHeight")] public int SourceHeight { get; set; }
    [JsonPropertyName("frameSeq")] public long FrameSeq { get; set; }
    [JsonPropertyName("capturedAtMs")] public long CapturedAtMs { get; set; }
    [JsonPropertyName("data")] public string Data { get; set; } = "";
    [JsonPropertyName("windowBinding")] public string? WindowBinding { get; set; }
    [JsonPropertyName("frameTimingUs")] public long?[]? FrameTimingUs { get; set; }
    [JsonIgnore] internal InputExtensions Extensions { get; init; } = InputExtensions.None;
    [JsonIgnore] internal bool SkySampled { get; set; }
    [JsonIgnore] internal Dictionary<string, long?>? FrameDiagnostics { get; set; }
    [JsonIgnore] internal bool DeliveryUncertain { get; init; }
    [JsonIgnore] internal bool? CleanupConfirmed { get; init; }
}

public sealed class RelMouseFrame : AgentFrame
{
    [JsonPropertyName("dx")] public int Dx { get; set; }
    [JsonPropertyName("dy")] public int Dy { get; set; }
    [JsonPropertyName("wheel")] public int Wheel { get; set; }
    [JsonPropertyName("down")] public int Down { get; set; }
    [JsonPropertyName("up")] public int Up { get; set; }
    [JsonPropertyName("releaseAll")] public bool ReleaseAll { get; set; }
}

public static class AgentProtocol
{
    /// <summary>普通帧单行上限 1 MB。</summary>
    public const int MaxLineBytes = 1024 * 1024;

    /// <summary>截图帧单行上限 12 MB。</summary>
    public const int MaxShotLineBytes = 12 * 1024 * 1024;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    // 严格模式：键名大小写写错必须当场暴露。
    // 主控端读旧 config.json 时的 PropertyNameCaseInsensitive 不能带到这里，
    // 否则 Rust 侧把 phase 写成 Phase 会一路绿灯，直到某天收紧才炸。
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>
    /// 按协议规定的字段顺序输出：type、id 必须在最前。
    /// System.Text.Json 序列化继承类型时会把派生类字段排在基类字段之前，
    /// 直接用 JsonSerializer.Serialize(frame, frame.GetType()) 会让 type/id 落到行尾，
    /// 与 P0 黄金样本不逐字节一致。这里显式构造有序字典来固定顺序。
    /// </summary>
    public static string Serialize(AgentFrame frame)
    {
        var fields = new Dictionary<string, object?>
        {
            // 按帧类型自动确定 type，不依赖调用方记得给对象设 Type。
            // ping/pong 共用 PingFrame，只能取对象自己的值。
            ["type"] = TypeOf(frame),
            ["id"] = frame.Id,
        };

        switch (frame)
        {
            case ChallengeFrame f:
                fields["nonce"] = f.Nonce;
                break;
            case AuthFrame f:
                fields["mac"] = f.Mac;
                fields["agentNonce"] = f.AgentNonce;
                break;
            case HelloFrame f:
                if (f.RawLogV1) fields["rawLogV1"] = true;
                if (f.WorkspaceReplayV1) fields["workspaceReplayV1"] = true;
                if (f.WorkspaceCleanupV1) fields["workspaceCleanupV1"] = true;
                if (f.ConditionalQueueTerminal) fields["conditionalQueueTerminal"] = true;
                fields["agentVersion"] = f.AgentVersion;
                fields["impl"] = f.Impl;
                fields["user"] = f.User;
                fields["sessionId"] = f.SessionId;
                fields["integrity"] = f.Integrity;
                fields["pid"] = f.Pid;
                fields["lastCommandId"] = f.LastCommandId;
                if (!string.IsNullOrEmpty(f.ActiveCommandId)) fields["activeCommandId"] = f.ActiveCommandId;
                fields["lastPhase"] = f.LastPhase;
                fields["supportsPause"] = f.SupportsPause;
                break;
            case HelloOkFrame f:
                fields["serverVersion"] = f.ServerVersion;
                fields["heartbeatSeconds"] = f.HeartbeatSeconds;
                break;
            case HelloRejectFrame f:
                fields["reason"] = f.Reason;
                break;
            case CommandFrame f:
                if (f.RawLogV1) fields["rawLogV1"] = true;
                fields["createdAt"] = f.CreatedAt;
                fields["controllerUser"] = f.ControllerUser;
                fields["tasks"] = f.Tasks;
                fields["shutdownAfterDone"] = f.ShutdownAfterDone;
                fields["shutdownDelaySeconds"] = f.ShutdownDelaySeconds;
                fields["enableTimeoutScreenshot"] = f.EnableTimeoutScreenshot;
                if (f.EnableLogErrorScreenshot) fields["enableLogErrorScreenshot"] = true;
                if (f.EnableModelLogErrorScreenshot) fields["enableModelLogErrorScreenshot"] = true;
                fields["preWaitDoneForOrder"] = f.PreWaitDoneForOrder;
                fields["notifyOnTaskDone"] = f.NotifyOnTaskDone;
                fields["notifyOnAllDone"] = f.NotifyOnAllDone;
                if (f.IncludeStatsRuns) fields["includeStatsRuns"] = true;
                if (f.StallGuards is { Count: > 0 }) fields["stallGuards"] = f.StallGuards;
                break;
            case AckFrame f:
                fields["ok"] = f.Ok;
                break;
            case TaskStallFrame f:
                fields["requestId"] = f.RequestId; fields["index"] = f.Index; fields["attemptId"] = f.AttemptId;
                if (f is TaskStallFailFrame request)
                {
                    fields["ticket"] = request.Ticket; fields["observedMs"] = request.ObservedMs; fields["stableTiles"] = request.StableTiles;
                }
                else if (f is TaskStallReplyFrame reply) fields["result"] = reply.Result;
                break;
            case StopFrame f:
                fields["emergency"] = f.Emergency;
                if (f.StopScriptOnly) fields["stopScriptOnly"] = true;
                break;
            case SetPausedFrame f:
                fields["paused"] = f.Paused;
                if (f.PauseRevision.HasValue) fields["pauseRevision"] = f.PauseRevision.Value;
                break;
            case CaptureLogErrorFrame f:
                fields["taskName"] = f.TaskName;
                fields["captureId"] = f.CaptureId;
                fields["tailToken"] = f.TailToken;
                break;
            case StatusFrame f:
                if (!string.IsNullOrEmpty(f.TerminalOutcome)) fields["terminalOutcome"] = f.TerminalOutcome;
                if (f.Paused.HasValue) fields["paused"] = f.Paused.Value;
                if (f.PauseRevision.HasValue) fields["pauseRevision"] = f.PauseRevision.Value;
                fields["agentUser"] = f.AgentUser;
                fields["agentVersion"] = f.AgentVersion;
                fields["phase"] = f.Phase;
                fields["statusText"] = f.StatusText;
                fields["currentTask"] = f.CurrentTask;
                fields["progress"] = f.Progress;
                fields["total"] = f.Total;
                fields["elapsedSeconds"] = f.ElapsedSeconds;
                fields["updatedAt"] = f.UpdatedAt;
                fields["machine"] = f.Machine;
                fields["events"] = f.Events;
                fields["liveLogProtocol"] = f.LiveLogProtocol;
                fields["liveLogError"] = f.LiveLogError;
                fields["candidateProcesses"] = f.CandidateProcesses;
                break;
            case RawLogFrame f:
                fields["tail"] = f.Tail; fields["seq"] = f.Seq; fields["kind"] = f.Kind;
                fields["file"] = f.File; fields["offset"] = f.Offset; fields["name"] = f.Name;
                fields["data"] = f.Data; fields["complete"] = f.Complete;
                break;
            case LogFrame f:
                fields["seq"] = f.Seq;
                fields["time"] = f.Time;
                fields["taskName"] = f.TaskName;
                fields["message"] = f.Message;
                fields["level"] = f.Level;
                fields["isAbnormal"] = f.IsAbnormal;
                fields["compact"] = f.Compact;
                fields["kind"] = f.Kind;
                if (f.CaptureTail != 0) fields["captureTail"] = f.CaptureTail;
                if (!string.IsNullOrEmpty(f.RawCaptureId)) fields["rawCaptureId"] = f.RawCaptureId;
                break;
            case StatsFrame f:
                fields["records"] = f.Records;
                if (f.Runs is { Count: > 0 }) fields["runs"] = f.Runs;
                break;
            case ShotFrame f:
                fields["taskName"] = f.TaskName;
                fields["stage"] = f.Stage;
                if (!string.IsNullOrEmpty(f.CaptureId)) fields["captureId"] = f.CaptureId;
                fields["mime"] = f.Mime;
                fields["width"] = f.Width;
                fields["height"] = f.Height;
                fields["data"] = f.Data;
                break;
            case PingFrame f:
                fields["t"] = f.T;
                break;
            case ByeFrame f:
                fields["reason"] = f.Reason;
                break;
            case McpCallFrame f:
                fields["op"] = f.Op;
                fields["x"] = f.X;
                fields["y"] = f.Y;
                fields["endX"] = f.EndX;
                fields["endY"] = f.EndY;
                fields["width"] = f.Width;
                fields["height"] = f.Height;
                fields["maxWidth"] = f.MaxWidth;
                fields["delta"] = f.Delta;
                fields["scancode"] = f.Scancode;
                fields["extended"] = f.Extended;
                fields["holdMs"] = f.HoldMs;
                fields["button"] = f.Button;
                fields["key"] = f.Key;
                fields["text"] = f.Text;
                if (f.ProcessExe is not null) fields["processExe"] = f.ProcessExe;
                if (f.WindowInput is not null) fields["windowInput"] = f.WindowInput;
                if (f.AfterInputSequence is long sequence) fields["afterInputSequence"] = sequence;
                if (f.Diagnostics) fields["diagnostics"] = true;
                if (f.FrameTiming) fields["frameTiming"] = true;
                if (f.ExcludeCursor) fields["excludeCursor"] = true;
                break;
            case McpReplyFrame f:
                fields["ok"] = f.Ok;
                fields["error"] = f.Error;
                fields["width"] = f.Width;
                fields["height"] = f.Height;
                fields["sourceWidth"] = f.SourceWidth;
                fields["sourceHeight"] = f.SourceHeight;
                fields["frameSeq"] = f.FrameSeq;
                fields["capturedAtMs"] = f.CapturedAtMs;
                fields["data"] = f.Data;
                if (f.WindowBinding is not null) fields["windowBinding"] = f.WindowBinding;
                if (f.FrameTimingUs is not null) fields["frameTimingUs"] = f.FrameTimingUs;
                break;
            case RelMouseFrame f:
                if (f.Dx != 0) fields["dx"] = f.Dx;
                if (f.Dy != 0) fields["dy"] = f.Dy;
                if (f.Wheel != 0) fields["wheel"] = f.Wheel;
                if (f.Down != 0) fields["down"] = f.Down;
                if (f.Up != 0) fields["up"] = f.Up;
                if (f.ReleaseAll) fields["releaseAll"] = true;
                break;
            default:
                throw new InvalidDataException($"未知协议帧类型：{frame.GetType().Name}");
        }

        return JsonSerializer.Serialize(fields, WriteOptions);
    }

    private static string TypeOf(AgentFrame frame) => frame switch
    {
        ChallengeFrame => AgentMessageTypes.Challenge,
        AuthFrame => AgentMessageTypes.Auth,
        HelloFrame => AgentMessageTypes.Hello,
        HelloOkFrame => AgentMessageTypes.HelloOk,
        HelloRejectFrame => AgentMessageTypes.HelloReject,
        CommandFrame => AgentMessageTypes.Command,
        AckFrame => AgentMessageTypes.Ack,
        StatusFrame => AgentMessageTypes.Status,
        LogFrame => AgentMessageTypes.Log,
        RawLogFrame => AgentMessageTypes.RawLogV1,
        TaskStallFailFrame => "task_stall_fail",
        TaskStallReplyFrame => "task_stall_reply",
        StopFrame => AgentMessageTypes.Stop,
        SetPausedFrame => AgentMessageTypes.SetPaused,
        CaptureLogErrorFrame => "capture_log_error",
        StatsFrame => AgentMessageTypes.Stats,
        ShotFrame => AgentMessageTypes.Shot,
        PingFrame => string.IsNullOrEmpty(frame.Type) ? AgentMessageTypes.Ping : frame.Type,
        ByeFrame => AgentMessageTypes.Bye,
        McpCallFrame => AgentMessageTypes.McpCall,
        McpReplyFrame => AgentMessageTypes.McpReply,
        RelMouseFrame => AgentMessageTypes.RelMouse,
        _ => throw new InvalidDataException($"未知协议帧类型：{frame.GetType().Name}"),
    };

    private static HelloFrame DeserializeHello(JsonElement root)
    {
        using var filtered = new MemoryStream();
        using (var writer = new Utf8JsonWriter(filtered))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("masExecutor") || property.NameEquals("accountSid")) continue;
                property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return JsonSerializer.Deserialize<HelloFrame>(filtered.ToArray(), ReadOptions)!;
    }

    public static AgentFrame Deserialize(string line)
    {
        using var doc = JsonDocument.Parse(line);
        return DeserializeCore(doc.RootElement, line, ignoreLegacyMas: false)!;
    }

    internal static bool TryDeserializeFrame(string line, out AgentFrame? frame)
    {
        using var doc = JsonDocument.Parse(line);
        frame = DeserializeCore(doc.RootElement, line, ignoreLegacyMas: true);
        return frame is not null;
    }

    private static AgentFrame? DeserializeCore(JsonElement root, string line, bool ignoreLegacyMas)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("type", out var property) || property.ValueKind != JsonValueKind.String)
            throw new JsonException("协议帧缺少有效的 type 字段");
        var type = property.GetString();
        if (ignoreLegacyMas && type?.StartsWith("mas_", StringComparison.Ordinal) == true)
            return null;

        return type switch
        {
            AgentMessageTypes.Challenge => JsonSerializer.Deserialize<ChallengeFrame>(line, ReadOptions)!,
            AgentMessageTypes.Auth => JsonSerializer.Deserialize<AuthFrame>(line, ReadOptions)!,
            AgentMessageTypes.Hello => DeserializeHello(root),
            AgentMessageTypes.HelloOk => JsonSerializer.Deserialize<HelloOkFrame>(line, ReadOptions)!,
            AgentMessageTypes.HelloReject => JsonSerializer.Deserialize<HelloRejectFrame>(line, ReadOptions)!,
            AgentMessageTypes.Command => JsonSerializer.Deserialize<CommandFrame>(line, ReadOptions)!,
            AgentMessageTypes.Ack => JsonSerializer.Deserialize<AckFrame>(line, ReadOptions)!,
            AgentMessageTypes.Status => JsonSerializer.Deserialize<StatusFrame>(line, ReadOptions)!,
            AgentMessageTypes.Log => JsonSerializer.Deserialize<LogFrame>(line, ReadOptions)!,
            AgentMessageTypes.RawLogV1 => JsonSerializer.Deserialize<RawLogFrame>(line, ReadOptions)!,
            "task_stall_fail" => JsonSerializer.Deserialize<TaskStallFailFrame>(line, ReadOptions)!,
            "task_stall_reply" => JsonSerializer.Deserialize<TaskStallReplyFrame>(line, ReadOptions)!,
            AgentMessageTypes.Stop => JsonSerializer.Deserialize<StopFrame>(line, ReadOptions)!,
            AgentMessageTypes.SetPaused => JsonSerializer.Deserialize<SetPausedFrame>(line, ReadOptions)!,
            "capture_log_error" => JsonSerializer.Deserialize<CaptureLogErrorFrame>(line, ReadOptions)!,
            AgentMessageTypes.Stats => JsonSerializer.Deserialize<StatsFrame>(line, ReadOptions)!,
            AgentMessageTypes.Shot => JsonSerializer.Deserialize<ShotFrame>(line, ReadOptions)!,
            AgentMessageTypes.Ping or AgentMessageTypes.Pong => JsonSerializer.Deserialize<PingFrame>(line, ReadOptions)!,
            AgentMessageTypes.Bye => JsonSerializer.Deserialize<ByeFrame>(line, ReadOptions)!,
            AgentMessageTypes.McpCall => JsonSerializer.Deserialize<McpCallFrame>(line, ReadOptions)!,
            AgentMessageTypes.McpReply => JsonSerializer.Deserialize<McpReplyFrame>(line, ReadOptions)!,
            AgentMessageTypes.RelMouse => JsonSerializer.Deserialize<RelMouseFrame>(line, ReadOptions)!,
            _ => throw new InvalidDataException("未知协议消息类型"),
        };
    }

    public static int LimitFor(string type) =>
        type is AgentMessageTypes.Shot or AgentMessageTypes.McpReply ? MaxShotLineBytes : MaxLineBytes;
}

/// <summary>
/// NDJSON 分帧读取。粘包与拆包都统一处理；只返回以换行结尾的完整帧。
/// </summary>
public sealed class AgentFrameReader
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);
    private readonly Stream _stream;
    private readonly ArrayBufferWriter<byte> _pending = new();
    private readonly byte[] _chunk = new byte[8192];
    private int _position;
    private int _length;

    public AgentFrameReader(Stream stream) => _stream = stream;

    /// <summary>返回 null 表示对端正常关闭；残余字节没有换行则抛异常。</summary>
    public string? ReadLine() => ReadLineCoreAsync(useAsync: false, CancellationToken.None).GetAwaiter().GetResult();

    internal ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        ReadLineCoreAsync(useAsync: true, cancellationToken);

    private async ValueTask<string?> ReadLineCoreAsync(bool useAsync, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position < _length)
            {
                if (ConsumeChunk() is { } line) return line;
            }

            _length = useAsync
                ? await _stream.ReadAsync(_chunk.AsMemory(), cancellationToken).ConfigureAwait(false)
                : _stream.Read(_chunk, 0, _chunk.Length);
            _position = 0;
            if (_length == 0)
            {
                if (_pending.WrittenCount == 0) return null;
                throw new AgentFrameReadException("frame-truncated", _pending.WrittenCount);
            }
        }
    }

    private string? ConsumeChunk()
    {
        var unread = _chunk.AsSpan(_position, _length - _position);
        var newline = unread.IndexOf((byte)'\n');
        var part = newline < 0 ? unread : unread[..newline];
        var count = _pending.WrittenCount + part.Length;
        if (count > AgentProtocol.MaxShotLineBytes)
            throw new AgentFrameReadException("frame-oversize", count);

        if (newline < 0)
        {
            _pending.Write(part);
            _position = _length;
            return null;
        }

        _position += newline + 1;
        try
        {
            if (_pending.WrittenCount == 0) return Utf8.GetString(part);
            _pending.Write(part);
            return Utf8.GetString(_pending.WrittenSpan);
        }
        catch (DecoderFallbackException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.agent-protocol.consume-chunk.73b3fad1", handledRoute: true);
            throw new AgentFrameReadException("frame-invalid-utf8", count, error);
        }
        finally { _pending.ResetWrittenCount(); }
    }

    public AgentFrame? ReadFrame()
    {
        while (true)
        {
            var line = ReadLine();
            if (line is null) return null;
            if (AgentProtocol.TryDeserializeFrame(line, out var frame)) return frame;
            FailureLog.Write("agent-protocol.legacy-mas-frame-ignored", level: FailureLog.Level.Info, coalesce: true);
        }
    }

    public async ValueTask<AgentFrame?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) return null;
            if (AgentProtocol.TryDeserializeFrame(line, out var frame)) return frame;
            FailureLog.Write("agent-protocol.legacy-mas-frame-ignored", level: FailureLog.Level.Info, coalesce: true);
        }
    }
}

internal sealed class AgentFrameReadException(string reason, int byteCount, Exception? inner = null) : IOException(reason, inner)
{
    public string Reason { get; } = reason;
    public int ByteCount { get; } = byteCount;
}

// One request only. Started without Flushed is always delivery-uncertain.
internal sealed class AgentWriteProgress(Action flushed, Action? starting = null)
{
    private int _state;
    internal bool Started => Volatile.Read(ref _state) != 0;
    internal bool Flushed => Volatile.Read(ref _state) == 2;
    internal void Begin() { Volatile.Write(ref _state, 1); starting?.Invoke(); }
    internal void Commit()
    {
        if (Interlocked.CompareExchange(ref _state, 2, 1) == 1) flushed();
    }
}

/// <summary>写端独占。多线程交叉写会把两行 JSON 拼成一行废帧。</summary>
public sealed class AgentFrameWriter
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AgentFrameWriter(Stream stream) => _stream = stream;

    public void Write(AgentFrame frame) => Write(frame, null);

    internal void Write(AgentFrame frame, Action? beforeWrite)
    {
        var bytes = Encoding.UTF8.GetBytes(AgentProtocol.Serialize(frame) + "\n");
        _gate.Wait();
        try
        {
            beforeWrite?.Invoke();
            _stream.Write(bytes, 0, bytes.Length);
            _stream.Flush();
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> WriteAsync(AgentFrame frame, Func<bool> canSend, Action abort, CancellationToken cancellation, AgentWriteProgress? progress = null)
    {
        var bytes = Encoding.UTF8.GetBytes(AgentProtocol.Serialize(frame) + "\n");
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!canSend()) return false;
            try
            {
                progress?.Begin();
                await _stream.WriteAsync(bytes.AsMemory(), cancellation).ConfigureAwait(false);
                await _stream.FlushAsync(cancellation).ConfigureAwait(false);
                progress?.Commit();
                return true;
            }
            catch
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.agent-protocol.write-async.cf3bae8a", handledRoute: true);
                // An interrupted write may have left half of a JSON line on this connection.
                abort();
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    internal void TryWrite(AgentFrame frame)
    {
        if (!_gate.Wait(0)) return;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(AgentProtocol.Serialize(frame) + "\n");
            _stream.Write(bytes, 0, bytes.Length);
            _stream.Flush();
        }
        finally { _gate.Release(); }
    }
}

internal sealed record InputExtensions(bool InputDiagnostics, bool MoveSync, bool FrameDiagnostics)
{
    internal const string Probe = "window_input_extensions_v1";
    internal static readonly InputExtensions None = new(false, false, false);

    internal static InputExtensions Parse(Dictionary<string, JsonElement>? fields)
    {
        if (fields == null || !fields.TryGetValue("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var n) || n != 1) return None;
        bool Has(string name) => fields.TryGetValue(name, out var field) && field.ValueKind == JsonValueKind.True;
        return new(Has("input_diagnostics"), Has("move_frame_sync"), Has("frame_diagnostics"));
    }
}
