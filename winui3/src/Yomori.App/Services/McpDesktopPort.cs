using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

// The video publisher must recheck the actual instances, not a serialized copy of the client.
internal sealed record McpDesktopPort(
    Func<RdpConfig> Settings,
    Func<RdpChannel, AgentSessionServer?> FindExistingAgentServer,
    Func<string?, MstscaxSurfaceState?> MstscaxState,
    Func<string?, RdpEmbeddedClient?> GetSurfaceClient,
    Func<string?, bool> IsMstscaxInputLocked,
    Func<string?, bool> IsSurfaceInputLocked,
    Func<string, Task<(bool Started, string Error)>> Connect,
    Action<string> Disconnect,
    Action<Action> Subscribe,
    Action<Action> Unsubscribe,
    Func<bool> RefreshAutomationGates)
{
    internal bool IsDirectGpuMode => ClientModes.IsDirectGpu(Settings().ClientMode);
}

internal sealed record McpPanelSnapshot(bool Running, bool Abnormal, string Status, string Current,
    string Progress, string Elapsed, string Reason);

internal sealed record McpStatusPort(Func<bool, McpPanelSnapshot> Read, Func<int, List<string>> RecentLogs);
