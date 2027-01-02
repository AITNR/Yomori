using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Yomori.Models;

namespace Yomori.Services;

// The source hash and physical row number identify a specific occurrence, even for two identical scripts.
// No mapping is inferred from name, installation path or the current order of the task library.
internal sealed record QueueIdentityRow(int Row, string Name, string LegacyId);
internal sealed record QueueIdentityView(string SourceHash, long Revision, IReadOnlyList<QueueIdentityRow> Rows,
    IReadOnlyList<KeyValuePair<string,string>> Definitions);
internal sealed record QueueIdentityChoice(int Row, string? DefinitionId);
internal sealed record QueueIdentityDecisions(string SourceHash, long Revision, List<QueueIdentityChoice> Choices);

internal static class LegacyQueueIdentity
{
    internal static QueueIdentityView Inspect(LegacyQueueSource source, CalendarDocument document)
    {
        var raw = source.ParseObject();
        var rows = (raw["tasks"] as JsonArray ?? new()).Select((node, i) => (node, i))
            .Where(p => p.node is JsonObject row && string.Equals(row["task_kind"]?.ToString() ?? "script",
                "script", StringComparison.OrdinalIgnoreCase))
            .Select(p => new QueueIdentityRow(p.i, p.node!["name"]?.ToString() ?? "(未命名)", p.node["daily_plan_id"]?.ToString() ?? ""))
            .ToArray();
        var definitions = document.Library.GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1 && !g.Single().Archived).Select(g => new KeyValuePair<string,string>(
                g.Key, g.Single().Task.DisplayName + " [" + g.Key + "]")).ToArray();
        return new(source.Digest!, document.Revision, rows, definitions);
    }

    internal static Dictionary<string,string> Apply(LegacyQueueSource source, JsonObject projected, CalendarDocument initial,
        DailyPlanDocument daily, QueueIdentityDecisions? decisions, bool includeReceipts = false)
    {
        var selected = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (decisions is null) return selected;
        var view = Inspect(source, initial);
        if (decisions.SourceHash != view.SourceHash || decisions.Revision != initial.Revision)
            throw new InvalidDataException("原始文件或 V2 修订已改变，请重新确认关联。");
        var rows = view.Rows.ToDictionary(r => r.Row);
        var chosen = decisions.Choices.ToDictionary(r => r.Row);
        var byOldId = view.Rows.Where(r => r.LegacyId.Length != 0).ToLookup(r => r.LegacyId, StringComparer.OrdinalIgnoreCase);
        // Historical receipts resolve task names using the same source identities. Only
        // rewrite the in-memory projection. Repeated IDs in a receipt are also ambiguous.
        var plans = daily.Week.Concat(daily.Days.Values);
        if (includeReceipts) plans = plans.Concat(daily.Runs.Values.Select(r => r.Snapshot).Where(s => s != null));
        var schedules = plans.SelectMany(s => s.Channels).ToList();
        foreach (var duplicate in byOldId.Where(g => g.Count() > 1 && g.Any(r => chosen.ContainsKey(r.Row))))
        {
            if (duplicate.Any(r => !chosen.ContainsKey(r.Row)) || schedules.Any(c => c.TaskIds.Any(id =>
                string.Equals(id, duplicate.Key, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("重复 ID " + duplicate.Key + " 的所有来源行都须明确关联；有歧义的旧日历引用不能猜测。");
        }
        foreach (var pair in chosen)
        {
            if (!rows.TryGetValue(pair.Key, out var row)) throw new InvalidDataException("选中的脚本行已变化。");
            var stable = "resolved-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                view.SourceHash + ":" + row.Row.ToString(CultureInfo.InvariantCulture)))).ToLowerInvariant();
            if (byOldId.Contains(stable)) throw new InvalidDataException("源文件已占用新映射的标识。");
            if (pair.Value.DefinitionId is string definition)
            {
                if (!view.Definitions.Any(p => p.Key == definition))
                    throw new InvalidDataException("关联的定义已归档、不唯一或不存在。");
                selected.Add(stable, definition);
            }
            projected["tasks"]!.AsArray()[row.Row]!.AsObject()["daily_plan_id"] = stable;
            if (row.LegacyId.Length == 0 || byOldId[row.LegacyId].Count() != 1) continue;
            foreach (var channel in schedules)
                for (var i=0; i<channel.TaskIds.Count; i++)
                    if (string.Equals(channel.TaskIds[i], row.LegacyId, StringComparison.OrdinalIgnoreCase)) channel.TaskIds[i] = stable;
        }
        return selected;
    }
}
