using System.Globalization;
using Yomori.Contracts;
using Yomori.Services;
using Yomori.ViewModels;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var cursor = new Cursor(Guid.NewGuid(), 7);
var id = Guid.NewGuid();
var start = DateTime.Today.AddDays(1 - RuntimeStatsTimeline.TrendDays);
var cut = new DateTimeOffset(start);
static void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}
static async Task Reject(Func<Task> action, string reason)
{
    try { await action(); }
    catch (InvalidOperationException) { return; }
    throw new Exception(reason);
}
static async Task Canceled(Func<Task> action)
{
    try { await action(); }
    catch (OperationCanceledException) { return; }
    throw new Exception("Late result survived cancellation");
}
HistoryReader Reader(Func<Command, Reply> send) => new(cursor.Epoch, (query, _) => Task.FromResult(send(query)));
RunInfo Run(DateTimeOffset begin, DateTimeOffset? end) =>
    new(Guid.NewGuid(), Guid.NewGuid().ToString("N"), "slot", end == null ? "running" : "completed", begin, end);
ActivityInfo Step(int i, DateTimeOffset at) => new("", i, "task", "completed", at, i * 1000L, 0, null);

// After a rollback, 50 later starts can precede the batch that crossed midnight in the list.
Check(Protocol.PageSize == 50, "Update the page boundary fixtures");
var crossed = Run(cut.AddHours(-2), cut.AddMinutes(2));
var batches = Enumerable.Range(1, 50).Select(i => Run(cut.AddMinutes(-i), cut.AddMinutes(-i).AddSeconds(10)))
    .Append(crossed).ToArray();
var steps = Enumerable.Range(1, 101).Select(i => Step(i, cut.AddSeconds(i))).ToArray();
var queries = new List<Command>();
var invalid = false;
Reply Backend(Command request)
{
    queries.Add(request);
    int offset = request.Offset;
    switch (request.Method)
    {
        case "history":
            return new(id, cursor, History: batches.Skip(offset).Take(50).ToArray(), More: offset + 50 < batches.Length);
        case "legacy-stats":
            return new(id, cursor, LegacyStats: new(72, 400, []));
        case "stats-page":
            ActivityInfo[] items = request.Target == crossed.Batch ? steps : [Step(1, cut.AddSeconds(-1))];
            if (invalid && request.Target == crossed.Batch) return new(id, cursor, ObjectId: "wrong", Activity: []);
            return new(id, cursor, ObjectId: request.Target, Activity: items.Skip(offset).Take(50).ToArray(), More: offset + 50 < items.Length);
        default: throw new Exception("Unexpected request " + request.Method);
    }
}
using (var model = new HostPageModels(cursor.Epoch, Backend))
{
    IStatsPage page = model;
    int updates = 0, failures = 0;
    page.StatsUpdated += () => updates++;
    page.StatsRefreshFailed += () => failures++;
    // The in-memory transport completes synchronously. Exercise the actual refresh loop.
    page.RefreshStats();
    Check(updates == 1 && failures == 0 && page.HasStatsTimeline, "First projection");
    Check(queries.Where(q => q.Method == "history").Select(q => q.Offset).SequenceEqual([0, 50]), "51 batches");
    Check(queries.Where(q => q.Target == crossed.Batch).Select(q => q.Offset).SequenceEqual([0, 50, 100]), "101 steps");
    Check(!queries.Any(q => q.Method == "totals"), "Totals must be on demand");
    var trend = new RuntimeStatsTrend(page.StatsRuns);
    Check(trend.Runs.Count == 101 && trend.TotalSeconds == 5151 && trend.On(start) == (101, 5151L), "Dated task totals");
    Check(model.RetainedTasks == 101 && model.HistoryLegacyText.Contains("72"), "Bounded settled data, separate archive");
    queries.Clear();
    page.RefreshStats();
    Check(updates == 2 && queries.Count == 2 && queries.All(q => q.Method == "history"), "Warm cache");
    // A different rollback takes place between a step and batch settlement.
    batches[^1] = crossed with { Finished = cut.AddSeconds(-1) };
    steps = [Step(1, cut), Step(1, cut), Step(2, cut.AddTicks(-1)), Step(3, new DateTimeOffset(start.AddDays(60))),
        Step(4, cut) with { Child = "child" }, Step(5, cut) with { DurationMs = null }];
    model.InvalidateDay();
    page.RefreshStats();
    Check(updates == 3 && page.StatsRuns.Single().Seconds == 1, "Filter task time despite earlier settlement");
    page.ReleaseUnusedTimeline();
    Check(!page.HasStatsTimeline && page.StatsRuns.Count == 0 && model.RetainedTasks == 0, "Release cache");
    invalid = true;
    page.RefreshStats();
    Check(updates == 3 && failures == 1 && !page.HasStatsTimeline, "Wrong batch cannot publish a partial trend");
    invalid = false;
    batches[^1] = crossed with { State = "running", Finished = null };
    page.RefreshStats();
    steps = [Step(7, cut)];
    page.RefreshStats();
    Check(updates == 5 && page.StatsRuns.Single().Seconds == 7 && model.RetainedTasks == 0, "Running batch never cached");
}

