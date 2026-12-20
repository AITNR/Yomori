using Yomori.Models;

namespace Yomori.Services;

internal static class ScriptTaskIdentity
{
    internal static bool IsToken(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-' or '_');

    internal static bool Includes(string? scope, string? channelId) =>
        scope is null || string.Equals(scope, channelId, StringComparison.OrdinalIgnoreCase);

    internal static bool Migrate(IEnumerable<TaskConfig> tasks, IEnumerable<string?> grants, string? scope, Func<bool> save)
    {
        var all = tasks.Where(t => t.IsScriptTask).ToArray();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grant in grants)
            if (!string.IsNullOrEmpty(grant)) reserved.Add(grant);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changes = new List<(TaskConfig Task, string? Old)>();
        foreach (var task in all.OrderBy(t => Includes(scope, t.ChannelId)))
        {
            var id = task.McpTaskId;
            if (IsToken(id) && used.Add(id!)) continue;
            if (!Includes(scope, task.ChannelId)) continue;
            if (id is not null && reserved.Contains(id)) return false;
            changes.Add((task, id));
        }
        if (changes.Count == 0) return true;
        var committed = false;
        try
        {
            foreach (var (task, _) in changes)
            {
                string id;
                do { id = Guid.NewGuid().ToString("N"); } while (reserved.Contains(id) || !used.Add(id));
                task.McpTaskId = id;
            }
            return committed = save();
        }
        finally
        {
            if (!committed)
                foreach (var (task, old) in changes) task.McpTaskId = old;
        }
    }
}
