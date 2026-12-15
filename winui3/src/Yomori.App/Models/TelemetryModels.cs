// -*- coding: utf-8 -*-
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Yomori.Models;

/// <summary>系统版本档案。字段与计划书 §4.2 的 os 节点一致。</summary>
public sealed class TelemetryOsProfile
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("display_version")] public string? DisplayVersion { get; set; }
    [JsonPropertyName("build")] public int Build { get; set; }
    [JsonPropertyName("ubr")] public int Ubr { get; set; }
    [JsonPropertyName("arch")] public string? Arch { get; set; }
    [JsonPropertyName("edition")] public string? Edition { get; set; }
    [JsonPropertyName("lang")] public string? Lang { get; set; }
}

public sealed class TelemetryScreenProfile
{
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("scale")] public int Scale { get; set; }
    [JsonPropertyName("monitors")] public int Monitors { get; set; }
}

public sealed class TelemetryDriveProfile
{
    [JsonPropertyName("total_gb")] public int TotalGb { get; set; }
    [JsonPropertyName("free_gb")] public int FreeGb { get; set; }
}

public sealed class TelemetryHardwareProfile
{
    [JsonPropertyName("cpu")] public string? Cpu { get; set; }
    [JsonPropertyName("cpu_logical")] public int CpuLogical { get; set; }
    [JsonPropertyName("ram_mb")] public int RamMb { get; set; }
    [JsonPropertyName("gpus")] public List<string>? Gpus { get; set; }
    [JsonPropertyName("screen")] public TelemetryScreenProfile? Screen { get; set; }
    [JsonPropertyName("system_drive")] public TelemetryDriveProfile? SystemDrive { get; set; }
}

public sealed class TelemetryProfilePayload
{
    [JsonPropertyName("os")] public TelemetryOsProfile? Os { get; set; }
    [JsonPropertyName("hardware")] public TelemetryHardwareProfile? Hardware { get; set; }
}

public sealed class TelemetryCumulative
{
    [JsonPropertyName("first_seen")] public string? FirstSeen { get; set; }
    [JsonPropertyName("total_seconds")] public long TotalSeconds { get; set; }
    [JsonPropertyName("total_sessions")] public long TotalSessions { get; set; }
    [JsonPropertyName("total_days")] public long TotalDays { get; set; }
}

public sealed class TelemetrySessionPayload
{
    [JsonPropertyName("started_at")] public string? StartedAt { get; set; }
    [JsonPropertyName("ended_at")] public string? EndedAt { get; set; }
    [JsonPropertyName("duration_s")] public long DurationSeconds { get; set; }
    [JsonPropertyName("abnormal_close")] public bool AbnormalClose { get; set; }
    [JsonPropertyName("cumulative")] public TelemetryCumulative? Cumulative { get; set; }
}

public sealed class TelemetryFeaturePayload
{
    [JsonPropertyName("pages")] public Dictionary<string, int>? Pages { get; set; }
    [JsonPropertyName("task_runs")] public int TaskRuns { get; set; }
    [JsonPropertyName("rdp_connects")] public int RdpConnects { get; set; }
}

public sealed class TelemetryCrashPayload
{
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("exception_type")] public string? ExceptionType { get; set; }
    [JsonPropertyName("module")] public string? Module { get; set; }
    [JsonPropertyName("count")] public int Count { get; set; }
}

public sealed class TelemetryFailureOperation
{
    [JsonPropertyName("operation")] public string? Operation { get; set; }
    [JsonPropertyName("level")] public string? Level { get; set; }
    [JsonPropertyName("code")] public int? Code { get; set; }
    [JsonPropertyName("count")] public int Count { get; set; }
}

public sealed class TelemetryFailureOpsPayload
{
    [JsonPropertyName("operations")] public List<TelemetryFailureOperation>? Operations { get; set; }
}

/// <summary>事件信封（计划书 §4.1）。payload 保持原始 JSON 文本，避免再序列化时丢字段。</summary>
public sealed class TelemetryEvent
{
    [JsonPropertyName("event_id")] public string EventId { get; set; } = string.Empty;
    [JsonPropertyName("install_id")] public string InstallId { get; set; } = string.Empty;
    [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("client_version")] public string? ClientVersion { get; set; }
    [JsonPropertyName("occurred_at")] public string OccurredAt { get; set; } = string.Empty;
    [JsonPropertyName("payload")] public object Payload { get; set; } = new object();
}

/// <summary>本地会话状态（state.json）。</summary>
public sealed class TelemetryState
{
    [JsonPropertyName("install_id")] public string? InstallId { get; set; }
    [JsonPropertyName("first_seen")] public string? FirstSeen { get; set; }
    [JsonPropertyName("total_seconds")] public long TotalSeconds { get; set; }
    [JsonPropertyName("total_sessions")] public long TotalSessions { get; set; }
    [JsonPropertyName("total_days")] public long TotalDays { get; set; }
    [JsonPropertyName("last_active_day")] public string? LastActiveDay { get; set; }
    [JsonPropertyName("last_upload_at")] public string? LastUploadAt { get; set; }
    [JsonPropertyName("active_session")] public TelemetryActiveSession? ActiveSession { get; set; }
    [JsonPropertyName("pages")] public Dictionary<string, int>? Pages { get; set; }
    [JsonPropertyName("task_runs")] public int TaskRuns { get; set; }
    [JsonPropertyName("rdp_connects")] public int RdpConnects { get; set; }
    [JsonPropertyName("feature_baseline")] public int FeatureBaseline { get; set; }
    [JsonPropertyName("crash_counts")] public Dictionary<string, int>? CrashCounts { get; set; }
    [JsonPropertyName("failure_counts")] public Dictionary<string, int>? FailureCounts { get; set; }
    [JsonPropertyName("failure_codes")] public Dictionary<string, int>? FailureCodes { get; set; }
}

public sealed class TelemetryActiveSession
{
    [JsonPropertyName("sid")] public string Sid { get; set; } = string.Empty;
    [JsonPropertyName("started_at")] public string StartedAt { get; set; } = string.Empty;
    [JsonPropertyName("last_beat_at")] public string LastBeatAt { get; set; } = string.Empty;
    [JsonPropertyName("accumulated_seconds")] public long AccumulatedSeconds { get; set; }
}

/// <summary>install.json：安装标识，独立于 state，关闭开关时保留。</summary>
public sealed class TelemetryInstall
{
    [JsonPropertyName("install_id")] public string InstallId { get; set; } = string.Empty;
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = string.Empty;
}

