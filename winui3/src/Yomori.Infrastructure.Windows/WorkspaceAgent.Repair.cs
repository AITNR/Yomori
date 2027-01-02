using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Yomori.Models;
using Yomori.Services;
using static Yomori.Services.AgentTaskInspection;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    private string DeploymentId => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        _workspace.Root + "|" + Channel + "|" + _target.Account))).ToLowerInvariant()[..32];
    private string WorkspaceTask => WorkspacePrefix + DeploymentId;
    private string WorkspaceArguments => RdpTargets.BuildAgentConnectArguments(RdpTargets.AgentLoopbackHost, Port) + " --workspace-agent";
    private string DeploymentRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "Yomori.WorkspaceAgents", DeploymentId);
    private string ShippedAgent => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "agent-rust", "Yomori.Agent.exe"));
    private bool OwnsTask(string xml, out string exe)
    {
        exe = "";
        var root = XDocument.Parse(xml.Trim().TrimStart('\uFEFF')).Root!;
        var ns = root.Name.Namespace;
        var description = root.Element(ns + "RegistrationInfo")?.Element(ns + "Description")?.Value;
        var actions = root.Element(ns + "Actions")?.Elements().ToArray() ?? [];
        if (description?.EndsWith($"[owner:{DeploymentId}]", StringComparison.Ordinal) != true || actions.Length != 1 ||
            actions[0].Name != ns + "Exec") return false;
        exe = actions[0].Element(ns + "Command")?.Value ?? "";
        var dir = Path.GetDirectoryName(exe);
        return dir != null && Guid.TryParseExact(Path.GetFileName(dir), "N", out _) &&
            string.Equals(exe, Path.Combine(DeploymentRoot, Path.GetFileName(dir), "Yomori.Agent.exe"), StringComparison.OrdinalIgnoreCase);
    }
    private bool MatchesDeployment(string xml, SecurityIdentifier sid)
    {
        if (!OwnsTask(xml, out var exe) || !ReadLogonTask(xml, Port, RdpTargets.AgentLoopbackHost).Enabled) return false;
        var root = XDocument.Parse(xml.Trim().TrimStart('\uFEFF')).Root!;
        var ns = root.Name.Namespace;
        var action = root.Element(ns + "Actions")!.Element(ns + "Exec")!;
        var principal = root.Element(ns + "Principals")?.Elements().ToArray() ?? [];
        var triggers = root.Element(ns + "Triggers")?.Elements().ToArray() ?? [];
        bool SameUser(XElement e) => e.Element(ns + "UserId")?.Value is { } user &&
            (user == sid.Value || user.Equals(QualifiedUser(_target.Account), StringComparison.OrdinalIgnoreCase));
        var dir = Path.GetDirectoryName(exe)!;
        var key = Path.Combine(dir, "agent.key");
        CheckFolders();
        Workspace.CheckPath(dir);
        Workspace.CheckPath(key);
        return principal.Length == 1 && triggers.Length == 1 && SameUser(principal[0]) && SameUser(triggers[0]) &&
            principal[0].Element(ns + "RunLevel")?.Value == "HighestAvailable" &&
            principal[0].Element(ns + "LogonType")?.Value == "InteractiveToken" &&
            action.Element(ns + "Arguments")?.Value == WorkspaceArguments && action.Element(ns + "WorkingDirectory")?.Value == dir &&
            AgentPayloadIdentity.CompleteRustBundle(exe) && AgentPayloadIdentity.CompleteRustBundle(ShippedAgent) &&
            AgentPayloadIdentity.Matches(ShippedAgent, exe, Channel) && AgentKeyStore.VerifyAcl(key, sid, Channel, out _) &&
            AgentKeyStore.ReadKey(key) is { } stored && stored == AgentKeyStore.ReadKey(_key.Name);
    }
    private void CheckFolders()
    {
        if (!Path.IsPathFullyQualified(DeploymentRoot)) throw new InvalidOperationException("无法定位程序目录。");
        Workspace.CheckPath(Path.GetDirectoryName(DeploymentRoot)!);
        Workspace.CheckPath(DeploymentRoot);
    }
    private SecurityIdentifier LocalSid()
    {
        if (!SeparateSession || _target.Account.Trim() != _target.Account || _target.Account.IndexOfAny(['\\', '/', '@']) >= 0 || _target.Account.Any(char.IsControl))
            throw new InvalidOperationException("仅支持独立本机账户，请核对账户和会话。");
        return (SecurityIdentifier)new NTAccount(Environment.MachineName, _target.Account).Translate(typeof(SecurityIdentifier));
    }
    public sealed class RepairProposal
    {
        internal RepairProposal(SecurityIdentifier sid, TaskXmlQueryResult prior) => (Sid, Prior) = (sid, prior);
        internal SecurityIdentifier Sid { get; }
        internal TaskXmlQueryResult Prior { get; }
    }
    public RepairProposal? ProposeRepair()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) || !SeparateSession ||
            Online || !AgentPayloadIdentity.CompleteRustBundle(ShippedAgent)) return null;
        try
        {
            var sid = LocalSid();
            if (identity.User == sid || !sid.IsAccountSid()) return null;
            CheckFolders();
            var prior = ReadWorkspaceTask(WorkspaceTask);
            if (prior.Status == TaskXmlQueryStatus.NotFound || prior.Status == TaskXmlQueryStatus.Found &&
                OwnsTask(prior.Xml, out _) && !MatchesDeployment(prior.Xml, sid)) return new(sid, prior);
        }
        catch (Exception error) when (error is IdentityNotMappedException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("workspace.agent-proposal", code: error.HResult, localOnly: true);
        }
        return null;
    }
    // Only a confirmed, idle workspace may install its own local copy. No password,
    // task execution, termination of processes, or edits to product login tasks.
    public void RepairInstallation(RepairProposal proposal, Action beforeRegistration)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("请先在管理员权限的工作区后台核对目标。未更改部署。");
        var sid = LocalSid();
        if (sid != proposal.Sid || identity.User == sid || !AgentPayloadIdentity.CompleteRustBundle(ShippedAgent))
            throw new InvalidOperationException("请核对独立账户和随包代理组件。");
        CheckFolders();
        var prior = ReadWorkspaceTask(WorkspaceTask);
        if (prior != proposal.Prior || prior.Status == TaskXmlQueryStatus.Error || prior.Status == TaskXmlQueryStatus.Found && !OwnsTask(prior.Xml, out _))
            throw new InvalidOperationException("无法核对登录任务归属，未更改原任务。");
        if (prior.Status == TaskXmlQueryStatus.Found && MatchesDeployment(prior.Xml, sid)) return;
        bool stillCurrent() => !Online && Readiness() == "offline" && LocalSid() == sid;
        if (!stillCurrent()) throw new InvalidOperationException("通道已变化，未部署。");
        var dir = Path.Combine(DeploymentRoot, Guid.NewGuid().ToString("N"));
        var submitted = false;
        Directory.CreateDirectory(dir);
        try
        {
            CheckFolders();
            Workspace.CheckPath(dir);
            var exe = Path.Combine(dir, "Yomori.Agent.exe");
            File.Copy(ShippedAgent, exe);
            var gui = Directory.CreateDirectory(Path.Combine(dir, "gui")).FullName;
            foreach (var name in new[] { "GuiReplay.ps1", "GuiLocatorMath.cs", "GuiTemplateMatch.cs" })
                File.Copy(Path.Combine(Path.GetDirectoryName(ShippedAgent)!, "gui", name), Path.Combine(gui, name));
            var key = Path.Combine(dir, "agent.key");
            using (var output = new FileInfo(key).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096,
                FileOptions.None, AgentKeyStore.CreateKeySecurity(sid)))
            {
                using var source = File.OpenRead(_key.Name);
                source.CopyTo(output);
                output.Flush(true);
            }
            var xml = LogonXml(_target.Account, exe, WorkspaceArguments, dir, WorkspaceTask, DeploymentId);
            if (!MatchesDeployment(xml, sid) || !stillCurrent() || ReadWorkspaceTask(WorkspaceTask) != prior)
                throw new InvalidOperationException("副本、通道或原任务已变化，未切换登录任务。");
            object? service = null, folder = null, registered = null;
            try
            {
                service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
                ((dynamic)service).Connect();
                folder = ((dynamic)service).GetFolder(@"\");
                if (!stillCurrent()) throw new InvalidOperationException("通道已变化，未切换登录任务。");
                // Do not run registration triggers. An intervening task creation must fail.
                var flags = prior.Status == TaskXmlQueryStatus.Found ? 0x24 : 0x22;
                if (ReadWorkspaceTask(WorkspaceTask) != prior || !stillCurrent()) throw new InvalidOperationException("目标已变更。");
                beforeRegistration();
                submitted = true;
                registered = ((dynamic)folder).RegisterTask(WorkspaceTask, xml, flags, QualifiedUser(_target.Account), null, 3, null);
                var saved = ReadWorkspaceTask(WorkspaceTask);
                if (saved.Status != TaskXmlQueryStatus.Found || !MatchesDeployment(saved.Xml, sid) || !stillCurrent())
                    throw new IOException("无法核实登录任务写入结果。");
            }
            finally
            {
                foreach (var item in new[] { registered, folder, service })
                    if (item != null && Marshal.IsComObject(item)) Marshal.FinalReleaseComObject(item);
            }
        }
        finally
        {
            if (!submitted)
            {
                CheckFolders();
                Workspace.CheckPath(dir);
                Workspace.CheckPath(Path.Combine(dir, "gui"));
                foreach (var file in new[] { "agent.key", "Yomori.Agent.exe", "gui/GuiReplay.ps1", "gui/GuiLocatorMath.cs", "gui/GuiTemplateMatch.cs" })
                    if (File.Exists(Path.Combine(dir, file))) File.Delete(Path.Combine(dir, file));
                if (Directory.Exists(Path.Combine(dir, "gui"))) Directory.Delete(Path.Combine(dir, "gui"));
                Directory.Delete(dir);
            }
        }
    }
}
