using System.Collections.Concurrent;
using Yomori.Contracts;
using Yomori.ViewModels;

internal static class DraftVetoChecks
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
    private static TaskCompletionSource<Reply> Hold() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Reply Receipt(Snapshot view) => new(Guid.NewGuid(), view.Position);
    private static HostSession Open(Guid id, Fixture endpoint) => new(id, action => action(), _ => endpoint, TimeSpan.FromMinutes(1));

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        foreach (bool firstProof in new[] { false, true })
        foreach (bool powerFirst in new[] { false, true })
        foreach (bool distinct in new[] { false, true })
        {
            var id = Guid.NewGuid();
            var basis = Fixture.Initial() with { ShutdownBatch = "power", ShutdownSeconds = 1, AutoExitBatch = distinct ? "exit" : "power" };
            var endpoint = new Fixture(root, id) { View = basis };
            var gate = Hold();
            var power = Hold();
            var exit = Hold();
            var requests = new ConcurrentQueue<(Command Request, Guid Epoch)>();
            endpoint.Respond = (command, epoch, ct) =>
            {
                requests.Enqueue((command, epoch));
                return command.Method switch
                {
                    "confirm-idle" when !firstProof => endpoint.Default(command),
                    "confirm-idle" or "history" => gate.Task.WaitAsync(ct),
                    "cancel-shutdown" => power.Task.WaitAsync(ct),
                    "cancel-auto-exit" => exit.Task.WaitAsync(ct),
                    _ => throw new InvalidOperationException("Unexpected draft command")
                };
            };
            await using var session = Open(id, endpoint);
            Task blocked = session.StartAsync();
            if (!firstProof)
            {
                await blocked.WaitAsync(Limit);
                check(requests.Count == (distinct ? 2 : 1) && requests.All(r => r.Request.Method == "confirm-idle"),
                    "clean session confirms once per batch");
                blocked = session.QueryAsync(new("history"));
            }
            try
            {
                await UntilAsync(() => requests.Any(r => r.Request.Method == (firstProof ? "confirm-idle" : "history")));
                session.SetDraft("task", true);
                session.SetDraft("other", true);
                session.SetDraft("task", false);
                await UntilAsync(() => requests.Count(r => r.Request.Method.StartsWith("cancel-", StringComparison.Ordinal)) >= 2);
                var sent = requests.Where(r => r.Request.Method.StartsWith("cancel-", StringComparison.Ordinal)).ToArray();
                check(!blocked.IsCompleted && endpoint.Reads == 1 && sent.Length == 2 && sent.All(r => r.Epoch == basis.Position.Epoch) &&
                    sent.Any(r => r.Request == new Command("cancel-shutdown", Target: basis.ShutdownBatch)) &&
                    sent.Any(r => r.Request == new Command("cancel-auto-exit", Target: basis.AutoExitBatch)),
                    "both pinned vetoes start before the blocked request or either cancellation returns");
                (powerFirst ? power : exit).SetResult(Receipt(basis));
                if (!firstProof)
                {
                    await UntilAsync(() => session.Current is { } current && (powerFirst ? current.ShutdownBatch : current.AutoExitBatch) == null);
                    check(session.Current is { } remaining && (powerFirst ? remaining.AutoExitBatch : remaining.ShutdownBatch) != null,
                        "one successful veto does not clear the other plan");
                }
                (powerFirst ? exit : power).SetResult(Receipt(basis));
                gate.SetResult(Receipt(basis));
                await blocked.WaitAsync(Limit);
                await UntilAsync(() => session.Current is { ShutdownBatch: null, ShutdownSeconds: 0, AutoExitBatch: null });
                check(session.HasDrafts && session.Connected && session.Current?.Position == basis.Position &&
                    !session.Status.Contains("未确认") && requests.Count(r => r.Request.Method == "confirm-idle") == (firstProof || !distinct ? 1 : 2) &&
                    requests.Count(r => r.Request.Method.StartsWith("cancel-", StringComparison.Ordinal)) == 2,
                    "late proof cannot restore plans, send another proof, duplicate vetoes or advance cursor");
            }
            finally
            {
                gate.TrySetResult(Receipt(basis));
                power.TrySetResult(Receipt(basis));
                exit.TrySetResult(Receipt(basis));
            }
        }

        foreach (string failure in new[] { "stale", "denied", "lost", "epoch", "rewind", "timeout" })
        {
            var id = Guid.NewGuid();
            var basis = Fixture.Initial() with { ShutdownBatch = "one", ShutdownSeconds = 1 };
            var endpoint = new Fixture(root, id) { View = basis };
            var delayed = Hold();
            endpoint.Respond = (command, _, _) => command.Method != "cancel-shutdown" ? endpoint.Default(command) : failure switch
            {
                "epoch" => Task.FromResult(Receipt(Fixture.Initial())),
                "rewind" => Task.FromResult(Receipt(basis) with { Position = basis.Position with { Sequence = 0 } }),
                "lost" => Task.FromException<Reply>(new IOException()),
                "timeout" => delayed.Task,
                _ => endpoint.Default(command, new(failure, "shutdown", "failed", "verify"))
            };
            await using var session = Open(id, endpoint);
            await session.StartAsync();
            session.SetDraft("task", true);
            await UntilAsync(() => session.Status.Contains("取消关机未确认"));
            delayed.TrySetResult(Receipt(basis));
            check(session.Current?.ShutdownBatch == "one" && !session.Status.Contains("已取消"), "untrusted receipt leaves plan visible");
            if (failure == "timeout")
            {
                session.SetDraft("task", false);
                await session.RefreshAsync();
                check(endpoint.Calls.Count(c => c == "cancel-shutdown") == 1, "clean refresh does not resend a lost veto");
                endpoint.Respond = null;
                session.SetDraft("task", true);
                await UntilAsync(() => session.Current?.ShutdownBatch == null);
                check(endpoint.Calls.Count(c => c == "cancel-shutdown") == 2 && session.Status.Contains("已取消本次关机"),
                    "a new draft after fresh idle proof has its own bounded veto");
                continue;
            }
            endpoint.View = basis with { ShutdownBatch = null, ShutdownSeconds = 0 };
            await session.RefreshAsync();
            check(session.Current?.ShutdownBatch == null && session.Status.Contains("可能已提交") && !session.Status.Contains("已取消") &&
                endpoint.Calls.Count(c => c == "cancel-shutdown") == 1, "empty projection is not a successful power veto");
        }

        foreach (string change in new[] { "batch", "epoch", "reconnect" })
        {
            var id = Guid.NewGuid();
            var basis = Fixture.Initial() with { AutoExitBatch = "old" };
            var endpoint = new Fixture(root, id) { View = basis };
            var old = Hold();
            endpoint.Respond = (c, _, _) => c.Method == "cancel-auto-exit" ? old.Task : endpoint.Default(c);
            await using var session = Open(id, endpoint);
            await session.StartAsync();
            session.SetDraft("task", true);
            await UntilAsync(() => endpoint.Calls.Contains("cancel-auto-exit"));
            session.SetDraft("task", false);
            if (change == "reconnect")
            {
                endpoint.FailRead = true;
                try { await session.RefreshAsync(); throw new Exception("Expected failed read"); }
                catch (IOException) { }
                check(!session.Connected && session.Status.Contains("取消自动退出未确认"), "disconnect warns before reconnect");
                endpoint.FailRead = false;
            }
            var next = change switch
            {
                "batch" => basis with { AutoExitBatch = "new" },
                "epoch" => Fixture.Initial() with { AutoExitBatch = "old" },
                _ => basis
            };
            endpoint.View = next;
            await session.RefreshAsync();
            old.SetResult(Receipt(basis));
            await session.RefreshAsync();
            check(session.Current?.AutoExitBatch == next.AutoExitBatch && session.Current?.Position.Epoch == next.Position.Epoch &&
                !session.Status.Contains("已取消") && endpoint.Calls.Count(c => c == "cancel-auto-exit") == 1,
                "retired receipt cannot change a replacement or replay on reconnect");
        }
    }
}
