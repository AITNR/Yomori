using System.ComponentModel;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal enum SpecialSettingKey
    {
        LowChromaAvc444, AutoReturnToControllerSession, UuSessionFix, ChannelPasswordNeverExpires,
        Telemetry, DeveloperMode, EmbeddedRdpFps,
    }

    internal readonly record struct SpecialSettingSnapshot(bool Value, long Revision, string RequestId, bool Busy, string Status);
    internal readonly record struct SpecialSettingCommand(SpecialSettingKey Key, bool Value, long ExpectedRevision, string RequestId);
    internal readonly record struct SpecialSettingResult(bool Saved, bool Applied, bool RolledBack, bool SystemAligned,
        SpecialSettingSnapshot Snapshot, string Error);

    private readonly object _specialSettingsGate = new();
    private readonly long[] _specialRevisions = new long[Enum.GetValues<SpecialSettingKey>().Length];
    private readonly string[] _specialRequests = Enumerable.Repeat("", Enum.GetValues<SpecialSettingKey>().Length).ToArray();
    private readonly bool[] _specialBusy = new bool[Enum.GetValues<SpecialSettingKey>().Length];
    private string _specialUuStatus = "";
    private bool _specialWatchAttached;
    internal event Action? SpecialSettingsChanged;
    private event Action? EmbeddedRdpFpsChangedHandlers;
    internal event Action EmbeddedRdpFpsChanged
    {
        add { EnsureSpecialSettingsWatch(); EmbeddedRdpFpsChangedHandlers += value; }
        remove { EmbeddedRdpFpsChangedHandlers -= value; }
    }

    internal bool EmbeddedRdpFpsEnabled => Config.ShowEmbeddedRdpFps;

    private bool ReadSpecialSetting(SpecialSettingKey key) => key switch
    {
        SpecialSettingKey.LowChromaAvc444 => RdpSettings.LowChromaAvc444,
        SpecialSettingKey.AutoReturnToControllerSession => RdpSettings.AutoReturnToControllerSession,
        SpecialSettingKey.UuSessionFix => RdpSettings.UuSessionFixEnabled,
        SpecialSettingKey.ChannelPasswordNeverExpires => RdpSettings.ChannelPasswordNeverExpires,
        SpecialSettingKey.Telemetry => Config.TelemetryUploadEnabled,
        SpecialSettingKey.DeveloperMode => Config.DeveloperMode,
        SpecialSettingKey.EmbeddedRdpFps => Config.ShowEmbeddedRdpFps,
        _ => throw new ArgumentOutOfRangeException(nameof(key)),
    };

    private SpecialSettingSnapshot ReadSpecialSnapshotLocked(SpecialSettingKey key)
    {
        var i = (int)key;
        return new(ReadSpecialSetting(key), _specialRevisions[i], _specialRequests[i], _specialBusy[i],
            key == SpecialSettingKey.Telemetry ? Config.TelemetryScriptLogStatus :
            key == SpecialSettingKey.UuSessionFix ? _specialUuStatus : "");
    }

    internal SpecialSettingSnapshot CaptureSpecialSetting(SpecialSettingKey key)
    {
        EnsureSpecialSettingsWatch();
        lock (_specialSettingsGate) return ReadSpecialSnapshotLocked(key);
    }

    private void EnsureSpecialSettingsWatch()
    {
        lock (_specialSettingsGate)
        {
            if (_specialWatchAttached) return;
            _specialWatchAttached = true;
            Config.PropertyChanged += OnSpecialConfigChanged;
            RdpSettings.PropertyChanged += OnSpecialConfigChanged;
        }
    }

    private void OnSpecialConfigChanged(object? sender, PropertyChangedEventArgs args)
    {
        SpecialSettingKey? key = ReferenceEquals(sender, Config) ? args.PropertyName switch
        {
            nameof(AppConfig.TelemetryUploadChoice) => SpecialSettingKey.Telemetry,
            nameof(AppConfig.DeveloperMode) => SpecialSettingKey.DeveloperMode,
            nameof(AppConfig.ShowEmbeddedRdpFps) => SpecialSettingKey.EmbeddedRdpFps,
            _ => null,
        } : ReferenceEquals(sender, RdpSettings) ? args.PropertyName switch
        {
            nameof(RdpConfig.LowChromaAvc444) => SpecialSettingKey.LowChromaAvc444,
            nameof(RdpConfig.AutoReturnToControllerSession) => SpecialSettingKey.AutoReturnToControllerSession,
            nameof(RdpConfig.UuSessionFixEnabled) => SpecialSettingKey.UuSessionFix,
            nameof(RdpConfig.ChannelPasswordNeverExpires) => SpecialSettingKey.ChannelPasswordNeverExpires,
            _ => null,
        } : null;
        if (key is { } changed)
        {
            lock (_specialSettingsGate)
            {
                var index = (int)changed;
                _specialRevisions[index]++;
                if (!_specialBusy[index]) _specialRequests[index] = "";
                if (changed == SpecialSettingKey.UuSessionFix && !_specialBusy[index]) _specialUuStatus = "";
            }
            NotifySpecialSettings();
            if (changed == SpecialSettingKey.EmbeddedRdpFps)
                Post(() => EmbeddedRdpFpsChangedHandlers?.Invoke());
        }
        else if (ReferenceEquals(sender, Config) && args.PropertyName == nameof(AppConfig.TelemetryScriptLogStatus))
            NotifySpecialSettings();
    }

    private void NotifySpecialSettings() => Post(() => SpecialSettingsChanged?.Invoke());

    private bool IsCurrentSpecialCommand(SpecialSettingCommand command, long revision)
    {
        lock (_specialSettingsGate)
        {
            var index = (int)command.Key;
            return _specialBusy[index] && _specialRequests[index] == command.RequestId &&
                _specialRevisions[index] == revision && !_applyingConfig;
        }
    }

    internal async Task<SpecialSettingResult> ApplySpecialSettingAsync(SpecialSettingCommand command)
    {
        EnsureSpecialSettingsWatch();
        if (!Enum.IsDefined(command.Key))
            return new(false, false, false, true, default, "未知设置项。");
        var index = (int)command.Key;
        SpecialSettingSnapshot before;
        long ownedRevision;
        lock (_specialSettingsGate)
        {
            before = ReadSpecialSnapshotLocked(command.Key);
            if (string.IsNullOrWhiteSpace(command.RequestId) || before.Busy ||
                before.Revision != command.ExpectedRevision || _applyingConfig)
                return new(false, false, false, true, before, "设置已变化或正在处理，请按最新状态重试。");
            if (before.Value == command.Value)
                return new(true, true, false, true, before, "");
            _specialBusy[index] = true;
            _specialRequests[index] = command.RequestId;
            ownedRevision = ++_specialRevisions[index];
            if (command.Key == SpecialSettingKey.UuSessionFix) _specialUuStatus = "";
        }
        NotifySpecialSettings();
        bool saved = false, applied = false, rolledBack = false, aligned = true;
        string error = "";
        try
        {
            switch (command.Key)
            {
                case SpecialSettingKey.ChannelPasswordNeverExpires:
                    var policy = await ApplyChannelPasswordPolicyToggleAsync(command.Value, command.RequestId,
                        () => IsCurrentSpecialCommand(command, ownedRevision)).ConfigureAwait(false);
                    (saved, applied, rolledBack, aligned, error) = (policy.Saved, policy.AllOk,
                        policy.RolledBack, policy.SystemAligned, policy.Error);
                    break;
                case SpecialSettingKey.UuSessionFix:
                    (saved, applied, rolledBack, error) = await ApplySpecialUuAsync(command, before.Value).ConfigureAwait(false);
                    break;
                case SpecialSettingKey.Telemetry:
                    // Preserve the explicit opt-in/opt-out and runtime Start/Stop semantics.
                    saved = TrySetTelemetryUpload(command.Value, uploadOnStartup: false, command.RequestId);
                    // Start may be suppressed, deferred behind shutdown, or fail internally.
                    // Persisted consent is not evidence that an upload service actually started.
                    applied = saved && (command.Value ? TelemetryService.Current is not null : TelemetryService.Current is null);
                    if (saved && !applied)
                        error = command.Value ? "上报设置已保存，服务未立即启动；请查看当前运行状态。" :
                            "上报关闭设置已保存，但服务停止状态尚未确认。";
                    break;
                case SpecialSettingKey.AutoReturnToControllerSession:
                    saved = TrySaveAutoReturnToControllerSession(command.Value, command.RequestId);
                    if (saved)
                    {
                        if (!command.Value) SuppressControllerSessionReturn();
                        AppendLog(command.Value
                            ? "已开启「连接本机通道后自动切回主控会话」：本机内嵌通道连上后，控制台会切回本程序所在会话。"
                            : "已关闭「连接本机通道后自动切回主控会话」：之后不再自动切换桌面归属。");
                    }
                    applied = saved;
                    break;
                case SpecialSettingKey.LowChromaAvc444:
                    saved = TrySaveLowChromaAvc444(command.Value, command.RequestId);
                    if (saved) AppendLog(command.Value
                        ? "已打开 AVC444 低色度模式（下次连接生效）：客户端只解主流并直接转 BGRA，彩色细边可能变软。"
                        : "已关闭 AVC444 低色度模式（下次连接生效）：恢复完整 AVC444 4:4:4 解码。");
                    applied = saved;
                    break;
                case SpecialSettingKey.DeveloperMode:
                    saved = TrySaveDeveloperMode(command.Value, command.RequestId);
                    if (saved) AppendLog(command.Value
                        ? "已打开开发者模式：运行日志页开始显示带 embed 标签的内嵌画面诊断日志。"
                        : "已关闭开发者模式：运行日志页不再显示带 embed 标签的内嵌画面诊断日志（日志文件里仍完整保留）。");
                    applied = saved;
                    break;
                case SpecialSettingKey.EmbeddedRdpFps:
                    saved = TrySaveShowEmbeddedRdpFps(command.Value, command.RequestId);
                    applied = saved;
                    break;
            }
            if (!saved && error.Length == 0) error = "设置未能保存，请以当前值为准。";
        }
        catch (Exception exception)
        {
            FailureLog.Write("settings.special-command", exception, command.RequestId);
            if (command.Key == SpecialSettingKey.ChannelPasswordNeverExpires) aligned = false;
            error = "设置操作未完成，请以实际状态为准。";
        }
        finally
        {
            lock (_specialSettingsGate)
            {
                if (_specialRequests[index] == command.RequestId)
                {
                    _specialBusy[index] = false;
                    _specialRevisions[index]++;
                }
            }
            NotifySpecialSettings();
        }
        return new(saved, applied, rolledBack, aligned, CaptureSpecialSetting(command.Key), error);
    }

    private async Task<(bool Saved, bool Applied, bool RolledBack, string Error)> ApplySpecialUuAsync(
        SpecialSettingCommand command, bool previous)
    {
        if (!TrySaveUuSessionFix(command.Value, command.RequestId, out _))
            return (false, false, false, "未能保存会话修正开关。");
        var revision = CaptureSpecialSetting(command.Key).Revision;
        if (!command.Value)
        {
            SetSpecialUuStatus(command, revision, "已关闭：不再自动应用。已生效的修正会在 UU 服务重启后失效。");
            return (true, true, false, "");
        }
        SetSpecialUuStatus(command, revision, "已开启：正在装载修正…");
        bool applied = false, deferred = false;
        string detail;
        try
        {
            var result = await ApplyUuSessionFixHookAsync(command.RequestId).ConfigureAwait(false);
            applied = result.IsSuccess;
            deferred = result.Outcome == UuFixOutcome.ServiceNotRunning;
            detail = result.Detail;
            if (!applied) FailureLog.Write("settings.uu-fix-load-failed", correlation: command.RequestId, code: (int)result.Outcome);
        }
        catch (Exception exception)
        {
            FailureLog.Write("settings.uu-fix-load-error", exception, command.RequestId);
            detail = exception.Message.Length == 0 ? exception.GetType().Name : exception.Message;
        }
        AppendLog("[UU 修复] " + detail);
        if (!IsCurrentSpecialCommand(command, revision))
            return (true, false, false, "会话修正设置已变化，旧结果不会回拨。");
        if (applied || deferred)
        {
            SetSpecialUuStatus(command, revision, applied
                ? "已开启：修正已装载。连接或开始执行后 18 秒会自动检查投屏进程所在会话。"
                : "已开启：UU 服务未运行，连接或开始执行后会自动重试。");
            return (true, applied, false, deferred ? "UU 服务未运行，稍后自动重试。" : "");
        }
        var rolledBack = false;
        await RunOnUiThreadAsync(() =>
        {
            if (!IsCurrentSpecialCommand(command, revision)) return;
            rolledBack = TryRestoreUuSessionFix(expected: true, target: previous, command.RequestId);
            var actual = CaptureSpecialSetting(command.Key);
            if (actual.Value != (rolledBack ? previous : true)) return;
            SetSpecialUuStatus(command, actual.Revision, rolledBack
                ? $"未能开启：{detail} 已恢复关闭。诊断编号 {command.RequestId}。"
                : $"已开启，但装载失败：{detail} 诊断编号 {command.RequestId}。");
        }, command.RequestId, "settings.uu-session-fix-rollback").ConfigureAwait(false);
        return (true, false, rolledBack, detail);
    }

    private void SetSpecialUuStatus(SpecialSettingCommand command, long revision, string text)
    {
        lock (_specialSettingsGate)
        {
            if (!IsCurrentSpecialCommand(command, revision)) return;
            _specialUuStatus = text;
        }
        NotifySpecialSettings();
    }
}
