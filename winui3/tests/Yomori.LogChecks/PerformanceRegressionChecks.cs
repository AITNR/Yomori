using System.Collections.Specialized;
using System.Text;
using Yomori.Models;
using Yomori.Services;

internal static class PerformanceRegressionChecks
{
    private static readonly DateTime Day = new(2026, 10, 21);
    private sealed record Row(string Text, string Level);

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    private static RuntimeStatsRun Run(DateTime end, long seconds, string channel = "local", string task = "task",
        string id = "", string source = "test") =>
        new(source, end, new RuntimeRecord { TaskName = task, ElapsedSeconds = seconds })
        {
            Channel = channel, ArchiveId = channel == "local" ? id : RuntimeStatsTimeline.ArchiveId(id),
        };

    private static TaskLogFindings.Finding At(DateTime date, string task = "task", string id = "") =>
        new(0, date, task, "test", RunId: id);

    internal static void CheckRunMatching()
    {
        var local = Run(Day.AddSeconds(10), 10, id: "AB");
        var remote = Run(Day.AddSeconds(10), 10, "desk", id: "AB");
        var overlap = Run(Day.AddSeconds(3), 3, id: "CD");
        var previous = Run(Day.AddMilliseconds(-500), 5, task: "previous");
        var next = Run(Day.AddDays(1).AddMilliseconds(500), 0, task: "next");
        var overnight = Run(Day.AddSeconds(2), 40, task: "overnight");
        var rows = new[] { local, remote, overlap, previous, next, overnight }
            .Concat(Enumerable.Range(1, 30).Select(i => Run(Day.AddDays(-i), 60))).ToArray();
        var index = new RuntimeRunIndex(rows, Day);
        void Same(RuntimeStatsRun? expected, DateTime when, string task = "task", string id = "", string channel = "local")
        {
            var finding = At(when, task, id);
            Check(ReferenceEquals(index.Find(channel, finding), expected), "indexed expectation: " + task);
        }
        // Exercise the indexed path even when small snapshots deliberately use an initial linear pass.
        for (int i = 0; i < 20; ++i) Same(local, Day, id: "AB");
        Same(null, Day.AddSeconds(2)); // ambiguity is not a reason to guess
        Same(local, Day, "TASK", "ab");
        Same(remote, Day.AddSeconds(2), "tAsK", "AB", "DESK");
        Same(null, Day.AddSeconds(2), "task", "ab", "DESK"); // hash uses case-sensitive original ID
        Same(local, Day.AddSeconds(-1), id: "AB");
        Same(null, Day.AddSeconds(-1).AddTicks(-1), id: "AB");
        Same(local, Day.AddSeconds(11).AddTicks(-1));
        Same(null, Day.AddSeconds(11));
        Same(null, Day.AddMinutes(1));
        Same(previous, Day, "previous");
        Same(next, Day.AddDays(1).AddTicks(-1), "next");
        Same(overnight, Day, "overnight");
        Same(overnight, Day.AddSeconds(-30), "overnight");
        foreach (var edge in new[] { DateTime.MinValue, DateTime.MaxValue })
        {
            var atLimit = Run(edge, 5);
            var atIndex = new RuntimeRunIndex(new[] { atLimit }, edge);
            Check(atIndex.Find("local", At(edge)) == atLimit, "saturating time tolerance");
        }
        var interrupted = new RuntimeRunIndex(rows, Day, new CancellationToken(canceled: true));
        try { interrupted.Find("local", At(Day)); Check(false, "find cancellation"); }
        catch (OperationCanceledException) { Check(true, "find cancellation"); }
    }

