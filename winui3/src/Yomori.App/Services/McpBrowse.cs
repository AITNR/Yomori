using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Yomori.Services;

// Read projections only. A browse cursor is not a stable task ID or launch approval.
internal static class McpBrowse
{
    internal const int DefaultLimit = 10;
    internal const int MaxLimit = 50;
    internal const int MaxCursorLength = 96;
    internal sealed record ChannelRow(string Id, string Name, string State, bool AgentOnline, bool McpReady);
    internal sealed record TaskRow(int Index, string? ChannelId, string Name, bool Enabled, string Kind);
    internal sealed record Result(object? Data, string? Error);
    internal sealed record Page<T>(T[] Items, int Total, string? NextCursor);

    internal static Result Channels(string? channelId, IReadOnlyList<ChannelRow> channels, IReadOnlyList<TaskRow> tasks,
        bool running, bool abnormal, bool control, int? limit, string? cursor)
    {
        var counts = tasks.Where(t => !string.IsNullOrEmpty(t.ChannelId)).GroupBy(t => t.ChannelId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (Total: g.Count(), Enabled: g.Count(t => t.Enabled)), StringComparer.OrdinalIgnoreCase);
        // Live states may change between pages, but identity and order must not.
        var page = Slice(channels, "status:" + channelId, limit, cursor, c => new { c.Id, c.Name });
        if (page is null) return InvalidPage();
        var rows = page.Items.Select(c =>
        {
            var count = counts.GetValueOrDefault(c.Id);
            return new { id = c.Id, name = c.Name, state = c.State, agentOnline = c.AgentOnline,
                mcpReady = c.McpReady, taskCount = count.Total, enabledTaskCount = count.Enabled };
        }).ToArray();
        return new(new { view = "summary", controlAllowed = control, queue = new { isRunning = running, hasAbnormal = abnormal },
            total = page.Total, channels = rows, nextCursor = page.NextCursor }, null);
    }

    internal static Result Tasks(string channelId, IReadOnlyList<TaskRow> all, bool running, int? limit, string? cursor)
    {
        // The input contains the legacy global display indices, in actual queue order.
        var scoped = all.Where(t => string.Equals(t.ChannelId, channelId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var page = Slice(scoped, "tasks:" + channelId, limit, cursor, t => t);
        if (page is null) return InvalidPage();
        var rows = page.Items.Select(t => new { index = t.Index, name = t.Name, enabled = t.Enabled, kind = t.Kind }).ToArray();
        return new(new { view = "summary", channelId, isRunning = running, total = page.Total, tasks = rows,
            nextCursor = page.NextCursor }, null);
    }

    private static Result InvalidPage() => new(null, "无效的分页大小，或游标已失效；请按当前范围从第一页重新读取。");

    internal static Page<T>? Slice<T>(IReadOnlyList<T> rows, string scope, int? limit, string? cursor, Func<T, object> identity)
    {
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit || cursor?.Length > MaxCursorLength) return null;
        var offset = 0;
        var needsStamp = cursor is not null || rows.Count > size;
        var stamp = needsStamp ? Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { scope, size, entries = rows.Select(identity) }))) : "";
        if (cursor is not null && (cursor.Length < 66 || cursor[64] != '.' ||
            !cursor.AsSpan(0, 64).SequenceEqual(stamp.AsSpan()) ||
            !int.TryParse(cursor.AsSpan(65), NumberStyles.None, CultureInfo.InvariantCulture, out offset) ||
            offset <= 0 || offset >= rows.Count || offset % size != 0)) return null;
        var items = rows.Skip(offset).Take(size).ToArray();
        var end = offset + items.Length;
        return new(items, rows.Count, end < rows.Count ? $"{stamp}.{end.ToString(CultureInfo.InvariantCulture)}" : null);
    }
}
