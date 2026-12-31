using System.Text.Json;

// One trusted test caller, one synthetic slot, one host lifetime. No production command routing.
internal sealed class ControlProbe(CalendarProbe calendar)
{
    private readonly Guid _epoch = Guid.NewGuid();
    private readonly Dictionary<Guid, ControlRequest> _accepted = new();
    private readonly Dictionary<Guid, int> _bookmarks = new();
    private Task? _execution;
    private int _queries, _duplicates, _conflicts, _unknown, _stale;

    internal static async Task CheckAsync(string root, CancellationToken ct)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, "control")).FullName;
        var calendar = new CalendarProbe(path);
        var probe = new ControlProbe(calendar);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try { await probe.ExerciseAsync(lifetime.Token); }
        finally
        {
            lifetime.Cancel();
            if (probe._execution is { IsCompleted: false } pending)
            {
                try { await pending; } catch (Exception error) { Console.Error.WriteLine(error); }
            }
        }
    }

    private async Task ExerciseAsync(CancellationToken ct)
    {
        var operation = await ClientSession.RunAsync<Guid>("lose-response", ct, async (client, pipe, output, token) =>
        {
            await HandshakeAsync(pipe, token);
            var request = await ProbeWire.ReadAsync<ControlRequest>(pipe, token);
            // The execution uses the owner lifetime, never the connection deadline.
            var reply = await HandleAsync(request, ct);
            if (reply.Outcome != "accepted" || reply.Run is not { Starts: 1, Finishes: 0 })
                throw new InvalidOperationException("No execution before response loss");
            pipe.Dispose(); // Discard the entire reply, including its length prefix.
            await client.WaitForExitAsync(token);
            if (client.ExitCode != 0 || Guid.ParseExact((await output).Trim(), "N") != request.Operation)
                throw new InvalidOperationException("Caller did not retain its ID across response loss");
            Console.WriteLine($"control lost-response client={client.Id} host={Environment.ProcessId} epoch={_epoch:N} operation={request.Operation:N}");
            return request.Operation;
        });
        var original = calendar.ReadRun();
        var recovery = new List<double>();
        for (int attempt = 1; attempt <= 50; ++attempt)
        {
            if (attempt == 26)
            {
                calendar.CompleteExecutor();
                await _execution!.WaitAsync(ct);
            }
            var expected = attempt <= 25 ? original : original with { Status = "completed", Finishes = 1 };
            bool measure = attempt is 2 or 3 or 4;
            var report = await ClientSession.RunAsync<ControlReport>(measure ? "measure" : "recover", ct,
                async (client, pipe, output, token) =>
                {
                    await HandshakeAsync(pipe, token);
                    while (true)
                    {
                        var request = await ProbeWire.ReadAsync<ControlRequest>(pipe, token);
                        if (request == new ControlRequest(_epoch, operation, "done", "")) break;
                        var reply = await HandleAsync(request, ct);
                        await ProbeWire.WriteAsync(pipe, reply, token);
                    }
                    await client.WaitForExitAsync(token);
                    if (client.ExitCode != 0) throw new InvalidOperationException($"Recovery client failed: {client.ExitCode}");
                    var result = JsonSerializer.Deserialize<ControlReport>(await output) ?? throw new InvalidDataException();
                    Console.WriteLine($"control reconnect={attempt} client={client.Id} batch={result.Run.Batch} claim={result.Run.Claim} state={result.Run.Status}");
                    return result;
                }, operation);
            int samples = measure ? 200 : 0;
            if (report.Epoch != _epoch || report.Operation != operation || report.Run != expected ||
                calendar.ReadRun() != expected || report.Queries.Length != samples || report.Bookmarks.Length != samples)
                throw new InvalidOperationException("Reconnected to a different operation or lost samples");
            recovery.Add(report.RestoreMs);
            if (measure)
            {
                Record("query", attempt - 1, report.Queries);
                Record("bookmark", attempt - 1, report.Bookmarks);
            }
        }
        Record("restore", 1, recovery.ToArray());
        const int bookmarks = 3 * (10 + 200); // Warm-up requests are real admissions too.
        if (_accepted.Count != bookmarks + 1 || _bookmarks.Count != bookmarks || _queries != bookmarks + 50 ||
            _duplicates != 50 || _conflicts != 50 ||
            _unknown != 50 || _stale != 50 || calendar.ReadRun() is not { Starts: 1, Finishes: 1 })
            throw new InvalidOperationException("Wrong number of admitted or rejected operations");
        Console.WriteLine($"PASS control reconnects={recovery.Count} duplicates={_duplicates} conflicts={_conflicts} unknown={_unknown} stale={_stale} bookmarks={_bookmarks.Count} starts=1 results=1");
    }

    private async Task HandshakeAsync(Stream pipe, CancellationToken ct)
    {
        if (await ProbeWire.ReadAsync<Hello>(pipe, ct) != new Hello(ProbeWire.Version, "control"))
            throw new InvalidDataException("Wrong control protocol");
        await ProbeWire.WriteAsync(pipe, new ControlHello(ProbeWire.Version, Environment.ProcessId, _epoch), ct);
    }

    private async Task<ControlReply> HandleAsync(ControlRequest request, CancellationToken owner)
    {
        var id = request.Operation;
        if (id == Guid.Empty) throw new InvalidDataException("Missing operation ID");
        if (request.Epoch != _epoch) { _stale++; return new(id, "stale"); }
        if (request.Action == "get")
        {
            if (_accepted.TryGetValue(id, out var found) && found.Action == "start")
            {
                _queries++;
                return new(id, "found", calendar.ReadRun());
            }
            _unknown++;
            return new(id, "unknown");
        }
        if (_accepted.TryGetValue(id, out var previous))
        {
            if (previous != request) { _conflicts++; return new(id, "conflict"); }
            if (previous.Action == "bookmark") return new(id, "marked", Index: _bookmarks[id]);
            _duplicates++;
            return new(id, "duplicate", calendar.ReadRun());
        }
        if (request.Action == "start" && request.Target == "isolated" && _execution == null)
        {
            _accepted.Add(id, request);
            _execution = calendar.TickAsync(replay: false, owner);
            var first = await Task.WhenAny(calendar.Started, _execution).WaitAsync(owner);
            await first;
            return new(id, "accepted", calendar.ReadRun());
        }
        if (request.Action == "bookmark" && _execution != null && request.Target == calendar.ReadRun().Batch)
        {
            _accepted.Add(id, request);
            _bookmarks.Add(id, _bookmarks.Count + 1);
            return new(id, "marked", Index: _bookmarks[id]);
        }
        throw new InvalidDataException("Unsupported test operation or target");
    }

    private static void Record(string kind, int round, double[] values)
    {
        if (values.Any(x => !double.IsFinite(x) || x < 0)) throw new InvalidDataException("Invalid timing");
        var sorted = values.Order().ToArray();
        double Rank(double p) => sorted[(int)Math.Ceiling(sorted.Length * p) - 1];
        Console.WriteLine("timing " + JsonSerializer.Serialize(new
        {
            kind, round, unit = "ms", count = values.Length, p50 = Rank(.50), p95 = Rank(.95), max = sorted[^1], values
        }));
    }
}
