using System.Security.Principal;
using System.Xml.Linq;
using Yomori.Models;
using Yomori.Services;
using static Yomori.Services.AgentTaskInspection;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    // Observe the product slots and the exact logon task. A manually connected
    // listener can be ready even if there is no permanent installation.
    internal string LogonTaskName => TaskName(_target.Account, Channel);
    public sealed record InstallationCheck(string Payload, string Logon, bool DeploymentVerified = false);
    public InstallationCheck InspectInstallation(bool ambiguous)
    {
        var workspaceTask = ReadWorkspaceTask(WorkspaceTask);
        if (workspaceTask.Status == TaskXmlQueryStatus.Found)
        {
            try
            {
                if (MatchesDeployment(workspaceTask.Xml, LocalSid()))
                    return new("独立工作区代理、回放组件和密钥匹配", "独立登录任务、目标账户和触发器匹配", DeploymentVerified: true);
            }
            catch (Exception error) when (error is IdentityNotMappedException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("workspace.agent-inspection-deployment", code: error.HResult, localOnly: true);
            }
            return new("未能确认工作区副本", "独立登录任务或副本不匹配，请核对目标账户、权限和文件");
        }
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Yomori");
        var paths = new[] { "agent", "agent_b" }.Select(slot => Path.Combine(root, slot, "Yomori.Agent.exe"));
        var shipped = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "agent-rust", "Yomori.Agent.exe"));
        var candidates = paths.Where(ValidSlot).ToArray();
        var canCompare = AgentPayloadIdentity.CompleteRustBundle(shipped);
        var usable = candidates.Where(exe => canCompare && AgentPayloadIdentity.CompleteRustBundle(exe) &&
            AgentPayloadIdentity.Matches(shipped, exe, Channel)).ToArray();
        var payload = !canCompare ? "随包 Rust 代理或回放组件不完整，无法核对已部署版本" :
            candidates.Length == 0 ? "未找到可读取的 Rust 代理副本或标记" :
            usable.Length == 0 ? "已部署代理或回放组件与随包文件不一致，请核对部署" :
            $"与随包代理及回放组件一致的副本有 {usable.Length} 个";
        if (ambiguous) return new(payload, "多个通道对应同名登录任务，请核对账户和通道标识");
        var task = ReadLocalTaskXml(LogonTaskName);
        if (task.Status == TaskXmlQueryStatus.NotFound) return new(payload, "未找到此通道的登录任务");
        if (task.Status != TaskXmlQueryStatus.Found) return new(payload, "无法读取任务计划，请检查权限和计划服务");
        var check = ReadLogonTask(task.Xml, Port, RdpTargets.AgentLoopbackHost);
        if (!check.Enabled) return new(payload, check.Problem switch
        {
            LogonTaskProblem.TaskDisabled => "登录任务已禁用",
            LogonTaskProblem.LogonTriggerMissing => "缺少登录触发器",
            LogonTaskProblem.LogonTriggerDisabled => "登录触发器已禁用",
            LogonTaskProblem.EndpointMismatch => "登录任务回连地址或端口不符",
            LogonTaskProblem.CommandMissing => "登录任务缺少启动程序",
            _ => "无法解析登录任务"
        });
        if (!usable.Contains(check.Command!, StringComparer.OrdinalIgnoreCase))
            return new(payload, "登录任务指向的副本未通过随包核验，请检查该通道的部署");
        var definition = XDocument.Parse(task.Xml.Trim().TrimStart('\uFEFF')).Root!;
        var ns = definition.Name.Namespace;
        var principal = definition.Element(ns + "Principals")?.Elements().ToArray() ?? [];
        var triggers = definition.Element(ns + "Triggers")?.Elements().ToArray() ?? [];
        var actions = definition.Element(ns + "Actions")?.Elements().ToArray() ?? [];
        if (actions.Length != 1 || actions[0].Element(ns + "Arguments")?.Value.Trim() != RdpTargets.BuildAgentConnectArguments(RdpTargets.AgentLoopbackHost, Port))
            return new(payload, "登录任务包含额外操作或启动参数不匹配");
        if (principal.Length != 1 || principal[0].Element(ns + "RunLevel")?.Value != "HighestAvailable" ||
            principal[0].Element(ns + "LogonType")?.Value != "InteractiveToken")
            return new(payload, "请核对登录任务的交互登录与最高权限设置");
        var account = QualifiedUser(_target.Account);
        bool MatchesUser(XElement element)
        {
            var user = element.Element(ns + "UserId")?.Value.Trim();
            if (string.Equals(user, account, StringComparison.OrdinalIgnoreCase)) return true;
            if (user?.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) != true ||
                !account.StartsWith(Environment.MachineName + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                var sid = new NTAccount(account).Translate(typeof(SecurityIdentifier));
                return string.Equals(sid.Value, user, StringComparison.OrdinalIgnoreCase);
            }
            catch (IdentityNotMappedException error)
            {
                FailureLog.Write("workspace.agent-inspection-account", error, Channel, localOnly: true);
                return false;
            }
        }
        if (triggers.Length != 1 || !MatchesUser(triggers[0]) || !MatchesUser(principal[0]))
            return new(payload, "无法确认登录任务和触发器均属于目标账户，请核对任务计划");
        return new(payload, "登录任务、触发器和启动参数匹配");

        bool ValidSlot(string exe)
        {
            try
            {
                var folder = Path.GetDirectoryName(exe)!;
                var marker = Path.Combine(folder, "agent_impl.txt");
                foreach (var path in new[] { root, folder, exe, marker }) Workspace.CheckPath(path);
                return File.Exists(exe) && new FileInfo(exe).Length > 0 && File.Exists(marker) && new FileInfo(marker).Length <= 64 &&
                    string.Equals(File.ReadAllText(marker).Trim(), "rust", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("workspace.agent-inspection", error, Channel, localOnly: true);
                return false;
            }
        }
    }
}
