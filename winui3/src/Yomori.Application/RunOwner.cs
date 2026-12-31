using Yomori.Domain.Runs;

namespace Yomori.Backend;

public sealed record Launch(string File, int TimeoutMinutes, int WaitSeconds, string Name);
public sealed record Work(string Batch, string Slot, string Claim, IReadOnlyList<Launch> Steps, string Channel, string? Generation, string? Command);
public sealed record Completion(string State, int? ExitCode, string? Reason);
public interface IExecutor
{
    Task<Completion> ExecuteAsync(Work work, CancellationToken stop);
}
public interface ICalendar
{
    long Revision { get; }
    Work Claim(string batch, string slot, long revision, bool automatic, DateTimeOffset now);
    void Bind(Work work);
    Task AdvanceAsync(DateTimeOffset now, Action<string, long> due, Action<string> diagnostic);
}
public interface INoticeSink
{
    void Completed(string batch, Completion result);
}

// Called only by the owner of the ordered command queue. Waiting for a process is never
// part of that queue. Only the matching session can publish its terminal result.
public sealed class RunOwner(ICalendar calendar, IExecutor executor, TimeProvider clock)
{
    private sealed record Session(Work Work, RunCommandRequest Command,
        RunHostSettlementLedger<RunCommandRequest, Completion> Ledger, CancellationTokenSource Stop);
    private Session? _current;
    public string? ActiveBatch => _current?.Work.Batch;
    public bool Stop(string batch)
    {
        if (_current is not { } session || session.Work.Batch != batch) return false;
        session.Stop.Cancel();
        return true;
    }
    public Work Start(string batch, string slot, long revision, bool automatic,
        Action<Work> beforeLaunch, Action<string, Completion> returnToOwner)
    {
        if (_current != null) throw new InvalidOperationException("已有运行中的批次。");
        var work = calendar.Claim(batch, slot, revision, automatic, clock.GetLocalNow());
        var command = new RunCommandRequest(batch, work.Channel, work.Generation ?? Guid.NewGuid().ToString("N"), work.Command, work.Generation != null, work.Steps.Count);
        var ledger = new RunHostSettlementLedger<RunCommandRequest, Completion>(batch);
        if (!ledger.TryRegister(command, command) || !ledger.TryReserveLaunch(command, work.Channel, command.SessionId, work.Command) ||
            ledger.TakeWriteDirective(command, work.Channel, command.SessionId, work.Command) == null)
            throw new InvalidOperationException("批次未取得派发许可。");
        beforeLaunch(work);
        calendar.Bind(work);
        var session = new Session(work, command, ledger, new CancellationTokenSource());
        _current = session;
        _ = Task.Run(async () =>
        {
            Completion result;
            try { result = await executor.ExecuteAsync(work, session.Stop.Token); }
            catch (OperationCanceledException) when (session.Stop.IsCancellationRequested) { result = new("stopped", null, null); }
            catch (Exception) { result = new("uncertain", null, "无法确认执行进程状态，请核对后再启动。"); }
            returnToOwner(batch, result);
        });
        return work;
    }
    public bool Settle(string batch, Completion result)
    {
        if (_current is not { } s || s.Work.Batch != batch ||
            !s.Ledger.TryAcceptHostResult(s.Command, result) || !s.Ledger.TryFinalize()) return false;
        _current = null;
        s.Stop.Dispose();
        return true;
    }
}
