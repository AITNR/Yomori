using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Yomori.Models;

public sealed class DailyChannelChoice
{
    public string ChannelId { get; set; } = "";
    public bool Enabled { get; set; }
    public List<string> TaskIds { get; set; } = new();
}

public sealed class DailySchedule
{
    public List<DailyChannelChoice> Channels { get; set; } = new();

    public DailySchedule Copy() => new()
    {
        Channels = Channels.Select(c => new DailyChannelChoice
        {
            ChannelId = c.ChannelId, Enabled = c.Enabled, TaskIds = new(c.TaskIds),
        }).ToList(),
    };

    public DailyChannelChoice? Find(string id) =>
        Channels.FirstOrDefault(c => string.Equals(c.ChannelId, id, StringComparison.OrdinalIgnoreCase));

    // 通道次序也会影响并发上限下的预检，比较时不可排序。
    public bool SameAs(DailySchedule other) => Channels.Count == other.Channels.Count &&
        Channels.Zip(other.Channels).All(pair =>
            string.Equals(pair.First.ChannelId, pair.Second.ChannelId, StringComparison.OrdinalIgnoreCase) &&
            pair.First.Enabled == pair.Second.Enabled &&
            pair.First.TaskIds.SequenceEqual(pair.Second.TaskIds, StringComparer.OrdinalIgnoreCase));

    public DailyChannelChoice GetOrAdd(string id)
    {
        if (Find(id) is { } found) return found;
        var choice = new DailyChannelChoice { ChannelId = id };
        Channels.Add(choice);
        return choice;
    }

    public static DailySchedule Normalize(DailySchedule plan)
    {
        var result = new DailySchedule();
        foreach (var channel in plan.Channels ?? new())
        {
            if (channel is null) continue;
            var id = channel.ChannelId?.Trim() ?? "";
            if (result.Find(id) is not null) continue;
            result.Channels.Add(new DailyChannelChoice
            {
                ChannelId = id,
                Enabled = channel.Enabled,
                TaskIds = (channel.TaskIds ?? new()).Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            });
        }
        return result;
    }
}

public static class DailyCalendar
{
    public static readonly IReadOnlyList<string> WeekNames =
        Array.AsReadOnly(new[] { "周一", "周二", "周三", "周四", "周五", "周六", "周日" });

