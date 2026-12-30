using System.Text.Json;
using Yomori.Models;
using Yomori.UseCases.Runs;
using Yomori.Services;

internal static class McpBrowseChecks
{
    internal static Task Run()
    {
        McpBrowse.TaskRow[] tasks =
        [
            new(1, "a", "first", true, "script"),
            new(2, "b", "other channel", true, "script"),
            new(3, "a", "second", false, "script"),
        ];
        var first = Read(McpBrowse.Tasks("a", tasks, false, 1, null));
        var cursor = first.GetProperty("nextCursor").GetString()!;
        Require(first.GetProperty("total").GetInt32() == 2, "Count must be scoped");
        Require(first.GetProperty("tasks")[0].GetProperty("index").GetInt32() == 1, "First display index");
        var last = Read(McpBrowse.Tasks("a", tasks, false, 1, cursor));
        Require(last.GetProperty("tasks")[0].GetProperty("index").GetInt32() == 3, "Retain global display index and queue order");
        var ordinary = tasks.Select(t => TaskConfig.CreateWait(t.ChannelId!, t.Index)).ToArray();
        var index = last.GetProperty("tasks")[0].GetProperty("index").GetRawText();
        Require(ReferenceEquals(LegacyQueueQuery.Find(ordinary, index, "A"), ordinary[2]),
            "the second page's index selects the same global task, independent of channel casing");
        Require(LegacyQueueQuery.Find(ordinary, "2", "a") is null &&
            ReferenceEquals(LegacyQueueQuery.Find(ordinary, "2", null), ordinary[1]),
            "a channel restricts access but never renumbers interleaved tasks");
        Require(last.GetProperty("nextCursor").ValueKind == JsonValueKind.Null, "No cursor after final page");
        Require(McpBrowse.Tasks("b", tasks, false, 1, cursor).Error is not null, "Wrong scope must fail");
        Require(McpBrowse.Tasks("a", tasks.Reverse().ToArray(), false, 1, cursor).Error is not null, "Reorder must invalidate cursor");
        Require(McpBrowse.Tasks("a", tasks, false, 2, cursor).Error is not null, "Page size changed");
        Require(McpBrowse.Tasks("a", tasks, false, 51, null).Error is not null, "Max page limit");
        Require(McpBrowse.Tasks("a", tasks, false, 1, "invalid").Error is not null, "Malformed cursor");

        McpBrowse.ChannelRow[] channels = [new("a", "A", "Connected", true, true), new("b", "B", "Disconnected", false, false)];
        var status = Read(McpBrowse.Channels(null, channels, tasks, false, false, false, 1, null));
        Require(status.GetProperty("total").GetInt32() == 2, "Channel count");
        var a = status.GetProperty("channels")[0];
        Require(a.GetProperty("taskCount").GetInt32() == 2 && a.GetProperty("enabledTaskCount").GetInt32() == 1, "Separate task counts");
        Require(!a.TryGetProperty("user", out _) && !status.TryGetProperty("recentLogs", out _), "Summary must omit user and logs");
        var sc = status.GetProperty("nextCursor").GetString()!;
        channels[1] = channels[1] with { State = "Connected", AgentOnline = true };
        var second = Read(McpBrowse.Channels(null, channels, tasks, false, false, false, 1, sc));
        Require(second.GetProperty("channels")[0].GetProperty("state").GetString() == "Connected", "Live state is not queue identity");
        Require(McpBrowse.Tasks("a", tasks, false, 1, sc).Error is not null, "Status cursor must not open task pages");
        return Task.CompletedTask;
    }

    private static JsonElement Read(McpBrowse.Result result)
    {
        Require(result.Error is null, result.Error ?? "");
        return JsonSerializer.SerializeToElement(result.Data);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
