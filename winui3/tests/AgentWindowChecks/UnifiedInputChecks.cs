using System.Text.Json;
using Yomori.Services;

internal static class UnifiedInputChecks
{
    private static void Require(bool condition) { if (!condition) throw new InvalidOperationException("Unified input contract"); }
    internal static async Task RunAsync(AgentSessionServer server, FakeAgent agent, string generation, int epoch, CancellationToken ct)
    {
        using var schema = JsonDocument.Parse(McpInputBatch.Schema());
        Require(schema.RootElement.GetProperty("required").GetArrayLength() == 4 &&
            !schema.RootElement.GetProperty("properties").TryGetProperty("action", out _));
        const string id = "15aab416a26f493c85237204c92ff635";
        static McpInputBatch? Parse(string json)
        {
            using var d = JsonDocument.Parse(json);
            return McpInputBatch.Parse(d.RootElement);
        }
        string Args(string commands) => JsonSerializer.Serialize(new { channel_id = "test", target = new { scope = "desktop" },
            request_id = id, commands = JsonSerializer.Deserialize<JsonElement>(commands) });
        var raw = Args("""[{"type":"hold","keys":["w","d"]},{"type":"wait","ms":500},{"type":"release"}]""");
        var batch = Parse(raw)!;
        Require(batch != null && batch.Count == 3 && batch.Reference.Length == 0);
        Require(Parse("""{"channel":"a","action":"click","x":0,"y":0}""") == null);
        Require(Parse(raw.Replace("\"channel_id\":", "\"channel_id\":\"x\",\"channel_id\":")) == null);
        Require(Parse(raw.Replace("desktop", "window")) == null);
        Require(Parse(raw.Replace("\"desktop\"", "\"window\",\"window_ref\":\"" + new string('a', 32) + "\""))?.Scope == "window");
        foreach (var bad in new[] { "[]", """[{"type":"hold","keys":["w"]}]""", """[{"type":"click","x":1}]""",
            """[{"type":"wheel","delta":1}]""", """[{"type":"press","key":"x"}]""", """[{"type":"wait","ms":15001}]""",
            """[{"type":"wait","ms":8000},{"type":"wait","ms":8000}]""", """[{"type":"press","keys":["w"],"ms":6001}]""" })
            Require(Parse(Args(bad)) == null);
        var ledger = new InputRequests(); int calls = 0;
        Task<object> Send(string caller, string gen, CancellationToken listener) => ledger.OnceAsync(batch!, caller, listener, gen, epoch,
            () => Task.FromResult<object>(Interlocked.Increment(ref calls)), e => e);
        Require((int)await Send("a", generation, ct) == 1 && (int)await Send("a", generation, ct) == 1);
        Require(await Send("b", generation, ct) is string && await Send("a", "other", ct) is string && calls == 1);
        using var replaced = new CancellationTokenSource();
        Require(await Send("a", generation, replaced.Token) is string && calls == 1);
        var control = new UnifiedInputSession(server, generation, epoch, "desktop", "", ct);
        var opening = control.OpenAsync();
        var probe = agent.Expect("window_input_capabilities"); Require(probe.Text == "unified_input_v1");
        agent.Reply(probe, true, probe.Text);
        var open = agent.Expect("input_open_v1"); Require(open.Button == "desktop" && open.Key.Length == 32);
        agent.Reply(open, true, probe.Text); Require(await opening);
        var sending = control.ExecuteAsync(batch!.Commands, batch.Count);
        var payload = agent.Expect("input_batch_v1"); Require(payload.Key == open.Key && payload.Delta == 1 && payload.Text == batch.Commands);
        agent.Reply(payload, true, """{"statuses":["succeeded","succeeded","succeeded"],"held":0,"ticks":10,"serial":1,"dispatched":1,"first_us":1,"elapsed_us":500001}""");
        Require((await sending).Report is { Held: 0, Dispatched: 1, Statuses.Length: 3 });
        var ending = control.EndAsync(); var close = agent.Expect("input_end_v1"); Require(close.Key == open.Key);
        agent.Reply(close, true, "released"); Require(await ending);
        var idle = UnifiedInputSession.VerifyIdleAsync(server, generation, epoch);
        agent.Reply(agent.Expect("input_idle_v1"), true, "busy"); Require(!await idle);
        var verified = UnifiedInputSession.VerifyIdleAsync(server, generation, epoch);
        agent.Reply(agent.Expect("input_idle_v1"), true, "idle"); Require(await verified);
        Console.WriteLine("PASS unified input: canonical array, duplicate fences, ordered TCP batch and release");
    }
}
