namespace Yomori.Services;

public static partial class AgentStartGate
{
    internal readonly record struct Target(string Name, string Host, string User, string TaskChannelId,
        int AgentPort, string? BridgePath, bool AllowLegacyTask);

    internal readonly record struct Check(Target Channel, bool IsLocal, string? DeploymentIssue, string? AutoStartIssue)
    {
        public bool Ready => DeploymentIssue is null && AutoStartIssue is null;
    }
}
