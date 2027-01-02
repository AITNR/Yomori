using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Services;
using Mode = Yomori.Services.WorkspaceLiveMode;

internal static class Program
{
    private static int _checks, _id;
    private static long Utc => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static long Now => Environment.TickCount64;
    private static readonly CancellationTokenSource Limit = new(TimeSpan.FromSeconds(20));
    private static CancellationToken Token => Limit.Token;
    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new Exception($"check failed at {line}");
        _checks++;
    }
    private static async Task<T> Fails<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T ex) { _checks++; return ex; }
        throw new Exception($"expected {typeof(T).Name}");
    }
    private static SkydiveCommands.Ready Row(object action, long? at = null, string? id = null) =>
        new(id ?? $"item-{++_id}", JsonSerializer.SerializeToNode(action)!.AsObject(), at ?? Now);
    private static SkyCommandGroup Group(params SkydiveCommands.Ready[] actions) => new(++_id, _id, [.. actions]);
    private static object Key => new { type = "computer.key", keys = new[] { "a" }, ms = 20 };
    private static object Click(int count) => new { type = "computer.click", x = 20, y = 30, button = "left", count, modifiers = Array.Empty<string>(), ms = 20 };
    private static object Delta(int dx, int dy) => new { type = "computer.move_relative", dx, dy };

    private sealed class Run
    {
        private WorkspaceVideoFrame _returned;
        internal readonly WorkspaceLiveControl Control;
        internal readonly List<(Guid Id, ControlLiveRequest Request)> Sent = [];
        internal Func<ControlLiveResult, ControlLiveResult> Result = r => r;
        internal bool Active = true;
        internal Run(Mode mode = Mode.Absolute, bool external = true)
        {
            Control = new(mode, external, () => { if (!Active) throw new OperationCanceledException(); }, () => _returned, Send);
            Control.OpenAsync(Token).GetAwaiter().GetResult();
        }
        private Task<ControlLiveResult> Send(Guid id, ControlLiveRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(id != Guid.Empty && Sent.All(item => item.Id != id));
            Check(request.Sequence == _returned.Sequence && request.CapturedAtMs == _returned.CapturedAtMs);
            var batch = LiveWindowBatch.Read(request.Commands, request.Width, request.Height, request.Relative);
            Check(batch != null);
            Sent.Add((id, request));
            return Task.FromResult(Result(new(id, "delivered", true, true, batch!.Requested, request.Sequence + 10, request.Sequence + 11, "ok")));
        }
        internal Task<int> Dispatch(SkyCommandGroup group, Func<long, bool>? allowed = null, Func<bool>? voice = null,
            CancellationToken? ct = null) => Control.DispatchAsync(group, allowed ?? (_ => true), ct ?? Token, voice);
        internal void Publish(long? sequence = null, long? utc = null, int width = 800)
        {
            _returned = new(_returned.Version + 1, sequence ?? _returned.Sequence + 20, utc ?? Utc);
            Control.Sent(width, 600);
        }
        internal async Task<int> Complete(SkyCommandGroup group, bool delayed = false)
        {
            var task = Dispatch(group);
            if (task.IsFaulted) await task;
            Check(!task.IsCompleted && Control.AwaitingReleasedFrame);
            var before = Sent[^1].Request;
            // UTC advances while a pre-release or equal-QPC frame is buffered.
            if (delayed)
            {
                foreach (int delta in new[] { 9, 10 })
                {
                    await Task.Delay(20, Token);
                    Publish(before.Sequence + delta);
                    Check(!task.IsCompleted && Control.AwaitingReleasedFrame && Control.Confirmed == 0);
                }
            }
            await Task.Delay(20, Token);
            Publish();
            return await task;
        }
    }

    private static async Task ApprovalAndPipe()
    {
        Check(default(Mode) == Mode.Observe && WorkspaceLiveApproval.Confirmation(default) == "confirm-live-video");
        var desktop = new SkyInspection("Yomori.SessionDesktop", 800, 600);
        var window = desktop with { Program = "Example" };
        Check(WorkspaceLiveApproval.MatchesScope(true, desktop) && WorkspaceLiveApproval.MatchesScope(false, window));
        Check(!WorkspaceLiveApproval.MatchesScope(true, window) && !WorkspaceLiveApproval.MatchesScope(false, desktop));
        Check(!WorkspaceLiveApproval.MatchesScope(false, desktop with { Program = "yomori.sessiondesktop" }));
        Check(!WorkspaceLiveApproval.MatchesScope(false, window with { Program = "" }));
        Check(WorkspaceLiveApproval.Confirmation(Mode.Absolute) == "confirm-live-absolute" &&
            WorkspaceLiveApproval.Confirmation(Mode.Relative) == "confirm-live-relative");
        foreach (var strategy in new[] { "auto", "absolute", "relative", "bad" })
        {
            var instruction = new SkyInstruction(Guid.NewGuid(), Guid.NewGuid(), "test", strategy);
            Check(WorkspaceLiveApproval.Allowed(Mode.Observe, instruction));
            Check(WorkspaceLiveApproval.Allowed(Mode.Absolute, instruction) == (strategy is "auto" or "absolute"));
            Check(WorkspaceLiveApproval.Allowed(Mode.Relative, instruction) == (strategy is "auto" or "relative"));
        }
        await Fails<SkyRefusal>(() => new Run(Mode.Observe).Dispatch(Group(Row(Key))));
        var observer = new WorkspaceLiveObserver(() => { });
        observer.Sent(800, 600);
        await Fails<SkyRefusal>(() => observer.DispatchAsync(Group(Row(Key)), _ => true, Token));
        Check(observer.ObserveOnly && observer.Writes == 0);

        foreach (bool ack in new[] { false, true })
        {
            WorkspaceFrameReader.Acknowledge = ack;
            using var source = await WorkspaceLiveSource.ConnectAsync(new("", "", 1, 1, 5, 800, 600, "test", "generation"),
                Guid.NewGuid(), () => { }, Token);
            bool copied = false;
            var read = source.ReadVideoAsync(source.OpenVideoSlot(), (_, _) => copied = true, false, CodexIssue.FirstVideo,
                Token, true, false, 0, false, null);
            if (ack) await read;
            else await Fails<InvalidDataException>(() => read);
            Check(copied && source.FreshPreview == ack && source.ReturnedFrame.Sequence == (ack ? 10 : 0));
        }
    }

    private static async Task Groups()
    {
        var run = new Run();
        run.Publish();
        var first = Row(Click(5));
        var group = Group(first, Row(new { type = "computer.text", text = "sample" }), Row(Key), Row(new { type = "computer.release" }));
        int count = await run.Complete(group, true);
        Check(count == 1 && run.Control.Confirmed == 5 && run.Control.Dispatched == 1);
        group.Succeed(Now, Utc, count);
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(Key, first.Received))));
        count = await run.Complete(group);
        Check(count == 1 && run.Control.Confirmed == 6);
        group.Succeed(Now, Utc, count);
        count = await run.Complete(group);
        Check(count == 2 && run.Control.Confirmed == 7 && run.Control.Dispatched == 4);
        group.Succeed(Now, Utc, count);
        Check(group.Complete && run.Sent.Count == 3 && run.Sent.All(x => !x.Request.Commands.Contains("computer.")));
        Check(run.Sent[0].Request.Sequence < run.Sent[1].Request.Sequence && run.Sent[1].Request.Sequence < run.Sent[2].Request.Sequence);
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(Click(5), id: first.Id))));
        Check(run.Sent.Count == 3);

        var relative = new Run(Mode.Relative, false);
        relative.Publish();
        var mixed = Group(Row(Delta(240, -240)), Row(new { type = "computer.move", x = new { relative = 2 } }), Row(Key));
        for (int i = 0; i < 3; ++i)
        {
            Check(await relative.Complete(mixed) == 1);
            Check(relative.Sent[i].Request.Relative == (i != 2));
            mixed.Succeed(Now, Utc);
        }
        Check(mixed.Complete && relative.Control.Confirmed == 3);
        foreach (var invalid in new[] { Delta(241, 0), Delta(0, -241), Delta(0, 0), Click(1) })
            await Fails<SkyRefusal>(() => relative.Dispatch(Group(Row(invalid))));
        Check(relative.Sent.Count == 3);
        relative.Control.EndRound();
        Check(relative.Control.Confirmed == 0);

        var changed = new Run();
        changed.Publish();
        var suffix = Group(Row(Click(1)), Row(Key));
        suffix.Succeed(Now, Utc, await changed.Complete(suffix));
        await Task.Delay(20, Token);
        changed.Publish(width: 900);
        await Fails<SkyRefusal>(() => changed.Dispatch(suffix));
        Check(changed.Sent.Count == 1 && changed.Control.PartiallyExecuted(suffix));
    }

    private static async Task Gates()
    {
        var run = new Run();
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(Key))));
        run.Publish(utc: Utc - 1500);
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(Key))));
        run.Publish();
        await Fails<CodexFailure>(() => { run.Publish(sequence: 40); return Task.CompletedTask; });
        foreach (var invalid in new[] { Click(0), Click(6), Delta(1, 1) })
            await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(invalid))));
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(Key, Now - 5000))));
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(Key, Now + 5000))));
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(Key)), _ => false));
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(Key)), voice: () => false));
        using (var read = await run.Control.ReadAsync(Token))
        {
            var blocked = run.Dispatch(Group(Row(Key)));
            Check(!blocked.IsCompleted);
            run.Control.NoFrame();
            read.Dispose();
            await Fails<SkyRefusal>(() => blocked);
        }
        Check(run.Sent.Count == 0);
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Enumerable.Range(0, 13).Select(_ => Row(Click(5))).ToArray())));
        await Task.Delay(20, Token);
        run.Publish();
        var budget = Group(Enumerable.Range(0, 12).Select(_ => Row(Click(5))).ToArray());
        Check(await run.Complete(budget) == 12 && run.Control.AtLimit && run.Control.Confirmed == 60);
        run.Control.EndRound();
        await Fails<SkyRefusal>(() => run.Dispatch(Group(Row(Key))));
        Check(run.Sent.Count == 1);
        await run.Control.CloseAsync();
        await Fails<CodexFailure>(() => run.Dispatch(Group(Row(Key))));
        await Fails<SkyRefusal>(() => run.Control.OpenAsync(Token));
    }

    private static async Task Failures()
    {
        foreach (Func<ControlLiveResult, ControlLiveResult> corrupt in new Func<ControlLiveResult, ControlLiveResult>[] {
            r => r with { OperationId = Guid.NewGuid() }, r => r with { Released = false }, r => r with { Evidence = false },
            r => r with { FrameTicks = r.ReleaseTicks }, r => r with { ReleaseTicks = 0 }, r => r with { Completed = 0 },
            r => r with { Delivery = "unknown" }, _ => throw new IOException() })
        {
            var run = new Run { Result = corrupt };
            run.Publish();
            var group = Group(Row(Key));
            await Fails<CodexFailure>(() => run.Dispatch(group));
            await Fails<CodexFailure>(() => run.Dispatch(group));
            Check(run.Control.Unconfirmed && run.Sent.Count == 1 && run.Control.Confirmed == 0);
        }
        var partial = new Run { Result = r => r with { Delivery = "partial", Completed = 1 } };
        partial.Publish();
        var list = Group(Row(Key), Row(Key), Row(Key));
        await Fails<CodexFailure>(() => partial.Complete(list));
        Check(list.Interrupted && list.Complete && partial.Control.Dispatched == 1 && partial.Control.Confirmed == 0);
        var receipt = JsonNode.Parse(list.TakeReceipt())!["results"]!.AsArray();
        Check(receipt.Select(r => r!["s"]!.GetValue<string>()).SequenceEqual(new[] { "succeeded", "interrupted", "skipped" }));
        await Fails<CodexFailure>(() => partial.Dispatch(Group(Row(Key))));
        Check(partial.Sent.Count == 1);

        var rejected = new Run { Result = r => r with { Delivery = "rejected", Completed = 0, Evidence = false, ReleaseTicks = 0, FrameTicks = 0 } };
        rejected.Publish();
        await Fails<SkyRefusal>(() => rejected.Dispatch(Group(Row(Key))));
        Check(!rejected.Control.Unconfirmed && rejected.Control.Confirmed == 0);
        var revoked = new Run();
        revoked.Publish();
        revoked.Result = r => { revoked.Active = false; return r; };
        await Fails<OperationCanceledException>(() => revoked.Dispatch(Group(Row(Key))));
        Check(revoked.Sent.Count == 1 && revoked.Control.Unconfirmed);
        var cancelled = new Run();
        cancelled.Publish();
        using var stop = new CancellationTokenSource();
        var waiting = cancelled.Dispatch(Group(Row(Key)), ct: stop.Token);
        Check(cancelled.Control.AwaitingReleasedFrame);
        stop.Cancel();
        await Fails<OperationCanceledException>(() => waiting);
        Check(cancelled.Sent.Count == 1 && cancelled.Control.Confirmed == 0);
        var missing = new Run();
        missing.Publish();
        var timeout = await Fails<CodexFailure>(() => missing.Dispatch(Group(Row(Key))));
        Check(timeout.Issue == CodexIssue.InputEvidence && missing.Control.AwaitingReleasedFrame);
        await Fails<CodexFailure>(() => missing.Dispatch(Group(Row(Key))));
        Check(missing.Sent.Count == 1 && missing.Control.Confirmed == 0);
    }

    private static async Task Main()
    {
        await ApprovalAndPipe();
        await Groups();
        await Gates();
        await Failures();
        Console.WriteLine($"PASS workspace live control: {_checks} checks");
    }
}
