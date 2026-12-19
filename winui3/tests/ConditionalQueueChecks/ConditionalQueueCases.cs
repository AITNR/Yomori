using Yomori.Services;

internal static class ConditionalQueueCases
{
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    internal static void Run()
    {
        string[] configured = ["one", "two"];
        Check(ConditionalQueueScope.IsValid(null, configured), "legacy scope stays unchanged");
        Check(ConditionalQueueScope.IsValid("one", configured) && !ConditionalQueueScope.IsValid("One", configured),
            "new scope requires the exact configured ID");
        Check(!ConditionalQueueScope.IsValid("one", ["one", "ONE"]) && !ConditionalQueueScope.IsValid("unknown", configured),
            "ambiguous and unknown channels must not dispatch");
        Check(new string?[] { null, "", "one", "two", "one" }.Where(id => ConditionalQueueScope.Includes("one", id))
            .SequenceEqual(new[] { "one", "one" }), "others and local tasks stay out of the frozen plan");
        Check(ConditionalQueueScope.ValidGroup(["one", "two"]) && !ConditionalQueueScope.ValidGroup(["one", "ONE"]) &&
            !ConditionalQueueScope.ValidGroup(["one", "two", "three"]), "groups use exactly two distinct scopes");
        Check(ConditionalQueueScope.DistinctLiveSessions([10, 11]) && !ConditionalQueueScope.DistinctLiveSessions([10, 10])
            && !ConditionalQueueScope.DistinctLiveSessions([10, null]) && !ConditionalQueueScope.DistinctLiveSessions([10, 0]),
            "group prerequisites are two independently proven sessions");
        Check(ConditionalQueueScope.SupportsTaskKind(true, false)
            && ConditionalQueueScope.SupportsTaskKind(false, true)
            && !ConditionalQueueScope.SupportsTaskKind(false, false),
            "approved queues accept script and finish tasks only");
        var wire = ConditionalQueueScope.WireValue(new { executable = true, blocker = (string?)null, run_id = (string?)null });
        var omitNull = new System.Text.Json.JsonSerializerOptions {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        var encoded = System.Text.Json.JsonSerializer.Serialize(wire, omitNull);
        using var parsed = System.Text.Json.JsonDocument.Parse(encoded);
        Check(parsed.RootElement.GetProperty("blocker").ValueKind == System.Text.Json.JsonValueKind.Null
            && parsed.RootElement.GetProperty("run_id").ValueKind == System.Text.Json.JsonValueKind.Null,
            "ordinary MCP null omission must not break the conditional wire contract");

        var root = Path.Combine(Path.GetTempPath(), "yomori-conditional-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "receipts.json");
        try
        {
            var store = new ConditionalQueueJournal(path);
            var controller = store.Controller();
            Check(store.Cancel(controller, "early-stop", null, "owner") is { Terminal: true, NeverDispatched: true }, "cancel before start");
            Check(store.Reserve(controller, "early-stop", "approved", "owner", true) is
                ({ Status: "cancelled", RunId: null }, false), "tombstone must prevent start");
            Check(store.Reserve(controller, "changed", "old", "owner", false) is
                ({ Status: "conflict", NeverDispatched: true }, false), "changed scope must not run");
            var (first, created) = store.Reserve(controller, "same", "approved", "owner", true);
            Check(created && first is { Terminal: false, RunId: not null }, "reserve");
            var restarted = new ConditionalQueueJournal(path);
            Check(restarted.Controller() == controller && restarted.Read(controller, "same") == first, "durable binding");
            Check(restarted.Reserve(controller, "same", "approved", "restarted", true) == (first, false), "replayed start");
            Check(restarted.Reserve(controller, "same", "new", "restarted", true) == (null, false), "same ID different request");
            Check(restarted.Reserve(controller, "another", "approved", "restarted", true) is
                ({ Status: "conflict" }, false), "pending operation blocks a second process");
            Check(!restarted.Set(controller, "same", "restarted", r => r with { Status = "completed" }), "foreign writer");
            Check(!first!.MatchesRun("wrong-run") && first.MatchesRun(first.RunId), "receipt requires the expected run when supplied");
            Check(store.Cancel(controller, "same", "wrong-run", "owner") is null, "wrong run cannot cancel");
            Check(store.Set(controller, "same", "owner", r => r with { CommandId = "command1" }), "record before dispatch");
            Check(store.Cancel(controller, "same", first!.RunId, "owner") is { Terminal: false }, "cancel request is not proof");
            Check(store.Set(controller, "same", "owner", r => r with { Status = "cancelled" }), "confirmed terminal");
            Check(!restarted.IsPending() && restarted.Read(controller, "same") is { Terminal: true }, "persist release");
            Check(!store.Set(controller, "same", "owner", r => r with { Status = "completed" }), "terminal is immutable");
            Check(store.Read("replaced-controller", "same") is null && store.Cancel("replaced-controller", "same", null, "owner") is null,
                "controller mismatch");
            using (new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try { restarted.Controller(); throw new InvalidOperationException("store ignored process lock"); }
                catch (IOException) { }
            }
            Check(ConditionalQueueJournal.TerminalFromAgent("done", "") is null, "old split frame is not a terminal");
            Check(ConditionalQueueJournal.TerminalFromAgent("done", "cancelled") is null, "conflicting terminal is unknown");
            Check(ConditionalQueueJournal.TerminalFromAgent("stopped", "cancelled") == "cancelled", "bound stop");
            Check(ConditionalQueueJournal.TerminalFromAgent("done", "completed") == "completed", "bound completion");
            Check(ConditionalQueueJournal.TerminalFromAgent("error", "failed") == "failed", "bound error");
            var (rejected, reserved) = restarted.Reserve(controller, "busy-ack", "approved", "owner", true);
            Check(reserved && rejected is not null, "second operation is reserved after terminal");
            Check(store.Set(controller, "busy-ack", "owner", r => r with { CommandId = "bound-command" }), "bind command");
            Check(!store.Set(controller, "busy-ack", "owner", r => ConditionalQueueJournal.FromAck(r, "wrong", false)),
                  "wrong ACK cannot write terminal");
            Check(restarted.IsPending(), "missing ACK leaves guard");
            Check(restarted.Set(controller, "busy-ack", "owner", r => ConditionalQueueJournal.FromAck(r, "bound-command", false)),
                  "late same-command reject recorded once");
            Check(restarted.Read(controller, "busy-ack") is { Terminal: true, Status: "failed", NeverDispatched: true, Running: false }
                  && !new ConditionalQueueJournal(path).IsPending(), "reject releases only its durable reservation");
            Check(store.Reserve(controller, "prewrite", "approved", "owner", true) is (_, true), "reserve prewrite");
            Check(store.Set(controller, "prewrite", "owner", r => r with { CommandId = "prewrite-cmd" }), "bind prewrite");
            Check(!store.Set(controller, "prewrite", "owner", r => ConditionalQueueJournal.RecordNoWrite(r, "foreign")),
                  "no-write proof must belong to the original command");
            Check(store.IsPending() && ConditionalQueueJournal.RecordNoWrite(
                store.Read(controller, "prewrite")! with { Sent = true }, "prewrite-cmd") is null,
                "no-write proof cannot replace known send");
            Check(store.Set(controller, "prewrite", "owner", r => ConditionalQueueJournal.RecordNoWrite(r, "prewrite-cmd"))
                && restarted.Read(controller, "prewrite") is { Status: "failed", NeverDispatched: true }
                && !restarted.IsPending(), "deterministic no-write releases only this operation");
            ConditionalQueueJournal.GroupMember[] overlap =
                [new("prewrite", "approved"), new("overlap-never-created", "second")];
            Check(store.ReserveGroup(controller, overlap, "owner", true) == (null, false)
                && store.Read(controller, "overlap-never-created") is null, "overlapping operation does not partly reserve");
            ConditionalQueueJournal.GroupMember[] pair = [new("group-a", "group-digest-a"), new("group-b", "group-digest-b")];
            var (group, mayDispatch) = store.ReserveGroup(controller, pair, "owner", true);
            Check(mayDispatch && group is [{ RunId: not null }, { RunId: not null }] && group[0].RunId != group[1].RunId,
                "two independent run IDs are reserved in one write");
            var a = group![0];
            var b = group[1];
            var (replayed, repeatDispatch) = restarted.ReserveGroup(controller, pair, "restarted", true);
            Check(!repeatDispatch && replayed?.SequenceEqual(group) == true, "same group retry must not launch again");
            Check(store.ReserveGroup(controller, [pair[0], pair[1] with { Digest = "changed" }], "owner", true) ==
                (null, false), "changed group retry must not launch again");
            Check(store.Set(controller, a.OperationId, "owner", op => op with { CommandId = "cmd-a" })
                && store.Set(controller, b.OperationId, "owner", op => op with { CommandId = "cmd-b" }), "bind each command");
            Check(store.Cancel(controller, a.OperationId, b.RunId, "owner") is null, "the sibling run cannot cancel this command");
            Check(store.Cancel(controller, a.OperationId, a.RunId, "owner") is { Terminal: false }
                && store.Set(controller, a.OperationId, "owner", op => op with { Status = "cancelled" }), "complete only run A");
            Check(restarted.IsPending() && restarted.Read(controller, b.OperationId) is { Terminal: false, CommandId: "cmd-b" },
                "run B retains own command and pending guard");
            Check(store.Set(controller, b.OperationId, "owner", op => op with { Status = "completed" })
                && !restarted.IsPending(), "release guard only after both terminal");
            var (failedBoth, badDispatch) = store.ReserveGroup(controller,
                [new("stale-a", "stale-a"), new("stale-b", "stale-b")], "owner", false);
            Check(!badDispatch && failedBoth?.All(op => op.Terminal && op.NeverDispatched) == true,
                "cannot reserve or dispatch just one valid channel in a stale group");
            var old = store.Reserve(controller, "restart", "same-request", "owner", true).Record!;
            Check(store.Set(controller, old.OperationId, "owner", r => r with { Sent = true, Running = true,
                CommandId = "old-command", TaskReceipts = Enumerable.Range(1, 4).Select(i => new QueueTaskReceipt($"t{i}", null)).ToArray() }), "old owner dispatched");
            var pending = restarted.Pending().Single();
            Check(pending.LastDispatch == "agent_accepted" && pending.Binding is null &&
                restarted.Cancel(controller, pending.OperationId, pending.RunId, "new") is { Terminal: false }
                && !restarted.Reserve(controller, "blocked", "other", "new", true).Created, "restart cannot cancel or bypass old command");
            QueueOperation? Resolve(string ownerId = "new", string outcome = "outcome_unknown", bool safe = true,
                string? revision = null, string? runId = null) => restarted.ResolveStale(controller, old.OperationId,
                    runId ?? old.RunId!, ownerId, revision ?? pending.Revision, outcome, "terminal_evidence_lost",
                    ConditionalQueueJournal.Digest("evidence"), "channel", null, () => safe);
            Check(Resolve("owner") is null && Resolve(outcome: "completed") is null && Resolve(outcome: "interrupted") is null
                && Resolve(safe: false) is null && Resolve(revision: "stale") is null && Resolve(runId: "wrong") is null
                && store.IsPending(), "reject unsupported outcome, unsafe guard or stale identity");
            var originalBytes = File.ReadAllBytes(path);
            var checks = 0;
            try
            {
                restarted.ResolveStale(controller, old.OperationId, old.RunId!, "new", pending.Revision, "outcome_unknown",
                    "terminal_evidence_lost", ConditionalQueueJournal.Digest("evidence"), "channel", null, () => ++checks == 1);
                throw new InvalidOperationException("expired guard must abort atomic replace");
            }
            catch (IOException) { Check(checks == 2 && File.ReadAllBytes(path).SequenceEqual(originalBytes), "original store preserved"); }
            Check(Resolve() is { Terminal: true, Status: "outcome_unknown", Running: false, Sent: true, Owner: "owner",
                Audit: { WasRunning: true, Source: "human" }, TaskReceipts.Length: 4 } && !store.IsPending(), "audited unknown terminal");
            Check(Resolve() is null && !store.Set(controller, old.OperationId, "owner", r => r with { Status = "completed" })
                && !store.Reserve(controller, old.OperationId, "same-request", "new", true).Created
                && store.Reserve(controller, old.OperationId, "wrong", "new", true).Record is null, "no replay or late overwrite");
            for (int i = 0; i < 34; i++)
            {
                var next = store.Reserve(controller, $"next-{i}", "fresh", "new", true);
                Check(next.Created && store.Set(controller, next.Record!.OperationId, "new", r => r with
                    { Status = "failed", TaskReceipts = [new("missing", null, "skipped", 0, "script_not_found", "脚本不存在，已跳过", true)] }), "fresh request");
            }
            var retained = restarted.Read(controller, old.OperationId)!;
            var resolvedWire = ConditionalQueueScope.WireValue(retained.Public("another"));
            Check(retained.TaskReceipts?.Length == 4 && resolvedWire.GetProperty("dispatch_stage").GetString() == "manual_resolution"
                && resolvedWire.GetProperty("business_result").GetString() == "unknown" && resolvedWire.GetProperty("terminal").GetBoolean()
                && restarted.Read(controller, "next-33")!.TaskReceipts![0].reason_code == "script_not_found", "history survives trimming and restart");
            var (two, started) = store.ReserveGroup(controller, [new("left", "L"), new("right", "R")], "old", true);
            Check(started, "new pair reserved");
            foreach (var member in two!)
            {
                Check(store.ResolveStale(controller, member.OperationId, member.RunId!, "new", member.Revision,
                    "interrupted", "dispatch_interrupted", ConditionalQueueJournal.Digest("guard"), "channel", null, () => true)
                    is { Terminal: true, NeverDispatched: true }, "reserved-only interruption");
                Check(store.IsPending() == (member.OperationId == "left"), "remaining sibling still blocks");
            }
            Console.WriteLine("Conditional queue journal checks passed.");
        }
        finally
        {
            // These two files were created exclusively in a unique fixture directory.
            File.Delete(path);
            File.Delete(path + ".lock");
            Directory.Delete(root);
        }
    }
}
