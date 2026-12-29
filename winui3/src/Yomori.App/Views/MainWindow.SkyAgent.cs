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
    CodexTarget? ISkyDelegationHost.Resolve(string channel) => VM.CodexTargetFor(channel);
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
        var rows = await DriveSession.ListAsync(target, token);
        return DriveTargets(rows, true).Where(w => w.Controlled &&
            DriveRestriction(w, null, VM.IsSurfaceInputLocked(target.Channel)) == null).ToList();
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
