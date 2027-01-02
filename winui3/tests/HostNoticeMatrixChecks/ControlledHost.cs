using System.Reflection;
using Yomori.Backend;
using Yomori.Backend.Windows;
using Yomori.Contracts;

// Only the plan and worker are simulated. Returning a completion releases the
// production RunOwner callback installed by HostState.Write("start").
internal sealed class Workers : ICalendar, IExecutor
{
    private readonly Dictionary<Work, TaskCompletionSource<Completion>> _pending = [];
    public long Revision => 0;
    internal Work[] Plans { get; private set; } = [];

    public IReadOnlyList<Work> Claim(string batch, string slot, long revision, bool automatic,
        DateTimeOffset now, string? channel, string? day, string? rule)
    {
        Plans = new[] { "", "east", "west" }.Select(id => new Work(batch, slot, Guid.NewGuid().ToString("N"),
            [new("fixture", 0, 0, "first", []), new("fixture", 0, 0, "second", []), new(null, 0, 1, "wait", [])],
            id, id == "" ? null : Guid.NewGuid().ToString("N"), id == "" ? null : Guid.NewGuid().ToString("N"))).ToArray();
        return Plans;
    }

    public void Bind(Work work) => _pending.Add(work, new(TaskCreationOptions.RunContinuationsAsynchronously));
    public Task AdvanceAsync(DateTimeOffset now, Action<string, long> due, Action<string> diagnostic) =>
        throw new NotSupportedException();
    public Task<Completion> ExecuteAsync(Work work, CancellationToken stop, Func<bool> scriptOnly, RunPause pause) =>
        _pending[work].Task.WaitAsync(stop);
    internal void Return(Work work, Completion result) => _pending[work].SetResult(result);
}

internal sealed class ControlledHost : IDisposable
{
    // Keep production visibility unchanged. Fail if the actual Host entry points move.
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Type State = Type.GetType("Yomori.Host.HostState, Yomori.Host", throwOnError: true)!;
    private readonly IDisposable _state;
    private readonly Func<Request, int, CancellationToken, bool, Task<Reply>> _dispatch;
    private readonly Workers _workers = new();
    private readonly WorkspaceConfiguration _config;
    private readonly LocalCalendar _calendar;
    internal Guid Epoch { get; }
    internal Inbox Inbox { get; }
    internal ExecutionLog Log { get; }
    internal Action DrainTasks { get; }
    private readonly Func<Work, Completion, Task> _finishAsync;
    internal int NoticeReads { get; private set; }

    internal ControlledHost(Workspace workspace)
    {
        // allowLocal admits the start command. No approved images, agent, desktop, graphics or tray.
        _state = (IDisposable)Activator.CreateInstance(State, Private, null,
            [workspace, true, TimeProvider.System, null, false, false, null, false], null)!;
        T Field<T>(string name) => (T)State.GetField(name, Private)!.GetValue(_state)!;
        T Bind<T>(string name) where T : Delegate => State.GetMethod(name, Private)!.CreateDelegate<T>(_state);
        Epoch = (Guid)State.GetProperty("Epoch", Private)!.GetValue(_state)!;
        _config = Field<WorkspaceConfiguration>("_config");
        _calendar = Field<LocalCalendar>("_calendar");
        Inbox = Field<Inbox>("_inbox");
        Log = Field<ExecutionLog>("_activity");
        DrainTasks = Bind<Action>("DrainTasks");
        _finishAsync = Bind<Func<Work, Completion, Task>>("FinishAsync");
        _dispatch = Bind<Func<Request, int, CancellationToken, bool, Task<Reply>>>("DispatchAsync");
        State.GetField("_owner", Private)!.SetValue(_state, new RunOwner(_workers, _workers, TimeProvider.System));
        if (_config.WizardPending) _config.CompleteWizard(DateTimeOffset.UtcNow);
    }

    internal Reply Send(Command command)
    {
        if (command.Method == "notices") NoticeReads++;
        var request = new Request(Guid.NewGuid(), Epoch, command);
        var result = _dispatch(request, Environment.ProcessId, default, false).WaitAsync(TimeSpan.FromSeconds(10))
            .GetAwaiter().GetResult();
        if (result.Id != request.Id || result.Position.Epoch != Epoch || result.Error != null)
            throw new InvalidOperationException($"{command.Method} {result.Error?.Stage} {result.Error?.Code}");
        return result;
    }

    internal void Configure(bool local, bool remote, bool channel, bool batch)
    {
        void Set(string key, bool value) => Send(new("profile", Guid.NewGuid(), _calendar.Revision, Target: key,
            Enabled: value, Version: _config.Version));
        Set("notify_local_task_done", local);
        Set("task-notices", remote);
        Set("channel-notices", channel);
        Send(new("settings", Guid.NewGuid(), 0, Enabled: batch));
        if ((_config.LocalTaskNotices, _config.TaskNotices, _config.ChannelNotices) != (local, remote, channel))
            throw new InvalidOperationException("profile switch mismatch");
    }

    internal (Guid Operation, Work[] Plans) Start()
    {
        var command = new Command("start", Guid.NewGuid(), _calendar.Revision, Target: "fixture", Version: _config.Version);
        var run = Send(command).Run!;
        if (run.State != "running" || run.Channels?.Length != 3 || _workers.Plans.Any(w => w.Batch != run.Batch))
            throw new InvalidOperationException("run identity");
        return (command.Operation, _workers.Plans);
    }

    internal async Task SettleAsync(Guid operation, Work work, Completion result, bool final)
    {
        _workers.Return(work, result);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lookup = new Command("operation", operation);
        Reply reply;
        while ((reply = Send(lookup)).Run!.Channels!.Single(c => c.Channel == work.Channel).State == "running")
            await Task.Delay(5, timeout.Token);
        var run = reply.Run!;
        if (run.Batch != work.Batch || run.State != (final ? "completed" : "running") ||
            run.Channels!.Single(c => c.Channel == work.Channel).State != result.State)
            throw new InvalidOperationException("wrong channel or batch settlement");
        // Inject the exact same return, including after the last channel has settled.
        await _finishAsync(work, result).WaitAsync(timeout.Token);
        if (Send(lookup).Position != reply.Position) throw new InvalidOperationException("repeated settlement");
    }

    public void Dispose() => _state.Dispose();
}
