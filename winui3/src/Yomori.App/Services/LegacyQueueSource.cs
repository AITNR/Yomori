using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Reflection;
using Yomori.Models;

namespace Yomori.Services;

// Keep the pre-normalization bytes. TaskConfig setters can turn an invalid value into a valid-looking one.
internal sealed record LegacyQueueSource(string Path, byte[]? Bytes)
{
    internal string? Digest => Bytes is null ? null : Convert.ToHexString(SHA256.HashData(Bytes));
    internal static LegacyQueueSource Capture(string path)
    {
        try { return new(path, File.ReadAllBytes(path)); }
        catch (FileNotFoundException) { return new(path, null); }
        catch (DirectoryNotFoundException) { return new(path, null); }
    }
    internal bool IsCurrent() => Digest == Capture(Path).Digest;
    internal bool SameBytes(string path) => Digest == Capture(path).Digest;

    internal JsonObject ParseObject()
    {
        if (Bytes is null) throw new FileNotFoundException("迁移源不存在。", Path);
        using var stream = new MemoryStream(Bytes, writable: false);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        using (var doc = JsonDocument.Parse(text, options)) CheckNames(doc.RootElement);
        return JsonNode.Parse(text, new JsonNodeOptions { PropertyNameCaseInsensitive = true }, options) as JsonObject
            ?? throw new InvalidDataException("配置根节点不是对象。");

        static void CheckNames(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
                foreach (var child in node.EnumerateArray()) CheckNames(child);
            if (node.ValueKind != JsonValueKind.Object) return;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in node.EnumerateObject())
            {
                if (!seen.Add(child.Name)) throw new InvalidDataException("配置中存在重复字段；请先核对原文件。");
                CheckNames(child.Value);
            }
        }
    }

    private static readonly HashSet<string> KnownTaskFields = FieldNames<TaskConfig>("game_window_keywords", "start_process");
    private static readonly HashSet<string> KnownSubtaskFields = FieldNames<SubtaskConfig>();
    private static HashSet<string> FieldNames<T>(params string[] aliases) => typeof(T).GetProperties()
        .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name).OfType<string>()
        .Concat(aliases).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyList<string> ValidateQueue(JsonObject source)
    {
        var problems = new List<string>();
        if (source.ContainsKey("auto_start_tasks") && (source["auto_start_tasks"] is not JsonValue flag ||
            !flag.TryGetValue<bool>(out _))) problems.Add("auto_start_tasks 不是布尔值。");
        var channels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var channelFinishes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var legacySingle = false;
        if (source["rdp"] is JsonObject rdp)
        {
            if (rdp.ContainsKey("channels") && rdp["channels"] is not JsonArray)
                problems.Add("rdp.channels 不是列表，不会推断远端。");
            if (rdp["channels"] is JsonArray remote)
            {
                foreach (var item in remote)
                {
                    if (item is not JsonObject ch) { problems.Add("通道配置不是对象。"); continue; }
                    var id = ReadText(ch, "id", "").Trim();
                    if (id.Length == 0 || !channels.Add(id)) problems.Add("通道 ID 缺失或重复。");
                    var mode = Finish(ch);
                    if (!ValidFinish(mode)) problems.Add($"通道 {id} 的旧收尾无效。");
                    else if (mode != SessionFinishModes.Keep) channelFinishes[id] = mode;
                }
            }
            else if (!string.IsNullOrWhiteSpace(ReadText(rdp, "target_user", ""))) legacySingle = true;
            var global = Finish(rdp);
            if (!ValidFinish(global)) problems.Add("旧全局通道的收尾无效。");
            else if (global != SessionFinishModes.Keep && !legacySingle) problems.Add("旧全局收尾没有唯一目标通道。");
            else if (global != SessionFinishModes.Keep) channelFinishes[""] = global;
        }
        var rows = source["tasks"] as JsonArray ?? new JsonArray();
        if (source.ContainsKey("tasks") && source["tasks"] is not JsonArray) { problems.Add("tasks 不是列表。"); return problems; }
        var finish = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < rows.Count; index++)
        {
            var location = $"旧队列第 {index + 1} 行";
            if (rows[index] is not JsonObject row) { problems.Add(location + " 不是任务对象。"); continue; }
            foreach (var field in row.Where(p => !KnownTaskFields.Contains(p.Key)))
                problems.Add(location + " 含无法无损转换的旧字段：" + field.Key);
            if (row["subtasks"] is JsonArray subtasks)
                foreach (var step in subtasks.OfType<JsonObject>())
                    foreach (var field in step.Where(p => !KnownSubtaskFields.Contains(p.Key)))
                        problems.Add(location + " 的子任务含无法无损转换的旧字段：" + field.Key);
            var kind = ReadText(row, "task_kind", TaskKinds.Script);
            var scope = ReadText(row, "channel_id", "").Trim();
            if (scope.Length != 0 && !channels.Contains(scope)) problems.Add(location + " 指向未知或含糊的远端通道。");
            if (kind is TaskKinds.Script or TaskKinds.Wait) occupied.Add(scope);
            if (kind == TaskKinds.Finish && !finish.TryAdd(scope, ReadText(row, "post_task_action", SessionFinishModes.Keep)))
                problems.Add(location + " 与同通道已有收尾重复，需要明确选择。");
            if (kind == TaskKinds.Script)
            {
                var id = ReadText(row, "daily_plan_id", "").Trim();
                if (id.Length == 0 || !ids.Add(id)) problems.Add(location + " 的任务 ID 缺失或重复，请指定唯一映射。");
            }
            else if (kind == TaskKinds.Wait)
            {
                if (row["wait_seconds"] is not JsonValue number || !number.TryGetValue<int>(out var value) || value is < 0 or > 3600)
                    problems.Add(location + " 的等待秒数超出可转换范围。");
                if (ReadText(row, "wait_timing", WaitTimings.AfterConnect) is not
                    (WaitTimings.BeforeConnect or WaitTimings.AfterConnect)) problems.Add(location + " 的等待时机无法识别。");
            }
            else if (kind == TaskKinds.Finish)
            {
                if (ReadText(row, "post_task_action", SessionFinishModes.Keep) is not
                    (SessionFinishModes.Keep or SessionFinishModes.Disconnect or SessionFinishModes.Logoff))
                    problems.Add(location + " 的收尾动作无法识别。");
            }
            else problems.Add(location + " 的任务类型无法识别。");
            if (row.ContainsKey("channel_id") && (row["channel_id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out _)))
                problems.Add(location + " 的通道 ID 无效；不会解释为本地。");
        }
        foreach (var row in finish)
            if (!occupied.Contains(row.Key) && row.Value != SessionFinishModes.Keep)
                problems.Add($"通道「{row.Key}」只有非默认收尾，未自动丢弃。");
        foreach (var old in channelFinishes)
            if (!occupied.Contains(old.Key) || finish.TryGetValue(old.Key, out var declared) &&
                declared != SessionFinishModes.Keep && declared != old.Value)
                problems.Add($"通道「{old.Key}」的旧收尾没有任务或与显式收尾冲突。");
        return problems;
    }

    private static string Finish(JsonObject obj) => obj.FirstOrDefault(p =>
        p.Key.Replace("_", "").Equals("sessionfinish", StringComparison.OrdinalIgnoreCase)).Value?.ToString()
        ?? SessionFinishModes.Keep;
    private static bool ValidFinish(string mode) => mode is SessionFinishModes.Keep or
        SessionFinishModes.Disconnect or SessionFinishModes.Logoff;

    private static string ReadText(JsonObject obj, string name, string fallback) =>
        !obj.ContainsKey(name) ? fallback : obj[name] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text : "\u0000";

    internal static void AtomicWrite(string path, byte[] bytes, Func<bool> sourceStillMatches)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (!sourceStillMatches()) throw new IOException("文件在迁移期间已改变；保留两端，请重新核对。");
            File.Move(temp, path, overwrite: true);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }
}
