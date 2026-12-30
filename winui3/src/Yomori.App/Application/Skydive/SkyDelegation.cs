using Yomori.Domain.Skydive;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Skydive;

internal interface ISkyDelegationHost
{
    SkydiveConfig Settings { get; }
    IEnumerable<string> Channels { get; }
    CodexTarget? Resolve(string channel);
    Task<List<CodexWindow>> ListAsync(CodexTarget target, CancellationToken token);
    bool Exiting { get; }
    bool Occupied { get; }
    bool Editing { get; }
    bool Stopping { get; }
    bool Started { get; }
    SkyRunControl? Control { get; }
    void Retain();
    void ConfirmLocally(string text);
    void Cancel(string reason);
    void Post(Action action);
}

// Invoked on the owner thread. Only an explicit local gesture can start the media session.
internal sealed class SkyDelegation(ISkyDelegationHost host, Func<long> clock)
{
    internal sealed record Choice(string Caller, CodexWindow Window, SkydiveConfig Config, CancellationToken Listener);
    private readonly Dictionary<string, Choice> _choices = new();
    private readonly List<SkyAgentProgress> _history = [];
    private CancellationTokenRegistration _shutdown;
    private bool _listing;
    private CancellationTokenSource? _listingDeadline;
    private int _epoch;
    internal SkyAgentProgress? Active { get; private set; }
    internal Choice? Selected { get; private set; }
    internal string Text { get; private set; } = "";
    internal string Strategy { get; private set; } = "";
    internal string StopState { get; private set; } = "cancelled";
    internal bool PausedLocally { get; set; }
    internal bool Enabled => !host.Exiting && host.Settings is { } config &&
        ControlPolicy.ExternalAllowed(config.Enabled, config.ControlEnabled, config.ExternalEnabled);
    internal bool Current => Active == null || Enabled && Active.Fresh(clock()) && Selected is { } item &&
        !item.Listener.IsCancellationRequested && ReferenceEquals(item.Config, host.Settings) &&
        item.Window.Target.Current && (host.Started || !item.Window.ReferenceExpired);
    private bool Idle => Active == null && !host.Occupied;

    internal void Revoke()
    {
        ++_epoch;
        _listingDeadline?.Cancel();
        _choices.Clear();
        _history.Clear();
    }

    internal bool Expire()
    {
        long now = clock();
        _history.RemoveAll(x => x.Terminal && now - x.FinishedAt >= 120000);
        foreach (var key in _choices.Where(x => x.Value.Listener.IsCancellationRequested || x.Value.Window.ReferenceExpired ||
            !ReferenceEquals(x.Value.Config, host.Settings)).Select(x => x.Key).ToArray()) _choices.Remove(key);
        return _choices.Count == 0 && _history.Count == 0 && !_listing;
    }

    internal void Finish(string state, bool uncertain)
    {
        if (Active == null) return;
        Active.Finish(uncertain ? "uncertain" : state, clock());
        Active = null;
        _shutdown.Dispose();
        Selected = null;
        Text = Strategy = "";
        StopState = "cancelled";
    }

    private async Task<object?> TargetsAsync(string caller, CancellationToken lifetime)
    {
        if (!Idle || _listing || _choices.Count >= 96) return null;
        var epoch = _epoch;
        var config = host.Settings;
        var result = new List<object>();
        _listing = true;
        try
        {
            host.Retain();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _listingDeadline = deadline;
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            foreach (var channel in host.Channels.ToArray())
            {
                if (host.Resolve(channel) is not { } target) continue;
                var rows = await host.ListAsync(target, deadline.Token);
                if (epoch != _epoch || !Idle || !Enabled || deadline.IsCancellationRequested ||
                    !ReferenceEquals(config, host.Settings) || !target.Current || host.Resolve(channel) != target) return null;
                foreach (var window in rows)
                {
                    if (!window.Controlled || window.ReferenceExpired || window.Target != target) continue;
                    var key = Guid.NewGuid().ToString("N");
                    _choices.Add(key, new(caller, window, config, lifetime));
                    result.Add(new { channel, target = key, scope = window.Scope == SkyScope.Window ? "window" : "desktop",
                        expiresInMs = Math.Max(0, CodexWindow.ReferenceLifetimeMs - (clock() - window.ListedAt)) });
                    if (result.Count >= 32 || _choices.Count >= 96) return new { targets = result };
                }
            }
            return new { targets = result };
        }
        catch (OperationCanceledException) when (epoch != _epoch || lifetime.IsCancellationRequested) { return null; }
        finally { _listingDeadline = null; _listing = false; }
    }

    internal async Task<object?> ExecuteAsync(SkyAgentRequest request, CancellationToken lifetime)
    {
        if (!Enabled || lifetime.IsCancellationRequested) return null;
        long now = clock();
        Expire();
        if (request.Action == "status") return new { busy = !Idle, available = Idle, voice = false, fps = 8, maxSteps = 60 };
        if (request.Action == "targets") return await TargetsAsync(request.Caller, lifetime);
        if (request.Action == "start")
        {
            var existing = _history.FirstOrDefault(x => x.Current(lifetime) && x.Replay(request.Caller, request.Request));
            if (existing != null) return existing.Snapshot();
            if (!Idle || _history.Count >= 64 || host.Editing || !_choices.TryGetValue(request.Target, out var item) ||
                item.Caller != request.Caller || item.Listener != lifetime || !ReferenceEquals(item.Config, host.Settings)) return null;
            var w = item.Window;
            if (!w.Controlled || !w.Target.Current || w.ReferenceExpired || w.Target.Channel != request.Channel || host.Resolve(request.Channel) != w.Target ||
                request.Scope != (w.Scope == SkyScope.Window ? "window" : "desktop")) return null;
            _choices.Clear();
            PausedLocally = false;
            var accepted = Active = new SkyAgentProgress(request.Caller, request.Request, now, lifetime);
            _history.Add(accepted);
            Selected = item;
            Strategy = request.Strategy;
            Text = request.Text;
            _shutdown = lifetime.Register(() => host.Post(() =>
            {
                if (ReferenceEquals(Active, accepted)) host.Cancel("MCP 连接已关闭，本轮已撤销。");
            }));
            if (!ReferenceEquals(Active, accepted) || lifetime.IsCancellationRequested) return null;
            host.ConfirmLocally(Text);
            return accepted.Snapshot();
        }
        var run = _history.FirstOrDefault(x => x.Current(lifetime) && x.BelongsTo(request.Caller, request.Operation));
        if (run == null) return null;
        if (run.Terminal) return request.Action is "progress" or "result" or "stop" or "handoff" ? run.Snapshot() : null;
        if (!ReferenceEquals(run, Active) || Selected?.Listener != lifetime) return null;
        if (request.Action is "stop" or "handoff")
        {
            if (!host.Stopping) StopState = request.Action == "handoff" ? "handed_off" : "cancelled";
            host.Cancel("外部 Agent 已请求停止或交还，未确认操作不重放。");
            return run.Snapshot();
        }
        if (!Current || host.Stopping && request.Action is not ("progress" or "result")) return null;
        switch (request.Action)
        {
            case "progress" or "result": break;
            case "pause" when host.Control is { Connected: true } live: live.Pause(); break;
            case "resume" when !PausedLocally && host.Control is { CanResume: true } paused: paused.Resume(); break;
            case "instruct" when host.Control is { Connected: true } control && run.Queue(control, request.Request, request.Text): break;
            default: return null; // Rejections never extend the lease.
        }
        return run.Touch(now) ? run.Snapshot() : null;
    }
}
