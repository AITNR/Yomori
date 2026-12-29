using Yomori.Models;
using Yomori.Services;

namespace Yomori;

public sealed partial class MainWindow
{
    // All mutations occur on the UI thread. Only the short-lived picker contains application metadata.
    private sealed record SkyChoice(string Caller, CodexWindow Window, SkydiveConfig Config, CancellationToken Listener);
    private readonly Dictionary<string, SkyChoice> _skyChoices = new();
    private readonly List<SkyAgentProgress> _skyHistory = [];
    private SkyAgentProgress? _external;
    private SkyChoice? _externalChoice;
    private string _externalText = "", _externalStrategy = "", _externalStop = "cancelled";
    private bool _listingSky, _pausedLocally;
    private int _skyAccessEpoch;
    private readonly Microsoft.UI.Xaml.DispatcherTimer _skyRetention = new() { Interval = TimeSpan.FromSeconds(1) };

    private void ExpireAgentData()
    {
        var now = Environment.TickCount64;
        _skyHistory.RemoveAll(x => x.Terminal && now - x.FinishedAt >= 120000);
        foreach (var key in _skyChoices.Where(x => x.Value.Listener.IsCancellationRequested || x.Value.Window.ReferenceExpired ||
            !ReferenceEquals(x.Value.Config, VM.Config.Skydive)).Select(x => x.Key).ToArray()) _skyChoices.Remove(key);
        if (_skyChoices.Count == 0 && _skyHistory.Count == 0 && !_listingSky) _skyRetention.Stop();
    }
    private CancellationTokenRegistration _skyShutdown;
    private bool ExternalAllowed => VM.Config.Skydive is { Enabled: true, ControlEnabled: true, ExternalEnabled: true } && !_exiting;
    private bool ExternalCurrent => _external == null || ExternalAllowed && _external.Fresh(Environment.TickCount64) &&
        _externalChoice is { } item && !item.Listener.IsCancellationRequested && ReferenceEquals(item.Config, VM.Config.Skydive) &&
        item.Window.Target.Current && (_driveTarget != null || !item.Window.ReferenceExpired);

    private void FinishExternal(string state)
    {
        if (_external == null) return;
        _external.Finish(DriveSession.InputUncertain || DriveSession.Blocked ? "uncertain" : state, Environment.TickCount64);
        _external = null;
        _skyShutdown.Dispose();
        _externalChoice = null;
        _externalText = _externalStrategy = "";
        _externalStop = "cancelled";
        DriveCommand.Text = "";
        DriveCommand.IsReadOnly = false;
    }

    private bool AgentIdle => !_driveBusy && !_driveStopping && !DriveSession.Busy && !DriveSession.Blocked &&
        !DriveSession.HeaderOwns && DriveSession.Preview == null && !OtherWork && !DriveConflict && _external == null;

