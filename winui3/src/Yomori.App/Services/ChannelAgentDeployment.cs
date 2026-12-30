// -*- coding: utf-8 -*-
using System.Collections.Generic;
using Yomori.Models;
using Check = Yomori.Services.AgentStartGate.Check;

namespace Yomori.Services;

/// <summary>Explicitly authorized local readiness repair; never called by the read-only probe.</summary>
internal static class ChannelAgentDeployment
{
    internal static string RepairLocal(IReadOnlyList<Check> gaps)
    {
        var targets = new List<AgentAutoStartTask.AutoStartTarget>();
        Check? missingPayload = null;
        foreach (var gap in gaps)
        {
            if (!gap.IsLocal) continue;
            var target = gap.Channel;
            // A repair cannot become a remote mutation through a contradictory diagnostic result.
            if (!RdpTargets.IsLocal(RdpTargets.Normalize(target.Host)) || gap.Ready) continue;
            targets.Add(new AgentAutoStartTask.AutoStartTarget(target.User, target.AgentPort, target.TaskChannelId));
            if (gap.DeploymentIssue is not null) missingPayload ??= gap;
        }

        if (targets.Count == 0) return string.Empty;
        if (missingPayload is { } missing)
        {
            var target = missing.Channel;
            RdpSessionService.DeployAgent(out var message, target.BridgePath, target.User,
                target.AgentPort, targets);
            return message;
        }

        return RdpSessionService.RegisterAgentAutoStartForGate(targets);
    }
}
