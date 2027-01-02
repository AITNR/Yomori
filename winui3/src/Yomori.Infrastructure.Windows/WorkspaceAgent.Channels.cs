using System.Runtime.InteropServices;
using System.Security.Principal;
using Yomori.Services;
using static Yomori.Services.AgentTaskInspection;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    public string ConfirmRemoval()
    {
        var task = ReadWorkspaceTask(WorkspaceTask);
        if (!SeparateSession || Online || Readiness() != "offline" || task.Status != TaskXmlQueryStatus.Found ||
            !MatchesDeployment(task.Xml, LocalSid()) || !OwnsTask(task.Xml, out var exe))
            throw new InvalidOperationException("仅可卸载此工作区已核实且离线的独立代理。");
        return exe;
    }

    public void RemoveChannelInstallation(string approved, Action submitted)
    {
        if (ConfirmRemoval() != approved) throw new InvalidOperationException();
        string dir = Path.GetDirectoryName(approved)!;
        string[] files = ["agent.key", "Yomori.Agent.exe", "gui/GuiReplay.ps1", "gui/GuiLocatorMath.cs", "gui/GuiTemplateMatch.cs"];
        foreach (string file in files)
        {
            var path = Path.Combine(dir, file);
            Workspace.CheckPath(path);
            using var check = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        object? service = null, folder = null;
        try
        {
            service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
            ((dynamic)service).Connect();
            folder = ((dynamic)service).GetFolder(@"\");
            if (ConfirmRemoval() != approved) throw new InvalidOperationException();
            submitted();
            ((dynamic)folder).DeleteTask(WorkspaceTask, 0);
            if (ReadWorkspaceTask(WorkspaceTask).Status != TaskXmlQueryStatus.NotFound || Online) throw new IOException();
            foreach (string file in files)
            {
                var path = Path.Combine(dir, file);
                Workspace.CheckPath(path);
                File.Delete(path);
            }
            Directory.Delete(Path.Combine(dir, "gui"));
            Directory.Delete(dir);
        }
        finally
        {
            foreach (var item in new[] { folder, service })
                if (item != null && Marshal.IsComObject(item)) Marshal.FinalReleaseComObject(item);
        }
    }

    // A separate, already authenticated, idle local agent is required in addition to WTS.
    // The consent is for a specific agent generation and Windows session, never a user name alone.
    public void VerifyChannelLogoff(string generation)
    {
        if (!SeparateSession || _target.Session <= 0 || generation != Check(Channel) ||
            !_target.Account.Equals(SessionField(5), StringComparison.OrdinalIgnoreCase) ||
            !Environment.MachineName.Equals(SessionField(7), StringComparison.OrdinalIgnoreCase) ||
            LocalSid() == WindowsIdentity.GetCurrent().User || generation != FinishGeneration)
            throw new InvalidOperationException("独立会话或代理身份已变化。");
    }
    public void LogoffChannel(string generation, Action submitted)
    {
        VerifyChannelLogoff(generation);
        submitted();
        if (!WTSLogoffSession(IntPtr.Zero, _target.Session, true)) throw new IOException();
    }
    private string SessionField(int field)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, _target.Session, field, out var ptr, out _)) throw new IOException();
        try { return Marshal.PtrToStringUni(ptr) ?? ""; }
        finally { WTSFreeMemory(ptr); }
    }
    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int field, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
    [DllImport("wtsapi32.dll")]
    private static extern bool WTSLogoffSession(IntPtr server, int session, bool wait);
}
