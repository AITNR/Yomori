using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

static void Check(bool condition, string scenario)
{
    if (!condition) throw new Exception(scenario);
}

static async Task Reject(Func<Task> action, string scenario)
{
    try { await action(); }
    catch (InvalidOperationException) { return; }
    throw new Exception(scenario);
}

var epoch = Guid.NewGuid();
var cursor = new Cursor(epoch, 41);
var batch = Guid.NewGuid().ToString("N");
var request = new Command("script-lines", Target: batch);
var one = new ScriptLine("", "A", "same", "warn", "09:31");
var two = one with { Text = "next" };
var extra = one with { Text = "older" };
var id = Guid.NewGuid();
HistoryReader Reader(Func<Command, Reply> query) => new(epoch, (command, _) => Task.FromResult(query(command)));
var reader = Reader(command => command.Offset switch
{
    0 => new(id, cursor, ObjectId: batch, Lines: [two, one], More: true),
    2 => new(id, cursor, ObjectId: batch, Lines: [one, extra]),
    _ => throw new Exception("Incorrect offset")
});
var lines = await reader.RowsAsync(request, r => r.Lines, default);
Check(lines.SequenceEqual([extra, one, one, two]), "Chronological occurrence-preserving pages");
Check(HistoryReader.NewStart(lines, lines) == 4, "Repeated refresh");
Check(HistoryReader.NewStart([one, one], lines) == 3, "Historical tail expands backwards");
Check(HistoryReader.NewStart<ScriptLine>([one], [one, one]) == 1, "Repeated text remains visible");
Check(HistoryReader.NewStart<ScriptLine>([extra, one], [one, two]) == 1, "Rolling window");
var drift = Reader(command => new(id, cursor with { Sequence = cursor.Sequence + command.Offset },
    ObjectId: batch, Lines: [one], More: command.Offset == 0));
Check((await drift.RowsAsync(request, r => r.Lines, default)).Length == 1, "Never splice shifted pages");
await Reject(() => Reader(_ => new(id, new(Guid.NewGuid(), 1), ObjectId: batch)).ReadAsync(request, default), "Wrong epoch");
await Reject(() => Reader(_ => new(id, cursor, ObjectId: "other")).ReadAsync(request, default), "Wrong batch");
await Reject(() => Reader(_ => new(id, cursor, ObjectId: batch, More: true, Lines: []))
    .RowsAsync(request, r => r.Lines, default), "Empty continuation page");
using (var canceled = new CancellationTokenSource())
{
    var late = Reader(_ => { canceled.Cancel(); return new(id, cursor, ObjectId: batch, Lines: [one]); });
    try { await late.ReadAsync(request, canceled.Token); throw new Exception("Late result"); }
    catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
}

var finding = new Command("findings", Target: batch, Lease: Guid.NewGuid());
var calls = 0;
var analyzing = Reader(_ => { calls++; return new(id, cursor, ObjectId: batch, More: true, Findings: new("analyzing", [one])); });
await analyzing.RowsAsync(finding, r => r.Findings?.Rows, default);
Check(calls == 1, "Do not paginate temporary findings");
var switched = Reader(c => new(id, cursor, ObjectId: batch, More: c.Offset == 0,
    Findings: new(c.Offset == 0 ? "rules" : "complete", [one])));
await Reject(() => switched.RowsAsync(finding, r => r.Findings?.Rows, default), "Mixed finding phases");

var older = new LegacyStatsRow(1, 1, 1, DateTime.Today, "A", "ok", 8);
var legacy = Reader(c => new(id, cursor, More: c.Offset == 0,
    LegacyStats: new(24, 500, [older with { Ordinal = c.Offset + 1 }])));
var archive = await legacy.LegacyAsync(default);
Check(archive.Rows.Length == 2 && archive.Count == 24 && archive.Seconds == 500, "Totals remain separate from timeline");
await Reject(() => Reader(c => new(id, cursor, More: c.Offset == 0, LegacyStats: new(24, 500, [older])))
    .LegacyAsync(default), "Duplicate migrated page");

var window = new LogDisplayWindow<string>(4, _ => true, (line, _) => line);
window.Attach();
window.Append("first");
var undo = window.ClearWithUndo();
window.Append("warning");
window.Restore(undo);
Check(window.Filtered.SequenceEqual(["first", "warning"]), "Clear, live append and undo");
window.Filter("warnings");
Check(window.Filtered.SequenceEqual(["warning"]), "Filter after restore");
window.Detach();

var inbox = NotificationCenter.CreateProjection();
var item = new AppNotification { Title = "A" };
int published = 0;
inbox.Added += (_, _) => published++;
inbox.ReplaceProjection([item]);
inbox.MarkRead(item);
inbox.ReplaceProjection([item]);
inbox.Flush();
Check(inbox.Items.Count == 1 && inbox.UnreadCount == 0 && published == 0, "No replay or extra unread count");
Check(inbox.FilePath.Length == 0 && inbox.PersistenceWriteCount == 0, "Display cannot write local inbox");
Check(HistoryNotices.Version(["a", "b"]) == HistoryNotices.Version(["b", "a"]), "Order is irrelevant");
Check(HistoryNotices.Version(["a", "b"]) != HistoryNotices.Version(["a", "b", "new"]), "Protect arriving notices");
Console.WriteLine("Host history reader, log projection and notification checks passed.");
