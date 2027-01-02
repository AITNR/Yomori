using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed record ScheduledQueue(string Channel, string Label, string TargetDigest, string[] Tasks, string[] Paths);

public sealed partial class LocalCalendar
{
    // A separate calendar instance receives this guard only for explicitly restored schedules.
    public Action<CalendarDocument, DateOnly, string>? ValidatePlanClaim { private get; init; }
    public Action<CalendarDocument>? CheckPlanVersion { private get; init; }

    public ScheduledQueue[] InspectScheduledQueues(CalendarDocument doc, CalendarSlot slot)
    {
        var archived = doc.Library.Where(t => t.Archived).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var queues = slot.Queues.Where(q => q.Enabled && !OnlyArchived(q, archived)).ToArray();
        if (slot.Time == null || queues.Length == 0 || queues.Length > 33 ||
            queues.Select(q => q.ChannelId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != queues.Length)
            throw new InvalidDataException();
        return queues.Select(queue =>
        {
            var channel = queue.ChannelId;
            var (label, digest) = config.ScheduledTarget(_workspace, channel);
            if (queue.Finish != SessionFinishModes.Keep || CalendarEntryRules.InvalidBeforeConnectWaitCount(queue.Entries) != 0)
                throw new InvalidDataException();
            var paths = new List<string>();
            var names = new List<string>();
            foreach (var entry in queue.Entries.Where(e => e.Enabled && e.TaskId.Length != 0 && !archived.Contains(e.TaskId)))
            {
                var task = ResolvePaths(doc, ScriptDefinition(doc, entry.TaskId), channel).Task;
                // Arguments, input replay, forced cleanup and observation need their own live grants.
                if (!task.Enabled || task.UsesScriptExitCleanup || task.EnableWatchdog || LegacyMonitor(task) ||
                    channel.Length != 0 && task.PreviewStallEnabled || task.UseArgs && !string.IsNullOrWhiteSpace(task.Args) ||
                    task.WaitMode is not (WaitModes.DirectProcess or WaitModes.FireAndContinue or WaitModes.ProcessName or WaitModes.WindowTitle) ||
                    task.HasEnabledSubtasks && task.WaitMode != WaitModes.DirectProcess) throw new InvalidDataException();
                names.Add(task.Name);
                paths.Add(task.ScriptPath);
                if (task.WaitMode == WaitModes.ProcessName) paths.Add(_workspace.ProgramPath(task.WaitProcessName));
                foreach (var child in task.Subtasks.Where(c => c.Enabled))
                {
                    if (child.Kind != SubtaskConfig.ScriptKind || !string.IsNullOrWhiteSpace(child.Args)) throw new InvalidDataException();
                    names.Add(child.Name);
                    paths.Add(child.ScriptPath);
                }
            }
            if (paths.Count == 0 || names.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl)))
                throw new InvalidDataException();
            return new ScheduledQueue(channel, label, digest, names.ToArray(), paths.Distinct(StringComparer.Ordinal).ToArray());
        }).ToArray();
    }
}

public sealed partial class WorkspaceConfiguration
{
    internal (string Label, string Digest) ScheduledTarget(Workspace workspace, string channel)
    {
        if (channel.Length == 0)
        {
            CheckChannel(channel);
            return ("本机", ScriptSetup.Digest(BindingTarget(channel)));
        }
        if (!IsConfiguredChannel(channel)) throw new InvalidDataException();
        var row = _value.Rdp.Channels.Single(c => string.Equals(c.Id, channel, StringComparison.OrdinalIgnoreCase));
        if (!row.Enabled || !RdpTargets.IsLocal(row.Host)) throw new InvalidDataException();
        var (target, multiple) = WorkspaceAgents.InspectTarget(workspace, channel);
        if (target.Port != row.AgentPort || !string.Equals(target.Account, row.User, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        if (row.DisplayName.Any(char.IsControl) || row.DisplayName.Length > 120 || channel.Any(char.IsControl)) throw new InvalidDataException();
        return (row.DisplayName + " (" + channel + ")", WorkspaceAgents.TargetDigest(target, multiple));
    }
}

public sealed partial class WorkspaceAgents
{
    internal static string TargetDigest(WorkspaceAgent.Target target, bool multiple) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { target, multiple })));

    // Inspection never opens a listener or reads an agent key. Recheck under the pinned
    // manifest in the constructor before starting any of the approved listeners.
    internal static (WorkspaceAgent.Target Target, bool Multiple) InspectTarget(Workspace workspace, string channel)
    {
        var path = Path.Combine(workspace.Root, "agent-targets.json");
        var legacy = Path.Combine(workspace.Root, "agent-target.json");
        var multiple = File.Exists(path);
        if (multiple && File.Exists(legacy)) throw new InvalidDataException();
        var source = multiple ? path : legacy;
        Workspace.CheckPath(source);
        using var held = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (held.Length > 65536) throw new InvalidDataException();
        WorkspaceAgent.Target[] targets = multiple ? Workspace.Load<WorkspaceAgent.Target[]>(path) :
            [Workspace.Load<WorkspaceAgent.Target>(legacy)];
        return (targets.Single(t => t.Channel == channel), multiple);
    }
}

public sealed partial class Workspace
{
    public void ReleaseScheduledPrograms()
    {
        foreach (var image in _authorized.Values) image.Dispose();
        _authorized.Clear();
    }
}