IStatsPage? releasing = null;
var abandoned = new List<int>();
using (var model = new HostPageModels(cursor.Epoch, c =>
{
    if (c.Method == "stats-page")
    {
        abandoned.Add(c.Offset);
        releasing!.ReleaseUnusedTimeline();
    }
    return Backend(c);
}))
{
    releasing = model;
    int callbacks = 0;
    releasing.StatsUpdated += () => callbacks++;
    releasing.StatsRefreshFailed += () => callbacks++;
    releasing.RefreshStats();
    Check(abandoned.SequenceEqual([0]) && callbacks == 0 && !releasing.HasStatsTimeline && model.RetainedTasks == 0,
        "Release while loading suppresses late results and further batches");
}

var channels = Enumerable.Range(0, 101).Select(i => new ChannelTotals(i == 0 ? "" : $"channel-{i:D3}", i, 2, 3, 4, 1200)).ToArray();
var calls = new List<int>();
Reply Totals(Command request)
{
    Check(request == new Command("totals", Offset: request.Offset), "Read-only totals command");
    calls.Add(request.Offset);
    return new(id, cursor, Totals: channels.Skip(request.Offset).Take(50).ToArray(), More: request.Offset + 50 < channels.Length);
}
using (var model = new HostPageModels(cursor.Epoch, Totals))
{
    IChannelTotalsPage totals = model;
    var rows = await totals.ReadChannelTotalsAsync(default);
    Check(calls.SequenceEqual([0, 50, 100]) && rows.Length == 101, "All totals pages");
    Check(rows[0].StartsWith("本机") && rows[^1].StartsWith("channel-100") && rows[^1].Contains("完成 100") &&
          rows[^1].Contains("异常 2") && rows[^1].Contains("停止 3") && rows[^1].Contains("待核实 4") &&
          rows[^1].Contains("累计 1.2 秒"), "Local and archived channels");
    Check(!((IStatsPage)model).HasStatsTimeline, "No implicit trend refresh");
}
var drift = cursor with { Sequence = 8 };
IChannelTotalsPage? stale = null;
using (var model = new HostPageModels(cursor.Epoch, c =>
{
    ((HostPageModels)stale!).Disconnect();
    return Totals(c);
}))
{
    stale = model;
    var connection = stale.HistoryConnection;
    calls.Clear();
    await Canceled(() => stale.ReadChannelTotalsAsync(default));
    Check(connection.IsCancellationRequested && calls.SequenceEqual([0]), "Disconnect invalidates the open totals view");
}
await Reject(() => Reader(c => Totals(c) with { Position = c.Offset == 0 ? cursor : drift }).TotalsAsync(default), "Drift");
await Reject(() => Reader(c => Totals(c) with { Position = new(Guid.NewGuid(), 7) }).TotalsAsync(default), "Wrong epoch");
await Reject(() => Reader(c => new(id, cursor, Totals: [channels[0]], More: c.Offset == 0)).TotalsAsync(default), "Duplicate local");
await Reject(() => Reader(_ => new(id, cursor, Totals: [channels[0] with { Uncertain = -1 }])).TotalsAsync(default), "Negative total");
await Reject(() => Reader(_ => new(id, cursor, Totals: [], More: true)).TotalsAsync(default), "Empty middle page");
await Reject(() => Reader(_ => new(id, cursor, Totals: channels)).TotalsAsync(default), "Oversized page");
await Reject(() => Reader(c => Backend(c) with { Position = c.Offset == 0 ? cursor : drift }).HistoryAsync(null, default), "History drift");
await Reject(() => Reader(c => new(id, cursor, History: [crossed], More: c.Offset == 0)).HistoryAsync(null, default), "Duplicate batch");
using (var stop = new CancellationTokenSource())
{
    var late = Reader(c => { stop.Cancel(); return Totals(c); });
    calls.Clear();
    await Canceled(() => late.TotalsAsync(stop.Token));
    Check(calls.SequenceEqual([0]), "No following exchange after cancellation");
}
using (var stop = new CancellationTokenSource())
{
    stop.Cancel();
    await Canceled(() => Reader(_ => throw new Exception("Sent after cancel")).HistoryAsync(null, stop.Token));
}
Console.WriteLine("PASS L01: history 51, steps 101, channel totals 101, time boundaries, caching, rejection and cancellation");
