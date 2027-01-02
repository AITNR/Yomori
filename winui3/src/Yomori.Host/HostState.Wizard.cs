using System.Diagnostics;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // Only the paired desktop that started this operation may poll, cancel, add an INI or finish.
    private sealed class WizardJob(Guid operation, int peer, long started, long revision, string version)
        : IProgress<RdpProgressInfo>
    {
        internal readonly Guid Operation = operation;
        internal readonly int Peer = peer;
        internal readonly long Started = started;
        internal readonly long Revision = revision;
        internal readonly string Version = version;
        internal readonly CancellationTokenSource Stop = new(TimeSpan.FromSeconds(25));
        internal volatile WizardProgress Progress = new(operation, "checking", "正在检查系统远程桌面组件…");
        internal RdpUnlockSnapshot? IniTarget;
        internal bool Submitted;
        internal long Finished;
        public void Report(RdpProgressInfo value)
        {
            // Service progress can include paths. Return just the bounded step counters.
            if (value.Step >= 0 && value.Total >= value.Step)
                Progress = new(Operation, "configuring", "正在配置本机远程桌面组件…", Step: value.Step, Total: value.Total);
        }
    }

    private WizardJob? _wizardJob;

    private static bool ValidWizardAction(ChannelAction a, bool apply)
    {
        if (a != new ChannelAction("wizard-setup", Supplement: a.Supplement)) return false;
        return a.Supplement is not { } s || s.Previous != Guid.Empty && s.Version is { Length: > 0 and <= 64 } &&
            (apply ? s.Ini is { Length: > 0 and <= 65536 } : s.Ini == null);
    }

    private bool WizardTargetValid(Command c, int peer, long started)
    {
        if (_config.UploadChoice == null || _window != null || _powerRequest != null || _readingReplay ||
            _connectionRequest != null || _surfaces.Count != 0) return false;
        if (c.ChannelAction?.Supplement is not { } s) return true;
        return _wizardJob is { Progress.State: "ini-required", IniTarget: { } target } job &&
            job.Peer == peer && job.Started == started && job.Operation == s.Previous &&
            job.Version == c.Version && job.Revision == c.Revision && target.TermsrvVersion == s.Version;
    }

    // The transport has already matched the user, session, integrity and paired build.
    // A Control acknowledgement accepts the calendar setting only. It cannot produce a
    // desktop setup receipt, change the machine, or apply to a Web peer.
    private static bool PairedControl(int peer)
    {
        if (peer <= 0) return false;
        try
        {
            using var owner = Process.GetProcessById(peer);
            var image = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "client", "Yomori.Control.exe"));
            return !owner.HasExited && string.Equals(owner.MainModule?.FileName, image, StringComparison.OrdinalIgnoreCase) &&
                !File.GetAttributes(image).HasFlag(FileAttributes.ReparsePoint);
        }
        catch { return false; }
    }

    private bool CanCompleteWizard(Command c, int peer)
    {
        if (c.Instance == Guid.Empty)
            return PairedControl(peer) && c == new Command("complete-wizard", c.Operation, c.Revision,
                Name: c.Name, Enabled: c.Enabled, Version: c.Version);
        if (_wizardJob is not { Progress.State: "ready" } job || !_config.WizardPending || _config.UploadChoice == null ||
            job.Operation != c.Instance || job.Peer != peer || job.Version != c.Version || job.Revision != c.Revision ||
            _clock.GetElapsedTime(job.Finished) > TimeSpan.FromMinutes(10) || !IsTaskEditorPeer(peer) ||
            c != new Command("complete-wizard", c.Operation, c.Revision, Name: c.Name, Enabled: true,
                Version: c.Version, Instance: job.Operation)) return false;
        try
        {
            using var owner = Process.GetProcessById(peer);
            return !owner.HasExited && owner.StartTime.ToFileTimeUtc() == job.Started;
        }
        catch { return false; }
    }

    private Reply WizardReply(Guid id, WizardJob job) => new(id, Position,
        ChannelDetails: new ChannelDetails([], Wizard: job.Progress));

    private Reply BeginWizard(Guid id, Command c, int peer, long started)
    {
        var supplement = c.ChannelAction!.Supplement;
        var previous = supplement == null ? null : _wizardJob?.IniTarget;
        var network = _config.WizardNetwork;
        var entry = new Entry(new Command("channel-apply", c.Operation, c.Revision, Target: "wizard-setup", Version: c.Version), "pending");
        Save(entry); // Never persist the submitted INI, ticket or raw diagnostic output.
        CancelAutoExit();
        var job = new WizardJob(c.Operation, peer, started, c.Revision, c.Version!);
        _repairOperation = c.Operation;
        _wizardJob = job;
        Changed("wizard-setup", null);
        // Do not hold the admission lock while Windows services start or stop. The reply
        // acknowledges acceptance only. Polls must see a terminal result before completion.
        _ = Task.Run(() => RunWizardAsync(job, entry, previous, supplement, network));
        return WizardReply(id, job);
    }

    private async Task<Reply> WizardControlAsync(Request request, int peer, CancellationToken wait)
    {
        var c = request.Command;
        Reply Denied() => Failure(request.Id, "stale", "wizard", "启动检查已失效。", "请重新核对后台和检查状态。");
        if (request.Id == Guid.Empty || c.Instance == Guid.Empty || !IsTaskEditorPeer(peer) ||
            c != new Command(c.Method, Instance: c.Instance)) return Denied();
        await _gate.WaitAsync(wait);
        try
        {
            if (request.Epoch != Epoch || _wizardJob is not { } job || job.Peer != peer || job.Operation != c.Instance)
                return Denied();
            using var owner = Process.GetProcessById(peer);
            if (owner.HasExited || owner.StartTime.ToFileTimeUtc() != job.Started) return Denied();
            if (_repairOperation == job.Operation)
            {
                if (c.Method == "wizard-cancel") job.Stop.Cancel();
                else job.Stop.CancelAfter(TimeSpan.FromSeconds(25)); // also expires if the UI disappears
            }
            return WizardReply(request.Id, job);
        }
        catch { return Denied(); }
        finally { _gate.Release(); }
    }

    private async Task RunWizardAsync(WizardJob job, Entry entry, RdpUnlockSnapshot? previous,
        WizardSupplement? supplement, UpdateNetworkSettings network)
    {
        var ct = job.Stop.Token;
        var cancelled = new WizardProgress(job.Operation, "cancelled", "已停止初始化。已执行的系统更改可能保留，请重新检测。");
        var uncertain = new WizardProgress(job.Operation, "uncertain", "无法确认系统更改结果。请先核对本机状态，勿重复提交。");
        WizardProgress result;
        try { result = await CheckWizardAsync(job, previous, supplement, network, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { result = cancelled; }
        catch
        {
            result = job.Submitted ? uncertain : new(job.Operation, "failed", "无法读取系统状态，请检查权限和组件完整性。");
        }
        await _gate.WaitAsync();
        try
        {
            if (ct.IsCancellationRequested && result != uncertain) result = cancelled;
            if (result != uncertain && (job.Version != _config.Version || job.Revision != _calendar.Revision || ShuttingDown))
                result = new(job.Operation, "failed", "后台或配置已变化，请重新检测。");
            if (result.State == "uncertain") Block();
            Save(entry with { State = result.State switch { "ready" => "completed", "uncertain" => "uncertain", _ => "rejected" },
                Revision = job.Revision, Error = result.State == "ready" ? null :
                    new Fault(result.State, "wizard", result.Message, "请从向导核对。", result.State == "uncertain") });
            job.Progress = result;
        }
        catch { job.Progress = uncertain; Block(); }
        finally
        {
            job.Finished = _clock.GetTimestamp();
            _repairOperation = null;
            job.Stop.Dispose();
            Changed("wizard-setup", null);
            _gate.Release();
        }
    }

    private static async Task<WizardProgress> CheckWizardAsync(WizardJob job, RdpUnlockSnapshot? previous,
        WizardSupplement? supplement, UpdateNetworkSettings network, CancellationToken ct)
    {
        var id = job.Operation;
        string correlation = id.ToString("N")[..12];
        ct.ThrowIfCancellationRequested();
        var integrity = RdpSystemIntegrity.Check(correlation);
        if (integrity.IsStripped) return new(id, "failed", "Windows 缺少远程桌面所需的系统组件，请修复后重试。");
        ct.ThrowIfCancellationRequested();
        var initial = RdpReadOnlyDetector.Detect(correlation);
        if (initial.AllPass) return new(id, "ready", "远程桌面本机检查已通过。");
        if (integrity.HasUnreadableSignal)
            return new(id, "failed", "无法核实远程桌面系统组件，未修改配置。请检查权限后重试。");
        if (supplement != null)
        {
            if (previous == null || !initial.MatchesIniTarget(previous) || initial.TermsrvVersion != supplement.Version)
                return new(id, "failed", "系统组件或版本已变化，未应用补充配置。");
            if (!RdpIniMerge.ValidateSubmitted(supplement.Ini!, initial.TermsrvVersion).Ok)
            {
                job.IniTarget = initial;
                return new(id, "ini-required", "提交的配置与当前系统版本不匹配，请核对后再提交。", initial.TermsrvVersion);
            }
        }
        ct.ThrowIfCancellationRequested();
        job.Submitted = true;
        var result = supplement != null && initial.WrapperState != RdpWrapperState.NotInstalled
            ? await RdpUnlockService.ApplyManualIniAsync(supplement.Ini!, job, ct, initial)
            : await RdpUnlockService.UnlockAsync(new RdpUnlockRequest
            {
                ManualIniText = supplement?.Ini ?? "", ExpectedIniTarget = previous,
                Acceleration = RdpAccelerationSettings.Disabled
            }, network, job, ct);
        ct.ThrowIfCancellationRequested();
        var final = RdpReadOnlyDetector.Detect(correlation);
        if (final.AllPass) return new(id, "ready", "已复查远程桌面本机状态。");
        if (final.TermsrvVersion.Length > 0 && (result.Steps.Any(s => s.Key == "ini-required") ||
            final.Items.Count >= 3 && final.Items.Take(3).All(p => p.Level == RdpProbeLevel.Pass)))
        {
            job.IniTarget = final;
            return new(id, "ini-required", "当前系统版本需要补充配置。", final.TermsrvVersion);
        }
        return new(id, "failed", "本机远程桌面复查未通过，请检查系统组件和远程桌面服务后重新确认。");
    }
}