    public static int Weekday(DateOnly date) => ((int)date.DayOfWeek + 6) % 7;
    public static string Key(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static DateOnly Today(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
}

public sealed class DailyRunRecord
{
    public string Token { get; set; } = "";
    public string Source { get; set; } = "";
    public string TimeZoneId { get; set; } = "";
    public DateTimeOffset ClaimedAt { get; set; }
    public long Revision { get; set; }
    public DailySchedule Snapshot { get; set; } = new();
    public string? BatchId { get; set; }
}

public sealed class DailyPlanDocument
{
    public int SchemaVersion { get; set; } = 1;
    public long Revision { get; set; }
    public DailySchedule[] Week { get; set; } = Enumerable.Range(0, 7).Select(_ => new DailySchedule()).ToArray();
    public Dictionary<string, DailySchedule> Days { get; set; } = new();
    public Dictionary<string, DailyRunRecord> Runs { get; set; } = new();

    public DailySchedule Resolve(DateOnly date) =>
        (Days.TryGetValue(DailyCalendar.Key(date), out var day) ? day : Week[DailyCalendar.Weekday(date)]).Copy();

    public bool RepeatsDaily() => Week.Skip(1).All(Week[0].SameAs);

    public DailySchedule ForDisplay(DateOnly date, DateOnly today) =>
        date < today && Runs.TryGetValue(DailyCalendar.Key(date), out var run)
            ? DailySchedule.Normalize(run.Snapshot) : Resolve(date);

    public string Source(DateOnly date) => Days.ContainsKey(DailyCalendar.Key(date))
        ? "单日安排" : $"继承{DailyCalendar.WeekNames[DailyCalendar.Weekday(date)]}模板";
}

public sealed record DailyInventoryTask(string Id, string ChannelId, string Name, string? Blocked = null);
public sealed record DailyInventoryChannel(string Id, string Name, string? Blocked = null, string? TargetKey = null, string? AgentKey = null);
public sealed record DailyPlanLine(string ChannelId, string Name, string Status, bool CanStart, IReadOnlyList<string> TaskNames)
{
    public string Describe() => TaskNames.Count == 0
        ? $"{Name}：{Status}" : $"{Name}：{Status}（{string.Join("、", TaskNames)}）";
}
public sealed record DailyPlanResolution(DailySchedule Ready, IReadOnlyList<DailyPlanLine> Lines);

/// <summary>纯解析层：严格按通道匹配，不把遗失的远程计划降级到本地。</summary>
public static class DailyPlanResolver
{
    public static DailyPlanResolution Resolve(DailySchedule plan, IReadOnlyList<DailyInventoryChannel> channels,
        IReadOnlyList<DailyInventoryTask> tasks, int availableRemote)
    {
        var byChannel = channels.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var byTask = tasks.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var agents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ready = new DailySchedule();
        var rows = new List<DailyPlanLine>();
        foreach (var choice in DailySchedule.Normalize(plan).Channels.Where(c => c.Enabled))
        {
            byChannel.TryGetValue(choice.ChannelId, out var channel);
            var name = channel?.Name ?? (choice.ChannelId.Length == 0 ? "本地执行" : "已移除通道");
            var blocked = channel is null ? "跳过：通道已删除" : channel.Blocked;
            if (blocked is not null)
            {
                rows.Add(new(choice.ChannelId, name, blocked, false, Array.Empty<string>()));
                continue;
            }

            var valid = new List<DailyInventoryTask>();
            var skipped = new List<string>();
            foreach (var taskId in choice.TaskIds)
            {
                if (!byTask.TryGetValue(taskId, out var task)) { skipped.Add("已删除或不再是脚本"); continue; }
                if (!string.Equals(task.ChannelId, choice.ChannelId, StringComparison.OrdinalIgnoreCase))
                { skipped.Add($"{task.Name}：不再属于当前通道"); continue; }
                if (task.Blocked is not null) { skipped.Add($"{task.Name}：{task.Blocked}"); continue; }
                valid.Add(task);
            }

            if (valid.Count == 0)
            {
                rows.Add(new(choice.ChannelId, name, "跳过：没有可执行脚本", false, skipped));
                continue;
            }

            if (choice.ChannelId.Length != 0)
            {
                if ((channel!.TargetKey is { } key && targets.Contains(key))
                    || (channel.AgentKey is { } agent && agents.Contains(agent)))
                {
                    rows.Add(new(choice.ChannelId, name, "跳过：与另一条通道使用同一目标会话", false, skipped));
                    continue;
                }
                if (availableRemote <= 0)
                {
                    rows.Add(new(choice.ChannelId, name, "跳过：已达远程并发上限", false, skipped));
                    continue;
                }
                if (channel.TargetKey is { } target) targets.Add(target);
                if (channel.AgentKey is { } agentKey) agents.Add(agentKey);
                availableRemote--;
            }

            ready.Channels.Add(new DailyChannelChoice
            {
                ChannelId = choice.ChannelId, Enabled = true, TaskIds = valid.Select(t => t.Id).ToList(),
            });
            rows.Add(new(choice.ChannelId, name, "可启动", true, valid.Select(t => t.Name).ToArray()));
            if (skipped.Count > 0) rows.Add(new(choice.ChannelId, name, "跳过的脚本", false, skipped));
        }
        return new(ready, rows);
    }
}

/// <summary>纯编辑动作。队列只表示用户手动安排，不改变脚本运行状态。</summary>
public static class DailyBoardEditor
{
    private static readonly StringComparer IdCompare = StringComparer.OrdinalIgnoreCase;

    public static IEnumerable<DailyInventoryTask> Candidates(DailySchedule plan, string channelId,
        IEnumerable<DailyInventoryTask> inventory)
    {
        var used = new HashSet<string>(plan.Find(channelId)?.TaskIds ?? new(), IdCompare);
        return inventory.Where(t => IdCompare.Equals(t.ChannelId, channelId) && !used.Contains(t.Id));
    }

    public static bool Matches(string label, string? query)
    {
        var terms = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return terms.All(term => label.Contains(term, StringComparison.CurrentCultureIgnoreCase));
    }

    /// <summary>候选按列表顺序加入；同一脚本不会被重复加入一个通道。</summary>
    public static int Append(ICollection<string> ordered, IEnumerable<string> candidates)
    {
        var known = new HashSet<string>(ordered, IdCompare);
        var added = 0;
        foreach (var id in candidates)
        {
            if (string.IsNullOrWhiteSpace(id) || !known.Add(id)) continue;
            ordered.Add(id);
            added++;
        }
        return added;
    }

    public static bool TryMove(IList<string> ordered, int index, int offset)
    {
        if (index < 0 || index >= ordered.Count || offset is not (-1 or 1)) return false;
        var destination = index + offset;
        if (destination < 0 || destination >= ordered.Count) return false;
        (ordered[index], ordered[destination]) = (ordered[destination], ordered[index]);
        return true;
    }

    /// <summary>只接受同一个通道内的完整排列；损坏的拖动或跨通道移动不会写入草稿。</summary>
    public static bool TryReorder(IList<string> ordered, IEnumerable<string> proposed)
    {
        var next = proposed.ToArray();
        var original = new HashSet<string>(ordered, IdCompare);
        if (next.Length != ordered.Count || original.Count != ordered.Count ||
            new HashSet<string>(next, IdCompare).Count != next.Length || !original.SetEquals(next) ||
            ordered.SequenceEqual(next, IdCompare))
            return false;
        var storedIds = ordered.ToDictionary(id => id, IdCompare);
        for (var i = 0; i < ordered.Count; ++i) ordered[i] = storedIds[next[i]];
        return true;
    }
}