    internal static void CheckLogWindow()
    {
        var developer = false;
        var rowsCreated = 0;
        var logs = new LogDisplayWindow<Row>(4000,
            text => developer || !text.Contains("[memory]", StringComparison.OrdinalIgnoreCase),
            (text, level) => { rowsCreated++; return new Row(text, level); });
        string[] source = { "正常", "[memory] 1", "WARN", "ERROR", "错误", "失败", "异常", "完成", "警告" };
        foreach (var item in source) logs.Append(item);
        Check(logs.Visible.Count == 8 && logs.Filtered.Count == 0 && rowsCreated == 0, "hidden page creates no rows");
        logs.Attach();
        var visibleRows = logs.Filtered.ToArray();
        logs.Filter("warnings");
        Check(logs.Filtered.Select(row => row.Text).SequenceEqual(new[] { "WARN", "ERROR", "错误", "失败", "异常", "警告" }),
            "warnings contain English and Chinese errors");
        logs.Filter("errors");
        Check(logs.Filtered.Count == 4 && logs.Filtered.All(row => row.Level == "Error"), "error badge/filter parity");
        var allocated = rowsCreated;
        logs.Filter("all");
        Check(allocated == rowsCreated && logs.Filtered.Zip(visibleRows).All(pair => ReferenceEquals(pair.First, pair.Second)),
            "active filter rebuild reuses immutable projected objects");
        logs.Filter("errors");
        var saved = logs.ClearWithUndo();
        Check(saved.SequenceEqual(source) && !logs.HasHidden, "full raw undo snapshot");
        Check(logs.ClearWithUndo().Length == 0, "second clear is empty");
        logs.Append("ERROR-new");
        logs.Restore(saved);
        Check(logs.Filtered.Count == 5 && logs.Filtered[^1].Text == "ERROR-new" && logs.HasHidden,
            "undo keeps new rows last");
        developer = true;
        logs.RefreshVisibility();
        logs.Filter("all");
        Check(logs.Filtered.Select(row => row.Text).SequenceEqual(source.Append("ERROR-new")), "diagnostics restored");
        logs.Attach(); logs.Detach();
        Check(logs.Filtered.Count == 10, "multiple viewers");
        logs.Detach();
        Check(logs.Filtered.Count == 0, "last viewer releases projected rows");
        for (var i = 0; i < 4100; ++i) logs.Append("line-" + i);
        var previous = logs.ClearWithUndo();
        logs.Append("after 1");
        logs.Append("after 2");
        logs.Restore(previous);
        Check(logs.Visible.Count == 4000 && logs.Visible[0] == "line-102" && logs.Visible[^1] == "after 2", "capacity");
        var notifications = 0;
        logs.Filtered.CollectionChanged += (_, e) =>
        {
            notifications++;
            Check(e.Action == NotifyCollectionChangedAction.Reset, "only Reset on batch");
        };
        logs.Attach();
        Check(notifications == 1 && logs.Filtered.Count == 4000, "one rebuild notification");
        logs.Filter("errors");
        Check(notifications == 2 && logs.Filtered.Count == 0, "one filter notification");

        // Constant string instances and repeated messages must evict by position, not by value.
        developer = false;
        var small = new LogDisplayWindow<string>(17, text => developer || !text.Contains("[memory]"), (t, _) => t);
        small.Attach();
        var expected = new Queue<string>();
        var rng = new Random(1234);
        var filter = "all";
        for (var i = 0; i < 2000; ++i)
        {
            if (i % 19 == 0) { developer = !developer; small.RefreshVisibility(); }
            if (i % 29 == 0) { filter = new[] { "warnings", "errors", "all" }[rng.Next(3)]; small.Filter(filter); }
            var item = source[rng.Next(source.Length)];
            expected.Enqueue(item);
            if (expected.Count > 17) expected.Dequeue();
            small.Append(item);
            var visible = expected.Where(t => developer || !t.Contains("[memory]"));
            Check(visible.SequenceEqual(small.Visible), "window visible order");
            Check(visible.Where(t => filter == "all" || t is "ERROR" or "错误" or "失败" or "异常"
                || (filter == "warnings" && t is "警告" or "WARN")).SequenceEqual(small.Filtered), "window filtered order");
        }
    }

    internal static void CheckArchiveReader()
    {
        // Byte offsets must refer to actual file bytes even with UTF-8, CRLF, partial writes and a BOM.
        var first = "\uFEFF进度 🚀\r\n";
        var text = first + new string('a', 32768 - Encoding.UTF8.GetByteCount(first) - 1)
            + "\n" + new string('b', 32767) + "尾部\n" + new string('x', 150000) + "\n\n结尾\npartial";
        var bytes = Encoding.UTF8.GetBytes(text);
        foreach (var offset in new[] { 0, Encoding.UTF8.GetByteCount(first) })
        foreach (var length in new[] { 32768, 65537, bytes.Length - 7, bytes.Length })
        {
            var expected = ReferenceArchive(bytes, offset, length);
            var actual = ReadArchive(bytes, offset, length);
            Check(expected.SequenceEqual(actual), $"archive range {offset}..{length}");
        }
        using var shortStream = new MemoryStream(bytes);
        var shortRead = new ArchiveRowReader(shortStream, 0, bytes.Length + 1L);
        while (shortRead.Next(static () => true, default, out _)) { }
        Check(shortRead.ShortRead, "archive truncated on disk");
        using var cancelled = new MemoryStream(bytes);
        var paused = new ArchiveRowReader(cancelled, 0, bytes.Length);
        Check(!paused.Next(static () => false, default, out _) && paused.Position == 0, "disabled model");
        try { paused.Next(static () => true, new CancellationToken(true), out _); Check(false, "reader cancellation"); }
        catch (OperationCanceledException) { Check(true, "reader cancellation"); }
    }

