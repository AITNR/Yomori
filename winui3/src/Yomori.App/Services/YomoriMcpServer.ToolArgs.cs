using System.Text.Json.Serialization;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private sealed record ToolArgs
    {
        [JsonPropertyName("day")] public string? Day { get; init; }
        [JsonPropertyName("rule")] public string? Rule { get; init; }
        [JsonPropertyName("slot_id")] public string? SlotId { get; init; }
        [JsonPropertyName("expected_revision")] public long? Revision { get; init; }
        [JsonPropertyName("all_channels")] public bool? AllChannels { get; init; }
        [JsonPropertyName("step_indices")] public int[]? StepIndices { get; init; }
        [JsonPropertyName("channel")] public string? Channel { get; init; }
        [JsonPropertyName("channel_id")] public string? ChannelId { get; init; }
        [JsonPropertyName("process_exe")] public string? ProcessExe { get; init; }
        [JsonPropertyName("diagnosticId")] public string? DiagnosticId { get; init; }
        [JsonPropertyName("task")] public string? Task { get; init; }
        [JsonPropertyName("tasks")] public string[]? Tasks { get; init; }
        [JsonPropertyName("stop_script_only")] public bool? StopScriptOnly { get; init; }
        [JsonPropertyName("exclude_cursor")] public bool? ExcludeCursor { get; init; }
        [JsonPropertyName("view")] public string? View { get; init; }
        [JsonPropertyName("request_id")] public string? RequestId { get; init; }
        [JsonPropertyName("batch_id")] public string? BatchId { get; init; }
        [JsonPropertyName("run_id")] public string? RunId { get; init; }
        [JsonPropertyName("detail")] public bool? Detail { get; init; }
        [JsonPropertyName("after_seq")] public long? AfterSeq { get; init; }
        [JsonPropertyName("timeout_ms")] public int? TimeoutMs { get; init; }
        [JsonPropertyName("limit")] public int? Limit { get; init; }
        [JsonPropertyName("cursor")] public string? Cursor { get; init; }
        [JsonPropertyName("log_lines")] public int? LogLines { get; init; }
        [JsonPropertyName("disconnect")] public bool? Disconnect { get; init; }
        [JsonPropertyName("stop_queue")] public bool? StopQueue { get; init; }
        [JsonPropertyName("xywh")] public int[]? Xywh { get; init; }
        [JsonPropertyName("max_width")] public int? MaxWidth { get; init; }
        [JsonPropertyName("action")] public string? Action { get; init; }
        [JsonIgnore] public string? EffectiveChannel => !string.IsNullOrWhiteSpace(Channel) ? Channel : ChannelId;
    }

}
