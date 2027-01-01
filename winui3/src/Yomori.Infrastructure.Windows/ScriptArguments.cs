using Yomori.Models;
using Yomori.Services;
using Yomori.Contracts;

namespace Yomori.Backend.Windows;

public sealed partial class LocalCalendar
{
    // The grants are intentionally process-local. Never replay an old grant from an operation file.
    private sealed record Grant(string Task, long Version, string? Child, string File, string Arguments, string Channel);
    private readonly HashSet<Grant> _grants = [];
    public void RevokeChannelGrants(string id)
    {
        _grants.RemoveWhere(g => string.Equals(g.Channel, id, StringComparison.OrdinalIgnoreCase));
        RevokeGames(key => string.Equals(key.Channel, id, StringComparison.OrdinalIgnoreCase));
    }
    private static string NormalizeArguments(string? input)
    {
        var value = input?.Trim() ?? "";
        if (value.Length == 0) return "";
        if (value.Length > 2048 || value.Any(char.IsControl) || CommandLine.LooksLikeFullCommand(value) ||
            value.Contains("\\\"", StringComparison.Ordinal) || value.Contains("\"\"", StringComparison.Ordinal) ||
            value.Count(c => c == '"') % 2 != 0 || value.Any(c => char.IsWhiteSpace(c) && c != ' '))
            throw new InvalidOperationException("仅接受单行参数，不能包含完整命令、空引号、转义引号或不配对的引号。");
        return value;
    }
    private static Grant DescribeArguments(TaskDefinition item, SubtaskConfig? child, string channel) =>
        new(item.Id, item.Version, child?.Id, child?.ScriptPath ?? item.Task.ScriptPath,
            child?.Args ?? (item.Task.UseArgs ? item.Task.Args : ""), channel);
    private string ApprovedArguments(TaskDefinition item, SubtaskConfig? child, string channel)
    {
        var grant = DescribeArguments(item, child, channel);
        var args = NormalizeArguments(grant.Arguments);
        if (args.Length > 0 && !_grants.Contains(grant))
            throw new InvalidOperationException("请先核对本次启动的主任务和子任务参数，并授权对应通道。");
        return args;
    }
    public ArgumentView Arguments(Command command, bool approve)
    {
        var doc = Read();
        if (doc.Revision != command.Revision || command.Channel == null) throw new InvalidOperationException("请重新选择通道并刷新任务。");
        var item = doc.Library.SingleOrDefault(t => t.Id == command.Target && !t.Archived && t.Task.IsScriptTask)
            ?? throw new InvalidOperationException("任务已移除或不是脚本。");
        item = ResolvePaths(doc, item, command.Channel);
        var child = command.Child == null ? null : item.Task.Subtasks.SingleOrDefault(s => s.Id == command.Child && s.Kind == SubtaskConfig.ScriptKind)
            ?? throw new InvalidOperationException("子任务已改变。");
        var grant = DescribeArguments(item, child, command.Channel);
        if (approve)
        {
            if (command.Enabled == null || command.Name != grant.Arguments || command.Executable != _workspace.ProgramKey(grant.File))
                throw new InvalidOperationException("参数或程序已改变，请刷新。");
            if (command.Enabled == true)
            {
                if (NormalizeArguments(grant.Arguments).Length == 0) throw new InvalidOperationException("此脚本没有启用参数。");
                CheckChannel(command.Channel);
                if (!string.Equals(_workspace.ApprovedPath(command.Executable), grant.File, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("程序已改变，请重新授权。");
                _grants.Add(grant);
            }
            else _grants.Remove(grant);
        }
        return new(_workspace.ProgramKey(grant.File), grant.Arguments, _grants.Contains(grant));
    }
}
