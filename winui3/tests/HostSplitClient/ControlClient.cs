using System.Diagnostics;
using System.Text.Json;

internal static class ControlClient
{
    internal static async Task<int> RunAsync(Stream pipe, int pid, string scenario, Guid operation, CancellationToken ct)
    {
        await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "control"), ct);
        var hello = await ProbeWire.ReadAsync<ControlHello>(pipe, ct);
        if (hello.Version != ProbeWire.Version || hello.HostPid != pid || hello.Epoch == Guid.Empty || operation == Guid.Empty)
            throw new InvalidDataException("Invalid control handshake");
        long connected = Stopwatch.GetTimestamp();
        var start = new ControlRequest(hello.Epoch, operation, "start", "isolated");
        if (scenario == "lose-response")
        {
            // Only the test harness keeps the caller's ID across process restarts.
            Console.WriteLine(operation.ToString("N"));
            Console.Out.Flush();
            await ProbeWire.WriteAsync(pipe, start, ct);
            var first = new byte[1];
            return await pipe.ReadAsync(first, ct) == 0 ? 0 : 12;
        }

        var query = start with { Action = "get", Target = "" };
        var restored = await Exchange(query, "found");
        var run = restored.Run ?? throw new InvalidDataException("Lost the accepted operation");
        if (run.Starts != 1 || string.IsNullOrEmpty(run.Batch) || string.IsNullOrEmpty(run.Claim) ||
            run is not ({ Status: "dispatched", Finishes: 0 } or { Status: "completed", Finishes: 1 }))
            throw new InvalidDataException("Invalid recovered state");
        double restoreMs = Stopwatch.GetElapsedTime(connected).TotalMilliseconds;
        if ((await Exchange(start, "duplicate")).Run != run) throw new InvalidDataException("Duplicate changed run");
        await Exchange(start with { Target = "other" }, "conflict");
        await Exchange(query with { Operation = Guid.NewGuid() }, "unknown");
        await Exchange(start with { Epoch = Guid.NewGuid() }, "stale");

        var queries = new List<double>();
        var bookmarks = new List<double>();
        if (scenario == "measure")
        {
            int last = 0;
            for (int i = -10; i < 200; ++i)
            {
                long tick = Stopwatch.GetTimestamp();
                var state = await Exchange(query, "found");
                double readMs = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                if (state != restored) throw new InvalidDataException("State changed during query sampling");
                var mark = new ControlRequest(hello.Epoch, Guid.NewGuid(), "bookmark", run.Batch);
                tick = Stopwatch.GetTimestamp();
                var accepted = await Exchange(mark, "marked");
                double writeMs = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                if (accepted.Index <= 0 || (last > 0 && accepted.Index != last + 1))
                    throw new InvalidDataException("Invalid bookmark order");
                last = accepted.Index;
                if (i == -1 && await Exchange(mark, "marked") != accepted)
                    throw new InvalidDataException("Duplicate bookmark changed sequence");
                if (i >= 0) { queries.Add(readMs); bookmarks.Add(writeMs); }
            }
        }
        await ProbeWire.WriteAsync(pipe, query with { Action = "done" }, ct);
        Console.WriteLine(JsonSerializer.Serialize(new ControlReport(hello.Epoch, operation, run, restoreMs,
            queries.ToArray(), bookmarks.ToArray())));
        return 0;

        async Task<ControlReply> Exchange(ControlRequest request, string outcome)
        {
            await ProbeWire.WriteAsync(pipe, request, ct);
            var response = await ProbeWire.ReadAsync<ControlReply>(pipe, ct);
            if (response.Operation != request.Operation || response.Outcome != outcome ||
                (outcome is "unknown" or "conflict" or "stale" && response.Run != null))
                throw new InvalidDataException($"Unexpected {request.Action} response {response.Outcome}");
            return response;
        }
    }
}