    private static List<(string Text, long End)> ReferenceArchive(byte[] bytes, int offset, int length)
    {
        var result = new List<(string, long)>();
        using var input = new MemoryStream(bytes) { Position = offset };
        using var stream = new BufferedStream(input, 32 * 1024);
        using var row = new MemoryStream();
        for (var position = offset; position < length;)
        {
            var value = stream.ReadByte();
            if (value < 0) break;
            position++;
            if (value != '\n')
            {
                if (row.Length < 64 * 1024) row.WriteByte((byte)value);
                continue;
            }
            var text = Encoding.UTF8.GetString(row.GetBuffer(), 0, (int)row.Length).TrimEnd('\r');
            if (offset == 0) text = text.TrimStart('\uFEFF');
            row.SetLength(0);
            result.Add((text, position));
            offset = position;
        }
        return result;
    }

    private static List<(string Text, long End)> ReadArchive(byte[] bytes, int offset, int length)
    {
        var result = new List<(string, long)>();
        using var stream = new MemoryStream(bytes) { Position = offset };
        var reader = new ArchiveRowReader(stream, offset, length);
        while (reader.Next(static () => true, default, out var text))
            result.Add((text, reader.Position));
        return result;
    }

    internal static void CheckProbe()
    {
        foreach (var marker in new[] { "!!!OnEventNotify!!!", "[msg=Tasker.", "MaaNS::", "MaaNs::" })
        foreach (var start in new[] { 0, 1, 4092, 4095, 4096, 4097, 524269, 524277, 524287, 524288 })
        {
            var data = Encoding.Latin1.GetBytes(new string('z', start) + marker);
            using var samples = new MemoryStream(data);
            var shouldMatch = marker != "MaaNs::" && start + marker.Length <= 512 * 1024;
            Check(ExternalLogGrammar.ProbeMaafw(samples) == shouldMatch, $"probe {marker} @ {start}");
        }
        using var empty = new MemoryStream();
        Check(ExternalLogGrammar.ProbeMaafw(empty) == null, "defer empty probe");
    }

    internal static void CheckLazyTimeline(string directory)
    {
        var folder = Path.Combine(directory, "timeline");
        Directory.CreateDirectory(folder);
        var rows = new[]
        {
            new RuntimeRecord { SessionId = "1", TaskName = "today", ElapsedSeconds = 3, Time = "2026-10-21 07:25:01" },
            new RuntimeRecord { SessionId = "2", TaskName = "before", ElapsedSeconds = 5, Time = "2025-11-01 11:12:13" },
            new RuntimeRecord { SessionId = "3", TaskName = "today", ElapsedSeconds = 7, Time = "2026-10-21 22:25:01" },
        };
        File.WriteAllText(Path.Combine(folder, "session_test.json"), System.Text.Json.JsonSerializer.Serialize(rows));
        var sources = Array.Empty<StatsSource>();
        Check(RuntimeStatsTimeline.LoadIfObserved(false, folder, sources, Day) is null, "no page: no timeline");
        var loaded = RuntimeStatsTimeline.LoadIfObserved(true, folder, sources, Day)!;
        Check(loaded.Count == 2 && loaded[0].Seconds == 7, "page loads and orders the requested 60 days");
        var timeline = new RuntimeStatsTrend(loaded);
        Check(ReferenceEquals(loaded, timeline.Runs) && timeline.TotalSeconds == 10 &&
            timeline.On(Day) == (2, 10L) && timeline.On(Day.AddDays(-1)) == (0, 0L), "calendar summary");
        var filtered = new RuntimeStatsTrend(loaded, "not present");
        Check(filtered.Runs.Count == 0 && filtered.TotalSeconds == 0, "empty source");
    }
}