    internal async Task<object?> SkyAgentAsync(SkyAgentRequest request, CancellationToken lifetime)
    {
        if (!ExternalAllowed || lifetime.IsCancellationRequested) return null;
        var now = Environment.TickCount64;
        ExpireAgentData();
        if (request.Action == "status") return new { busy = !AgentIdle, available = AgentIdle, voice = false, fps = 10, maxSteps = 60 };
        if (request.Action == "targets")
        {
            if (!AgentIdle || _listingSky || _skyChoices.Count >= 96) return null;
            var epoch = _skyAccessEpoch;
            var config = VM.Config.Skydive;
            var result = new List<object>();
            _listingSky = true;
            _skyRetention.Start();
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                foreach (var channel in VM.Config.Rdp.Channels.ToArray())
                {
                    if (channel == null || VM.CodexTargetFor(channel.Id) is not { } target) continue;
                    var rows = await Task.Run(() => WindowGpuCapture.ListAsync(target, deadline.Token), deadline.Token);
                    if (epoch != _skyAccessEpoch || !AgentIdle || !ExternalAllowed || lifetime.IsCancellationRequested || !ReferenceEquals(config, VM.Config.Skydive) ||
                        VM.CodexTargetFor(channel.Id) != target) return null;
                    foreach (var w in DriveTargets(rows, true))
                    {
                        if (!w.Controlled || w.ReferenceExpired || DriveRestriction(w, null, VM.IsSurfaceInputLocked(channel.Id)) != null) continue;
                        string key = Guid.NewGuid().ToString("N");
                        _skyChoices.Add(key, new(request.Caller, w, config, lifetime));
                        result.Add(new { channel = channel.Id, target = key, scope = w.Scope == SkyScope.Window ? "window" : "desktop",
                            expiresInMs = Math.Max(0, 27000 - (Environment.TickCount64 - w.ListedAt)) });
                        if (result.Count >= 32) return new { targets = result };
                    }
                }
                return new { targets = result };
            }
            finally { _listingSky = false; }
        }
        if (request.Action == "start")
        {
            var existing = _skyHistory.FirstOrDefault(x => x.Current(lifetime) && x.Replay(request.Caller, request.Request));
            if (existing != null) return existing.Snapshot();
            if (!AgentIdle || _skyHistory.Count >= 64 || DriveTargetFlyout.IsOpen ||
                _headerDrive && !string.IsNullOrEmpty(DriveCommand.Text) || !_skyChoices.TryGetValue(request.Target, out var item) ||
                item.Caller != request.Caller || item.Listener != lifetime || !ReferenceEquals(item.Config, VM.Config.Skydive)) return null;
            var w = item.Window;
            if (!w.Controlled || w.ReferenceExpired || w.Target.Channel != request.Channel || VM.CodexTargetFor(request.Channel) != w.Target ||
                request.Scope != (w.Scope == SkyScope.Window ? "window" : "desktop")) return null;
            _skyChoices.Clear();
            _pausedLocally = false;
            if (!_headerDrive) { SetDriveHeader(true); SyncHeaderRunVisibility(); }
            _external = new(request.Caller, request.Request, now, lifetime);
            _skyHistory.Add(_external);
            _externalChoice = item;
            var accepted = _external;
            _skyShutdown = lifetime.Register(() => DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(_external, accepted)) CancelHeaderDrive("MCP 连接已关闭，本轮已撤销。", SkyStopReason.External);
            }));
            _externalStrategy = request.Strategy;
            _externalText = request.Text;
            DriveCommand.IsReadOnly = true;
            DriveCommand.Text = request.Text;
            DriveTargetLabel.Text = "Agent 待确认";
            DriveMessage("外部 Agent 请求 · 请核对目标和文字，点击开始授权，F8 拒绝。尚未发送任务或视频。");
            RefreshDriveHeader();
            return _external.Snapshot();
        }
        var run = _skyHistory.FirstOrDefault(x => x.Current(lifetime) && x.BelongsTo(request.Caller, request.Operation));
        if (run == null) return null;
        if (run.Terminal) return request.Action is "progress" or "result" or "stop" or "handoff" ? run.Snapshot() : null;
        if (!ReferenceEquals(run, _external) || _externalChoice?.Listener != lifetime) return null;
        if (request.Action is "stop" or "handoff")
        {
            if (!_driveStopping) _externalStop = request.Action == "handoff" ? "handed_off" : "cancelled";
            CancelHeaderDrive("外部 Agent 已请求停止或交还，未确认操作不重放。", SkyStopReason.External);
            return run.Snapshot();
        }
        if (!ExternalCurrent || _driveStopping && request.Action is not ("progress" or "result")) return null;
        switch (request.Action)
        {
            case "progress" or "result": break;
            case "pause" when _driveControl is { Connected: true } live: live.Pause(); break;
            case "resume" when !_pausedLocally && _driveControl is { CanResume: true } paused: paused.Resume(); break;
            case "instruct" when _driveControl is { Connected: true } control && run.Queue(control, request.Request, request.Text): break;
            default: return null;
        }
        // Rejected requests are not heartbeats. In particular a rejected resume must
        // not let a caller keep a locally paused or unconfirmed run alive.
        return run.Touch(now) ? run.Snapshot() : null;
    }
}
