using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // One opportunity per Host epoch. Only the existing tick, under _gate, advances it.
    private long? _startupUpdateReady;
    private bool _startupUpdateConsumed;
    private Command? _startupUpdateRequest;

    private bool ReadyForStartupUpdate => !_config.WizardPending && !_maintenance && !ShutdownPending &&
        !_autoExit.HasValue && !_autoClosing.HasValue && _frontends.Any(pair =>
            pair.Value.Created is > 0 && _clock.GetElapsedTime(pair.Value.Observed) <= TimeSpan.FromSeconds(45) &&
            ReadFrontend(pair.Key) == pair.Value.Created) && !ExitBusy;

    private void TickStartupUpdates()
    {
        if (_startupUpdateConsumed && _startupUpdateRequest == null) return;
        try
        {
            if (_startupUpdateRequest is { } request)
            {
                if (_packages.Busy) return;
                _startupUpdateRequest = null;
                CompleteStartupUpdate(request);
                return;
            }

            // Start retains the last view even after Collect. Manual checks win the race,
            // and a script preview may still be awaiting confirmation after its worker exits.
            if (_packages.View != null || _config.Preferences.UpdateCheckMode == UpdateCheckModes.Off)
            {
                _startupUpdateConsumed = true;
                return;
            }
            if (!ReadyForStartupUpdate) { _startupUpdateReady = null; return; }
            _startupUpdateReady ??= _clock.GetTimestamp();
            if (_clock.GetElapsedTime(_startupUpdateReady.Value) < TimeSpan.FromSeconds(6)) return;

            // Consume before touching storage. An unresolved proxy change, cancellation or
            // rejected journal write must never become a once-per-second retry.
            _startupUpdateConsumed = true;
            using var pin = _config.PinCurrent();
            StartStartupUpdate(new("update-check", Guid.NewGuid(), _calendar.Revision,
                Enabled: true, Version: _config.Version));
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _startupUpdateConsumed = true;
            FailureLog.Write("workspace.startup-update-unavailable", level: FailureLog.Level.Warning, localOnly: true);
        }
    }

    private void StartStartupUpdate(Command request)
    {
        // Write persists the intent and WorkspacePackages.Start checks the current config
        // and snapshots Network before scheduling any work outside the gate.
        var reply = Write(Guid.NewGuid(), request, automatic: true);
        if (reply.Error == null && reply.Package is { Project: null } view && view.Operation == request.Operation)
            _startupUpdateRequest = request;
        else
            FailureLog.Write("workspace.startup-update-rejected", correlation: request.Operation.ToString("N"),
                level: FailureLog.Level.Warning, localOnly: true);
    }

    private void CompleteStartupUpdate(Command request)
    {
        // TickPackages has already saved this exact worker's terminal view and released it.
        if (request.Version != _config.Version || !_entries.TryGetValue(request.Operation, out var entry) ||
            entry.Intent != request || entry.State != "completed" || entry.Error != null ||
            entry.Package is not { Project: null, Version: { Length: > 0 } version, Installed: { Length: > 0 } current } view ||
            view.Operation != request.Operation || view != _packages.View) return;

        bool checkedUpdate = request.Method == "update-check" && view.Phase == "update-ready";
        bool downloaded = request.Method == "update-download" && view.Phase == "downloaded";
        if (!checkedUpdate && !downloaded) return;
        using var pin = _config.PinCurrent();
        var mode = _config.Preferences.UpdateCheckMode;
        if (mode == UpdateCheckModes.Off) return;
        var channel = _config.UpdateChannel;
        var body = $"{UpdateChannels.Label(channel)} {current} → {version}。" + (downloaded
            ? "安装包已下载。请在设置中打开更新目录，退出全部后手动安装。"
            : "请在设置中查看应用更新和下载状态。");
        _inbox.Center.UpsertUpdate(body, new(current, version, channel, null, "", "", ""));
        _inbox.Center.Flush();
        Changed("notices", null);

        // Only an explicit download preference may consume this check's validated preview.
        // Start also enforces the preview's identity, config digest and ten-minute lifetime.
        if (!checkedUpdate || mode != UpdateCheckModes.Download || !ReadyForStartupUpdate) return;
        StartStartupUpdate(new("update-download", Guid.NewGuid(), _calendar.Revision,
            Enabled: true, Version: request.Version, Instance: request.Operation));
    }
}
