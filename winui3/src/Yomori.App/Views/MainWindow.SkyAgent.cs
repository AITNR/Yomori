using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Skydive;

namespace Yomori;

public sealed partial class MainWindow : ISkyDelegationHost
{
    private readonly Microsoft.UI.Xaml.DispatcherTimer _skyRetention = new() { Interval = TimeSpan.FromSeconds(1) };
    private SkyDelegation? _delegation;
    internal SkyDelegation Delegation => _delegation ??= new(this, () => Environment.TickCount64);
    private SkyAgentProgress? _external => Delegation.Active;
    private SkyDelegation.Choice? _externalChoice => Delegation.Selected;
    private string _externalText => Delegation.Text;
    private string _externalStrategy => Delegation.Strategy;
    private string _externalStop => Delegation.StopState;
    private bool _pausedLocally { get => Delegation.PausedLocally; set => Delegation.PausedLocally = value; }
    private bool ExternalCurrent => Delegation.Current;

    SkydiveConfig ISkyDelegationHost.Settings => VM.SkySettings;
    IEnumerable<string> ISkyDelegationHost.Channels => VM.SkyChannels.Where(c => c != null).Select(c => c.Id);
    CodexTarget? ISkyDelegationHost.Resolve(string channel)
    {
        var target = VM.CodexTargetFor(channel);
        if (target == null) FailureLog.Write(VM.AllInputLocked(channel) ? "sky.target-locked" : "sky.target-no-eligible-connection",
            correlation: channel, level: FailureLog.Level.Info, localOnly: true, coalesce: true);
        return target;
    }
    bool ISkyDelegationHost.Exiting => _exiting;
    bool ISkyDelegationHost.Occupied => _driveBusy || _driveStopping || DriveSession.Busy || DriveSession.Blocked ||
        DriveSession.HeaderOwns || DriveSession.Preview != null || OtherWork || DriveConflict;
    bool ISkyDelegationHost.Editing => DriveTargetFlyout.IsOpen || _headerDrive && !string.IsNullOrEmpty(DriveCommand.Text);
    bool ISkyDelegationHost.Stopping => _driveStopping;
    bool ISkyDelegationHost.Started => _driveTarget != null;
    SkyRunControl? ISkyDelegationHost.Control => _driveControl;
    void ISkyDelegationHost.Retain() => _skyRetention.Start();
    void ISkyDelegationHost.Post(Action action) => DispatcherQueue.TryEnqueue(() => action());
    void ISkyDelegationHost.Cancel(string reason) => CancelHeaderDrive(reason, SkyStopReason.External);

    async Task<List<CodexWindow>> ISkyDelegationHost.ListAsync(CodexTarget target, CancellationToken token)
    {
        try
        {
            var settings = VM.SkySettings;
            bool Allowed() => Delegation.Enabled && ReferenceEquals(settings, VM.SkySettings) &&
                !((ISkyDelegationHost)this).Occupied && target.Current && VM.CodexTargetFor(target.Channel) == target;
            await Task.Run(() => target.BindAsync(token), token);
            token.ThrowIfCancellationRequested();
            if (!Allowed()) return [];
            var rows = await DriveSession.ListAsync(target, token);
            token.ThrowIfCancellationRequested();
            if (!Allowed()) return [];
            var choices = SkyWindowChoices.Candidates(rows, true, includeDesktop: true).Where(w => w.Controlled &&
                SkyWindowChoices.Restriction(w, VM.IsSurfaceInputLocked(target.Channel)) == null).ToList();
            if (choices.Count == 0) FailureLog.Write("sky.target-no-foreground", correlation: target.Channel,
                level: FailureLog.Level.Info, localOnly: true, coalesce: true);
            return choices;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is CodexFailure or InvalidOperationException)
        {
            FailureLog.Write("sky.target-source-unavailable", correlation: target.Channel, code: error.HResult,
                level: FailureLog.Level.Info, localOnly: true, coalesce: true);
            return [];
        }
    }

    void ISkyDelegationHost.ConfirmLocally(string text)
    {
        if (!_headerDrive) { SetDriveHeader(true); SyncHeaderRunVisibility(); }
        DriveCommand.IsReadOnly = true;
        DriveCommand.Text = text;
        DriveTargetLabel.Text = "Agent 待确认";
        DriveMessage("外部 Agent 请求 · 请核对目标和文字，点击开始授权，F8 拒绝。尚未发送任务或视频。");
        RefreshDriveHeader();
    }

    private void ExpireAgentData()
    {
        if (Delegation.Expire()) _skyRetention.Stop();
    }

    private void FinishExternal(string state)
    {
        if (_external == null) return;
        Delegation.Finish(state, DriveSession.InputUncertain || DriveSession.Blocked);
        DriveCommand.Text = "";
        DriveCommand.IsReadOnly = false;
    }
}
