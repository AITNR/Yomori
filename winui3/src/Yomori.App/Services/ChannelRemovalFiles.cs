using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Models;
using Yomori.UseCases.Editing;

namespace Yomori.Services;

// Roll forward only the exact two files the owner approved; never revert an intervening edit.
// No credentials, task names or target paths are stored in the public journal pointer.
internal static class ChannelRemovalFiles
{
    private sealed record Intent(string Folder, string ConfigBefore, string ConfigAfter,
        string? CalendarBefore, string? CalendarAfter);
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private static string Base(string config) => Path.GetDirectoryName(Path.GetFullPath(config))!;
    private static string Root(string config) => Path.Combine(Base(config), "backups", "channel-removal");
    private static string Marker(string config) => Path.Combine(Root(config), "pending.json");
    private static string V2(string config) => Path.Combine(Base(config), "daily_orchestration.v2.json");
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    internal static bool Pending(string config) => File.Exists(Marker(config));
    internal static FileStream LockSettings(string path) => new(path + ".write.lock", FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);

    internal static void Recover(string path)
    {
        if (!Pending(path)) return;
        using var settings = LockSettings(path);
        using var calendar = new CalendarStore(V2(path)).HoldTransactionLock();
        Complete(path);
    }

    internal static void Commit(string path, ChannelRemovalPlan plan, RdpChannel channel, string target,
        System.Collections.Generic.IReadOnlyList<RdpChannel> channels, Action<string>? checkpoint = null, string? expectedConfig = null)
    {
        using var settings = LockSettings(path);
        var store = new CalendarStore(V2(path));
        using var calendar = store.HoldTransactionLock();
        if (Pending(path)) throw new IOException("上一次通道变更尚未完成，请重启恢复。");
        var original = LegacyQueueSource.Capture(path);
        if (expectedConfig != null && original.Digest != expectedConfig) throw new InvalidOperationException("工作区配置已改变。");
        var originalV2 = LegacyQueueSource.Capture(V2(path));
        var current = store.Read();
        if (!plan.TryProject(target, channels, current.Revision, out var candidate, out var reason))
            throw new InvalidOperationException(reason);
        var root = original.ParseObject();
        var rows = root["rdp"]?["channels"] as JsonArray ?? throw new InvalidDataException("通道配置已变化。");
        var matches = rows.OfType<JsonObject>().Where(c => string.Equals((string?)c["id"], channel.Id,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("通道 ID 缺失或重复。");
        // Never delete a replacement with the same ID and different credentials or transport.
        var disk = matches[0].Deserialize<RdpChannel>() ?? throw new InvalidDataException("通道信息无效。");
        if (disk.Host != channel.Host || disk.User != channel.User || disk.AgentPort != channel.AgentPort ||
            disk.BridgePath != channel.BridgePath || disk.Enabled != channel.Enabled)
            throw new InvalidOperationException("磁盘上的通道已改变；未删除。");
        rows.Remove(matches[0]);
        if (expectedConfig != null && target == TaskScopePlanner.KeepOrphan)
        {
            root["workspace_orphans"] ??= new JsonArray();
            root["workspace_orphans"]!.AsArray().Add(channel.Id);
        }
        var proposedCfg = JsonSerializer.SerializeToUtf8Bytes(root, Options);
        var proposedV2 = originalV2.Bytes;
        if (candidate is not null && originalV2.Bytes is not null)
        {
            var raw = originalV2.ParseObject();
            void Project(JsonNode? slots)
            {
                if (slots is not JsonArray list) return;
                foreach (var slot in list.OfType<JsonObject>())
                    if (slot["Queues"] is JsonArray queues)
                        foreach (var q in queues.OfType<JsonObject>())
                            if (Same((string?)q["ChannelId"], plan.SourceId)) q["ChannelId"] = target;
            }
            Project(raw["Daily"]);
            foreach (var group in new[] { "Week", "Days" })
                if (raw[group] is JsonObject map) foreach (var entry in map) Project(entry.Value);
            if (raw["Bindings"] is JsonArray bindings)
                for (var i = bindings.Count - 1; i >= 0; i--)
                    if (bindings[i] is JsonObject b && Same((string?)b["ChannelId"], plan.SourceId)) bindings.RemoveAt(i);
            raw["Revision"] = checked(current.Revision + 1);
            proposedV2 = JsonSerializer.SerializeToUtf8Bytes(raw, Options);
        }
        var folder = CalendarImport.Backup(path, Path.Combine(Base(path), "daily_orchestration.json"),
            V2(path), Root(path), DateTimeOffset.Now);
        if (!original.SameBytes(Path.Combine(folder, "config.v1.json")) ||
            !originalV2.SameBytes(Path.Combine(folder, "daily_orchestration.v2.json")) ||
            !original.IsCurrent() || !originalV2.IsCurrent())
            throw new IOException("创建备份期间源文件已变化，未删除。");
        Stage(Path.Combine(folder, "config.after.json"), proposedCfg);
        if (proposedV2 is not null) Stage(Path.Combine(folder, "calendar.after.json"), proposedV2);
        var intent = new Intent(Path.GetFileName(folder), original.Digest!, Hash(proposedCfg),
            originalV2.Digest, proposedV2 is null ? null : Hash(proposedV2));
        Stage(Marker(path), JsonSerializer.SerializeToUtf8Bytes(intent));
        checkpoint?.Invoke("prepared");
        Complete(path, checkpoint);
    }

    private static bool Same(string? a, string b) => string.Equals(a?.Trim(), b, StringComparison.OrdinalIgnoreCase);
    private static void Stage(string path, byte[] data) =>
        LegacyQueueSource.AtomicWrite(path, data, () => !File.Exists(path));

    private static void Complete(string cfgPath, Action<string>? checkpoint = null)
    {
        var pointer = LegacyQueueSource.Capture(Marker(cfgPath));
        if (pointer.Bytes is null) return;
        var job = JsonSerializer.Deserialize<Intent>(pointer.Bytes) ?? throw new InvalidDataException("通道恢复记录无效。");
        if (job.Folder?.Length != 24 || job.Folder.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new InvalidDataException("通道恢复目录无效。");
        var folder = Path.Combine(Root(cfgPath), job.Folder);
        var before = LegacyQueueSource.Capture(Path.Combine(folder, "config.v1.json"));
        var after = LegacyQueueSource.Capture(Path.Combine(folder, "config.after.json"));
        var v2Before = LegacyQueueSource.Capture(Path.Combine(folder, "daily_orchestration.v2.json"));
        var v2After = LegacyQueueSource.Capture(Path.Combine(folder, "calendar.after.json"));
        var live = LegacyQueueSource.Capture(cfgPath);
        var liveV2 = LegacyQueueSource.Capture(V2(cfgPath));
        if (before.Bytes is null || after.Bytes is null || before.Digest != job.ConfigBefore || after.Digest != job.ConfigAfter ||
            v2Before.Digest != job.CalendarBefore || v2After.Digest != job.CalendarAfter ||
            live.Digest != before.Digest && live.Digest != after.Digest ||
            liveV2.Digest != v2Before.Digest && liveV2.Digest != v2After.Digest)
            throw new IOException("配置或编排在通道变更期间被修改；已保留备份，停止派发。");
        if (live.Digest != after.Digest) LegacyQueueSource.AtomicWrite(cfgPath, after.Bytes, live.IsCurrent);
        checkpoint?.Invoke("config");
        if (liveV2.Digest != v2After.Digest)
            LegacyQueueSource.AtomicWrite(V2(cfgPath), v2After.Bytes ?? throw new IOException("缺少编排候选。"), liveV2.IsCurrent);
        checkpoint?.Invoke("calendar");
        if (!after.SameBytes(cfgPath) || !v2After.SameBytes(V2(cfgPath)) || !pointer.IsCurrent())
            throw new IOException("通道变更回读不一致；已停止派发。");
        File.Delete(pointer.Path);
    }
}
