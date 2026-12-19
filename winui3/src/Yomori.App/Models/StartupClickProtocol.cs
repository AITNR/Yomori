using System.Collections.Generic;
using System.Runtime.Serialization;

namespace Yomori.Models;

/// <summary>隔离 UIA 助手与主控/会话代理之间的受限 JSON 协议。</summary>
[DataContract]
public sealed class StartupClickRequest
{
    [DataMember(Name = "id", Order = 0)] public string Id { get; set; } = string.Empty;
    [DataMember(Name = "action", Order = 1)] public string Action { get; set; } = string.Empty;
    [DataMember(Name = "x", Order = 2)] public int X { get; set; }
    [DataMember(Name = "y", Order = 3)] public int Y { get; set; }
    [DataMember(Name = "targetPid", Order = 4)] public int TargetPid { get; set; }
    [DataMember(Name = "timeoutMs", Order = 5)] public int TimeoutMs { get; set; }
    [DataMember(Name = "cancelPath", Order = 6)] public string CancelPath { get; set; } = string.Empty;
    [DataMember(Name = "attemptPath", Order = 7)] public string AttemptPath { get; set; } = string.Empty;
    [DataMember(Name = "target", Order = 8, EmitDefaultValue = false)] public StartupClickTargetData? Target { get; set; }
    [DataMember(Name = "excludePid", Order = 9, EmitDefaultValue = false)] public int ExcludePid { get; set; }
}

[DataContract]
public sealed class StartupClickTargetData
{
    [DataMember(Name = "enabled", Order = 0)] public bool Enabled { get; set; }
    [DataMember(Name = "windowTitle", Order = 1)] public string WindowTitle { get; set; } = string.Empty;
    [DataMember(Name = "buttonName", Order = 2)] public string ButtonName { get; set; } = string.Empty;
    [DataMember(Name = "windowProcessPath", Order = 3)] public string WindowProcessPath { get; set; } = string.Empty;
    [DataMember(Name = "windowClass", Order = 4)] public string WindowClass { get; set; } = string.Empty;
    [DataMember(Name = "buttonAutomationId", Order = 5)] public string ButtonAutomationId { get; set; } = string.Empty;
    [DataMember(Name = "buttonControlType", Order = 6)] public string ButtonControlType { get; set; } = string.Empty;
    [DataMember(Name = "buttonClass", Order = 7)] public string ButtonClass { get; set; } = string.Empty;
    [DataMember(Name = "buttonPath", Order = 8)] public List<StartupClickPathPartData> ButtonPath { get; set; } = new();
    [DataMember(Name = "locationX", Order = 9, EmitDefaultValue = false)] public double? LocationX { get; set; }
    [DataMember(Name = "locationY", Order = 10, EmitDefaultValue = false)] public double? LocationY { get; set; }
    [DataMember(Name = "clientWidth", Order = 11)] public int ClientWidth { get; set; }
    [DataMember(Name = "clientHeight", Order = 12)] public int ClientHeight { get; set; }
    [DataMember(Name = "dpi", Order = 13)] public uint Dpi { get; set; }
    [DataMember(Name = "windowKeywords", Order = 14, EmitDefaultValue = false)] public string? WindowKeywords { get; set; }
    [DataMember(Name = "buttonFrameworkId", Order = 15, EmitDefaultValue = false)] public string? ButtonFrameworkId { get; set; }
    [DataMember(Name = "matchExecutableName", Order = 16, EmitDefaultValue = false)] public bool MatchExecutableName { get; set; }
}

[DataContract]
public sealed class StartupClickPathPartData
{
    [DataMember(Name = "type", Order = 0)] public string Type { get; set; } = string.Empty;
    [DataMember(Name = "automationId", Order = 1)] public string AutomationId { get; set; } = string.Empty;
    [DataMember(Name = "name", Order = 2)] public string Name { get; set; } = string.Empty;
    [DataMember(Name = "class", Order = 3)] public string Class { get; set; } = string.Empty;
}

[DataContract]
public sealed class StartupClickResponse
{
    [DataMember(Name = "id", Order = 0)] public string Id { get; set; } = string.Empty;
    [DataMember(Name = "code", Order = 1)] public string Code { get; set; } = string.Empty;
    [DataMember(Name = "message", Order = 2)] public string Message { get; set; } = string.Empty;
    [DataMember(Name = "windowTitle", Order = 3)] public string WindowTitle { get; set; } = string.Empty;
    [DataMember(Name = "windowProcessPath", Order = 4)] public string WindowProcessPath { get; set; } = string.Empty;
    [DataMember(Name = "windowClass", Order = 5)] public string WindowClass { get; set; } = string.Empty;
    [DataMember(Name = "buttonName", Order = 6)] public string ButtonName { get; set; } = string.Empty;
    [DataMember(Name = "buttonAutomationId", Order = 7)] public string ButtonAutomationId { get; set; } = string.Empty;
    [DataMember(Name = "buttonControlType", Order = 8)] public string ButtonControlType { get; set; } = string.Empty;
    [DataMember(Name = "buttonClass", Order = 9)] public string ButtonClass { get; set; } = string.Empty;
    [DataMember(Name = "buttonPath", Order = 10)] public List<StartupClickPathPartData> ButtonPath { get; set; } = new();
    [DataMember(Name = "locationX", Order = 11, EmitDefaultValue = false)] public double? LocationX { get; set; }
    [DataMember(Name = "locationY", Order = 12, EmitDefaultValue = false)] public double? LocationY { get; set; }
    [DataMember(Name = "clientWidth", Order = 13)] public int ClientWidth { get; set; }
    [DataMember(Name = "clientHeight", Order = 14)] public int ClientHeight { get; set; }
    [DataMember(Name = "dpi", Order = 15)] public uint Dpi { get; set; }
    [DataMember(Name = "buttonFrameworkId", Order = 16)] public string ButtonFrameworkId { get; set; } = string.Empty;
}
