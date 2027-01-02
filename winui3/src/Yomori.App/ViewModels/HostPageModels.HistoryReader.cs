using Yomori.Contracts;

namespace Yomori.ViewModels;

// Each reader belongs to one connected Host generation. Only append-only stats
// can safely span different sequence numbers without restarting the page set.
internal sealed class HistoryReader(Guid epoch, Func<Command, CancellationToken, Task<Reply>> query)
{
    internal async Task<Reply> ReadAsync(Command command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var reply = await query(command, ct);
        ct.ThrowIfCancellationRequested();
        if (reply.Position.Epoch != epoch) throw new InvalidOperationException("后台已重新启动，请重新打开记录。");
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message);
        if ((command.Method is "stats-page" or "activity" or "script-lines" or "findings") &&
            (reply.ObjectId != command.Target || reply.Run is { } run && run.Batch != command.Target))
            throw new InvalidOperationException("返回的批次不匹配，请刷新后重试。");
        return reply;
    }

    // Neither batch timestamp bounds task completion when the system clock changes.
    // Only the task projection can filter dates.
    internal Task<RunInfo[]> HistoryAsync(Cursor? cursor, CancellationToken ct) =>
        StablePagesAsync<RunInfo>("history", cursor, r => r.History,
            run => Guid.TryParseExact(run.Batch, "N", out var batch) ? batch.ToString("N") : null, ct);

    internal Task<ChannelTotals[]> TotalsAsync(CancellationToken ct) =>
        StablePagesAsync<ChannelTotals>("totals", null, r => r.Totals,
            t => t.Completed < 0 || t.Failed < 0 || t.Stopped < 0 || t.Uncertain < 0 || t.DurationMs < 0 ? null : t.Channel, ct);

    private async Task<T[]> StablePagesAsync<T>(string method, Cursor? cursor, Func<Reply, T[]?> select,
        Func<T, string?> key, CancellationToken ct)
    {
        var rows = new List<T>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var reply = await ReadAsync(new(method, Offset: rows.Count), ct);
            cursor ??= reply.Position;
            if (reply.Position != cursor) throw new InvalidOperationException("历史列表已变化，请刷新后重试。");
            foreach (var row in Page(select(reply), reply.More))
            {
                // The empty channel key denotes local execution.
                if (row is null || key(row) is not { } id || !seen.Add(id))
                    throw new InvalidOperationException("历史记录无效或重复，请刷新后重试。");
                rows.Add(row);
            }
            if (!reply.More) return rows.ToArray();
        }
    }

    internal async Task<LegacyStatsPage> LegacyAsync(CancellationToken ct)
    {
        var rows = new List<LegacyStatsRow>();
        var seen = new HashSet<(int Source, int Batch, int Ordinal)>();
        LegacyStatsPage? first = null;
        while (true)
        {
            var reply = await ReadAsync(new("legacy-stats", Offset: rows.Count), ct);
            var page = reply.LegacyStats ?? throw new InvalidOperationException();
            if (page.Loading)
            {
                if (first != null) throw new InvalidOperationException();
                await Task.Delay(200, ct);
                continue;
            }
            first ??= page;
            if (first.Count != page.Count || first.Seconds != page.Seconds || first.Undated != page.Undated ||
                page.Count < 0 || page.Seconds < 0 || page.Undated < 0) throw new InvalidOperationException();
            foreach (var row in Page(page.Rows, reply.More))
            {
                if (row.Source <= 0 || row.Batch <= 0 || row.Ordinal <= 0 || row.Seconds < 0 ||
                    !seen.Add((row.Source, row.Batch, row.Ordinal))) throw new InvalidOperationException();
                rows.Add(row);
            }
            if (!reply.More) return first with { Rows = rows.ToArray() };
        }
    }

    internal async Task<T[]> RowsAsync<T>(Command command, Func<Reply, T[]?> select, CancellationToken ct)
    {
        var rows = new List<T>();
        Cursor? cursor = null;
        string? phase = null;
        while (true)
        {
            var reply = await ReadAsync(command with { Offset = rows.Count }, ct);
            if (command.Method == "findings")
            {
                // The model can finish without changing the Host cursor. Never
                // concatenate partial rule results with the final model output.
                if (phase != null && phase != reply.Findings?.Phase) throw new InvalidOperationException("异常分析状态已变化，请重试。");
                phase = reply.Findings?.Phase;
            }
            if (command.Method != "stats-page" && cursor != null && reply.Position != cursor)
            {
                // An active newest-first log can roll between requests. Never
                // concatenate the shifted page. Catch up on the next snapshot.
                if (command.Method is "activity" or "script-lines") break;
                throw new InvalidOperationException("记录已改变，请重新打开。");
            }
            cursor = reply.Position;
            var page = Page(select(reply), reply.More);
            rows.AddRange(page);
            if (!reply.More || phase == "analyzing") break;
        }
        if (command.Method != "stats-page") rows.Reverse();
        return rows.ToArray();
    }

    private static T[] Page<T>(T[]? rows, bool more) => rows is null || rows.Length > Protocol.PageSize || more && rows.Length == 0
        ? throw new InvalidOperationException("历史分页不完整，请刷新后重试。") : rows;

    // Retain occurrence counts. A set would discard legitimate identical lines.
    // A shorter first read can later grow backwards into the same retained tail.
    internal static int NewStart<T>(T[] previous, T[] current) where T : IEquatable<T>
    {
        if (previous.Length == 0) return 0;
        for (int count = Math.Min(previous.Length, current.Length); count > 0; count--)
        {
            var suffix = previous.AsSpan(previous.Length - count);
            if (current.AsSpan(0, count).SequenceEqual(suffix)) return count;
            if (count != previous.Length) continue;
            int at = current.AsSpan().IndexOf(suffix);
            if (at >= 0) return at + count;
        }
        return 0;
    }

    internal static string State(string state) => state switch
    {
        "completed" => "已完成", "failed" => "失败", "timeout" => "已超时", "stopped" => "已停止",
        "running" or "started" => "执行中", "launched" => "已启动，未等待退出", "waiting" => "等待中",
        "skipped" => "已跳过", "uncertain" or "acknowledged" => "待核实", _ => state
    };

    internal static string Describe(RunInfo run) => $"{run.Started.LocalDateTime:MM/dd HH:mm:ss} · {State(run.State)} · {run.Batch}";
    internal static string Format(ScriptLine line) => $"[{line.Time}] " + (line.Kind.ToLowerInvariant() switch
    {
        "taskfail" or "nodefail" or "error" or "fail" => "错误 · ", "warn" or "warning" => "警告 · ",
        "taskdone" => "完成 · ", _ => string.Empty
    }) + $"{Channel(line.Channel)} · {line.Task} · {line.Text}";
    internal static string Channel(string id) => id.Length == 0 ? "本机" : "通道 · " + id;
    internal static string Format(ActivityInfo row) => $"[{row.At.LocalDateTime:HH:mm:ss}] {Channel(row.Channel)} · " +
        $"{(row.Child == null ? "任务" : "子任务")} {row.Index} · {row.Name} · {State(row.State)}" +
        (row.ExitCode is int code ? $" · 退出码 {code}" : string.Empty);
}
