using System.Security.Cryptography;
using System.Xml.Linq;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private static bool CreateAgentLogin(AgentTarget target, string payload, string arguments) =>
        AgentAutoStartTask.TryCreateProductTask(new(target.User, target.Port, target.Id), payload, arguments,
            AgentAutoStartTask.OwnerTagForConfigPath(AppPaths.ConfigPath));

    private static AgentInspection InspectAgent(AgentTarget target)
    {
        if (!target.Local) return new("remote_requires_local_check", null, null, null, null, null, null, null, null);
        if (!target.Configured || !target.Enabled)
            return new("channel_not_ready", null, null, null, null, null, null, null, null);
        var exists = RdpSessionService.UserExists(target.User);
        var enabled = RdpSessionService.IsRemoteDesktopEnabled();
        var session = exists ? RdpSessionService.FindSession(target.User) : null;
        AgentInspection Result(string state, string? verified = null, string? digest = null, string? args = null) =>
            new(state, exists, enabled, verified is not null, verified, digest,
                session is { Id: > 0 } ? session.Id : null, session?.State.ToString(), args);
        if (!exists) return Result("target_unavailable");
        var arguments = RdpTargets.BuildAgentAutoStartArguments(target.Port);
        if (arguments is null) return Result("channel_port_unavailable");
        if (RdpSessionService.FindCurrentAgentPayload() is not { } payload || !PlainPayload(payload))
            return Result("payload_requires_ui");
        using var file = new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.Read);
        var digest = Convert.ToHexString(SHA256.HashData(file));
        var owner = AgentAutoStartTask.OwnerTagForConfigPath(AppPaths.ConfigPath);
        var name = AgentAutoStartTask.TaskName(target.User, target.Id);
        var state = AgentAutoStartTask.QueryTaskXml(name, out var xml, out _, target.Id);
        if (state == AgentTaskInspection.TaskXmlQueryStatus.Error) return Result("ownership_unverified", payload, digest);
        if (state == AgentTaskInspection.TaskXmlQueryStatus.Found)
        {
            return Result(IsRegisteredProduct(xml, target, owner, payload, arguments)
                ? "registered" : "existing_task_requires_ui", payload, digest, arguments);
        }
        return Result(RdpSessionService.IsElevated ? "can_register" : "administrator_requires_ui", payload, digest, arguments);
    }

    private static bool IsRegisteredProduct(string xml, AgentTarget target, string owner, string payload, string arguments)
    {
        if (!AgentAutoStartTask.IsOwnedByConfig(xml, owner) ||
            !AgentTaskInspection.ReadLogonTask(xml, target.Port, "127.0.0.1").Enabled) return false;
        var root = XDocument.Parse(xml.TrimStart('\uFEFF')).Root!;
        var ns = root.Name.Namespace;
        var actions = root.Element(ns + "Actions")?.Elements().ToArray();
        var triggers = root.Element(ns + "Triggers")?.Elements().ToArray();
        return actions is [var exec] && exec.Name == ns + "Exec" && triggers is [var logon] && logon.Name == ns + "LogonTrigger"
            && string.Equals(exec.Element(ns + "Command")?.Value.Trim(), payload, StringComparison.OrdinalIgnoreCase)
            && string.Equals(exec.Element(ns + "Arguments")?.Value.Trim(), arguments, StringComparison.Ordinal);
    }

    private static bool PlainPayload(string path)
    {
        var file = new FileInfo(path);
        if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return false;
        for (var dir = file.Directory; dir is not null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }
}
