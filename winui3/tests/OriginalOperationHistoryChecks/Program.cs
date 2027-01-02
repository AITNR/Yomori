using Yomori.Contracts;
using Yomori.ViewModels;

// In-memory diagnostic replies only. No Host, pipe, UI, journal or account is opened.
var epoch = Guid.NewGuid();
var basis = new Cursor(epoch, 12);
Cursor? live = basis;
var batch = Guid.NewGuid().ToString("N");
var checks = 0;
void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidOperationException(reason);
    checks++;
}

async Task Reject<T>(Func<Task> read) where T : Exception
{
    try { await read(); }
    catch (T) { checks++; return; }
    throw new InvalidOperationException("Unexpectedly accepted diagnostic page");
}

OperationInfo Row(int id, string state = "completed") => new(Guid.ParseExact(id.ToString("x32"), "N"),
    "start", state, batch, null);
OperationInfo[] Rows(int count) => Enumerable.Range(1, count).Select(i => Row(i)).ToArray();
Reply Data(OperationInfo[]? rows, bool more = false) => new(Guid.NewGuid(), basis,
    ObjectId: "NON_DISPLAY_FIELD", Operations: rows, More: more);
OperationHistoryReader Reader(Func<int, Reply> respond) => new(epoch, () => live, n => Task.FromResult(respond(n)));

foreach (int count in new[] { 0, 1, 50, 51, 101 })
{
    var data = Rows(count);
    var offsets = new List<int>();
    var reader = Reader(offset =>
    {
        offsets.Add(offset);
        return Data(data.Skip(offset).Take(50).ToArray(), offset + 50 < count);
    });
    var page = await reader.ReadAsync(true, default);
    int pageCount = Math.Max(1, (count + 49) / 50);
    Check(page.Number == 1 && page.Text.Contains("暂无操作记录") == (count == 0), "empty/first page");
    while (page.More && offsets.Count <= pageCount) page = await reader.ReadAsync(false, default);
    Check(!page.More && page.Number == pageCount && offsets.SequenceEqual(Enumerable.Range(0, pageCount).Select(i => i * 50)),
        "page count, offsets and end of list");
    await Reject<InvalidOperationException>(() => reader.ReadAsync(false, default));
    await reader.ReadAsync(true, default);
    Check(offsets.Last() == 0, "home did not reset paging");
}

var pending = Row(99, "uncertain");
var ack = Row(1, "acknowledged") with { Error = "interrupted" };
var projection = Reader(_ => Data([pending, ack, new(Row(2).Id, "unlisted", "BAD_FIELD", "BAD_FIELD", "BAD_FIELD")]));
var text = (await projection.ReadAsync(true, default)).Text;
Check(text.Contains(pending.Id.ToString("N")) && text.Contains("start") && text.Contains("结果待核对") &&
    text.Contains(batch) && text.Contains("interrupted") && text.Contains("结果未知"), "five fields and unknown outcome");
Check(!text.Contains("BAD_FIELD") && !text.Contains("NON_DISPLAY_FIELD") && !text.Contains("unlisted") &&
    text.Contains("未知操作"), "non-contract data in display");

foreach (var bad in new[] { Data(null), Data([null!]), Data([Row(0)]), Data([Row(1), Row(1)]),
    Data([Row(3), Row(2)]), Data([Row(1), pending]), Data(Rows(51)), Data(Rows(49), true), Data([], true) })
    await Reject<InvalidDataException>(() => Reader(_ => bad).ReadAsync(true, default));
await Reject<InvalidOperationException>(() => Reader(_ => Data([]) with
    { Error = new Fault("busy", "test", "NON_DISPLAY_FIELD", "NON_DISPLAY_FIELD") }).ReadAsync(true, default));
await Reject<InvalidOperationException>(() => Reader(_ => Data([]) with
    { Position = new Cursor(Guid.NewGuid(), 12) }).ReadAsync(true, default));

foreach (var next in new[] { Data([]), Data([Row(35)]), Data([Row(51, "uncertain")]),
    Data([Row(51)]) with { Position = new Cursor(epoch, 13) } })
{
    var reader = Reader(offset => offset == 0 ? Data(Rows(50), true) : next);
    await reader.ReadAsync(true, default);
    await Reject<InvalidDataException>(() => reader.ReadAsync(false, default));
    await Reject<InvalidOperationException>(() => reader.ReadAsync(false, default));
    Check((await reader.ReadAsync(true, default)).Number == 1, "restart after page drift");
}

using var closed = new CancellationTokenSource();
var inFlight = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
var delayed = new OperationHistoryReader(epoch, () => live, _ => inFlight.Task);
var waiting = delayed.ReadAsync(true, closed.Token);
closed.Cancel();
inFlight.SetResult(Data(Rows(1)));
await Reject<OperationCanceledException>(() => waiting);
await Reject<OperationCanceledException>(() => Reader(_ => throw new Exception("sent after close")).ReadAsync(true, closed.Token));
await Reject<InvalidDataException>(() => Reader(_ => { live = new Cursor(epoch, 13); return Data([]); }).ReadAsync(true, default));
live = basis;
await Reject<InvalidOperationException>(() => Reader(_ => { live = null; return Data([]); }).ReadAsync(true, default));
await Reject<InvalidOperationException>(() => Reader(_ => throw new Exception("sent offline")).ReadAsync(true, default));
Console.WriteLine($"OriginalOperationHistoryChecks PASS ({checks} checks)");
