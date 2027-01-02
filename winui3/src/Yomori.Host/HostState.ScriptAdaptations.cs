using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private readonly CancellationTokenSource _adaptationStop = new();
    private Task<string>? _adaptationTask;
    private ScriptAdaptationState _adaptations = new(ScriptAdaptationUpdates.IsConfigured, false, "", "", null, null);
    private long _adaptationDesktop;
    private long _adaptationStarted;
    private bool _adaptationNetworkHold;

    // ObserveFrontend records only snapshots. Recheck the paired process at the point of use.
    // An idle desktop refreshes its snapshot every 30 s. A stale PID is not a live attachment.
    private bool AdaptationDesktop(int peer, out long created)
    {
        created = 0;
        if (!_frontends.TryGetValue(peer, out var ui) || ui.Created is not long stamp || stamp <= 0 ||
            _clock.GetElapsedTime(ui.Observed) > TimeSpan.FromSeconds(45) || ReadFrontend(peer) != stamp) return false;
        created = stamp;
        return true;
    }

    private bool CanStartAdaptations => _adaptations.Configured && !_maintenance && !_blocked && !ShuttingDown &&
        !_repairOperation.HasValue && !ShutdownPending && !_autoExit.HasValue && !_adaptationStop.IsCancellationRequested;

    private void TickScriptAdaptations()
    {
        if (_adaptationTask != null) PublishAdaptations();
        if (!CanStartAdaptations) return;
        if (_adaptationNetworkHold && _config.ProxyRecoveryPending) return;
        _adaptationNetworkHold = false;
        var due = _clock.GetElapsedTime(_adaptationStarted) >= TimeSpan.FromDays(1);
        foreach (var (peer, ui) in _frontends)
        {
            if (!due && !(ui.Created > _adaptationDesktop)) continue;
            if (FirstUnresolved.HasValue) return;
            if (!AdaptationDesktop(peer, out var created)) continue;
            StartAdaptations(created, automatic: true);
            break;
        }
    }

    private void StartAdaptations(long created, bool automatic)
    {
        // Manual checks join a running check and do not postpone the daily timer.
        if (automatic || created > _adaptationDesktop)
        {
            _adaptationDesktop = Math.Max(created, _adaptationDesktop);
            _adaptationStarted = _clock.GetTimestamp();
        }
        if (_adaptationTask != null) return;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        try
        {
            _config.CheckCurrent();
            var check = ScriptAdaptationUpdates.CheckAsync(_config.WizardNetwork, correlation, _adaptationStop.Token);
            _adaptationNetworkHold = false;
            _adaptationTask = check.Result;
            _adaptations = _adaptations with { Checking = true, Correlation = check.Correlation, Message = "" };
        }
        catch (Exception error)
        {
            FailureLog.Write("script-adaptation.start", error, correlation);
            _adaptationNetworkHold = error is Yomori.Backend.Windows.ProxyRecoveryRequiredException;
            _adaptations = _adaptations with { Checking = false, Correlation = correlation,
                Message = _adaptationNetworkHold
                    ? $"更新代理尚未就绪，已暂停自动检查。请核对代理后手动重试。诊断编号 {correlation}。"
                    : $"脚本适配检查未启动，继续使用已加载的内容。诊断编号 {correlation}。" };
        }
        Changed("script-adaptations", null);
    }

    private void PublishAdaptations()
    {
        var message = "";
        if (_adaptationTask is { IsCompleted: true } finished)
        {
            _adaptationTask = null;
            if (finished.IsCompletedSuccessfully) message = finished.Result;
            else
            {
                FailureLog.Write("script-adaptation.finish", finished.Exception, _adaptations.Correlation);
                message = $"脚本适配检查未完成，继续使用已加载的内容。诊断编号 {_adaptations.Correlation}。";
            }
        }
        // Cache recovery can finish before either request. Publish each independent change promptly.
        var library = ScriptAdaptationUpdates.Installed;
        var icons = ScriptAdaptationUpdates.InstalledIcons;
        var state = _adaptations with
        {
            Checking = _adaptationTask != null, Message = message,
            Library = library == null ? null : new(library.Library.Rev, library.PayloadHash, library.Envelope.Length),
            Icons = icons == null ? null : new(icons.Revision, icons.PayloadHash, icons.Envelope.Length)
        };
        if (state == _adaptations) return;
        _adaptations = state;
        Changed("script-adaptations", null);
    }

    private Reply ScriptAdaptationRequest(Guid id, Command c, int peer)
    {
        if (!AdaptationDesktop(peer, out var created))
            return Failure(id, "denied", "adaptations", "仅允许已接入的配套桌面。", "请重新接入后台。");
        if (c.Method == "adaptation-check")
        {
            if (c != new Command("adaptation-check", Version: _config.Version))
                return Failure(id, "revision", "adaptations", "配置已改变。", "请刷新后重试。");
            if (!CanStartAdaptations || FirstUnresolved.HasValue) return Busy(id);
            StartAdaptations(created, automatic: false);
            return new(id, Position);
        }

        // Only serve immutable signed bytes already accepted by this Host, never a caller-selected file.
        var (asset, bytes) = c.Target switch
        {
            "library" when ScriptAdaptationUpdates.Installed is { } p =>
                (new ScriptAdaptationAsset(p.Library.Rev, p.PayloadHash, p.Envelope.Length), p.Envelope),
            "icons" when ScriptAdaptationUpdates.InstalledIcons is { } i =>
                (new ScriptAdaptationAsset(i.Revision, i.PayloadHash, i.Envelope.Length), i.Envelope),
            _ => (null, ReadOnlyMemory<byte>.Empty)
        };
        if (asset == null || asset.Length is <= 0 or > ScriptAdaptationPackage.MaxBytes ||
            c.Offset < 0 || c.Offset >= asset.Length || c.Offset % ScriptAdaptationPart.ChunkBytes != 0 ||
            c != new Command("adaptation-part", Target: c.Target, Name: asset.PayloadHash, Offset: c.Offset, Index: asset.Revision))
            return Failure(id, "stale", "adaptations", "适配内容或版本已变化。", "请重新读取快照。");
        var length = Math.Min(ScriptAdaptationPart.ChunkBytes, asset.Length - c.Offset);
        return new(id, Position, AdaptationPart: new(c.Target!, asset, c.Offset, bytes.Slice(c.Offset, length).ToArray()));
    }

    private void StopScriptAdaptations()
    {
        _adaptationStop.Cancel();
        _adaptationStop.Dispose();
    }
}
