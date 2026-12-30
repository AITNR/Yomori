using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;
using Yomori.UseCases.Editing;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private bool _savingChannelRemoval, _channelChangeBlocked;
    internal bool ChannelRemovalBusy => IsRunning || IsRdpBusy || _applyingConfig || _savingChannelRemoval ||
        _channelChangeBlocked || _configManager.StartupQueueUpgrade?.Complete == false || App.MainWindow?.CalendarRequestClean == false;

    private ChannelRemovalPlan? PrepareChannelRemoval(RdpChannel channel) =>
        ChannelRemovalPlan.Prepare(channel, Config.Rdp.Channels, CalendarPlans.Read(),
            DailyCalendar.Today(DateTimeOffset.Now, TimeZoneInfo.Local));

    // A protocol request cannot silently remove tasks or reassign accounts. Referenced channels require the UI decision.
    internal bool RemoveAssociatedChannel(RdpChannel channel, out int removed)
    {
        removed = 0;
        if (ChannelRemovalBusy) return false;
        var plan = PrepareChannelRemoval(channel);
        return plan is not null && plan.Prompt.References.Count == 0 &&
            CommitChannelRemoval(channel, plan, TaskScopePlanner.KeepOrphan, out _);
    }

    private bool CommitChannelRemoval(RdpChannel channel, ChannelRemovalPlan plan, string target, out string detail)
    {
        detail = "通道、草稿或执行状态已改变，请重新确认。";
        if (ChannelRemovalBusy) return false;
        var release = CaptureRemovedChannelResources(channel.Id);
        _savingChannelRemoval = true;
        var persisted = false;
        try
        {
            if (!ConfigSaveCoordinator.SaveNow(false, syncStartup: false))
            { detail = "当前设置保存失败，未删除通道。"; return false; }
            if (IsRunning || IsRdpBusy || App.MainWindow?.CalendarRequestClean == false) return false;
            ChannelRemovalFiles.Commit(_configManager.ConfigPath, plan, channel, target, Config.Rdp.Channels);
            persisted = true;
            channel.PropertyChanged -= OnNestedConfigChangedForAutoSave;
            if (!Config.Rdp.Channels.Remove(channel)) throw new InvalidOperationException("通道列表在保存后已改变。");
            try { release(); } catch (Exception ex) { FailureLog.Write("channel.remove.release", ex, channel.Id); }
            ReloadChannels(refreshReadiness: false);
            RefreshCalendarClock();
            detail = target == TaskScopePlanner.KeepOrphan ? "保留原引用，不会派发到其他通道。" : "已改派，原账户环境绑定未复制。";
            return true;
        }
        catch (Exception ex)
        {
            FailureLog.Write("channel.remove.transaction", ex, channel.Id);
            _channelChangeBlocked = persisted || ChannelRemovalFiles.Pending(_configManager.ConfigPath);
            detail = _channelChangeBlocked ? "变更待恢复，已停止派发。请重启以核对两份文件；不要重复删除。" : ex.Message;
            return false;
        }
        finally { _savingChannelRemoval = false; UpdateCalendarClockTimer(); }
    }

    // ConfigSaved subscribers can install a replacement between capture and retirement.
    private Func<bool> CaptureRemovedChannelResources(string id)
    {
        var hadClient = _channelMstsc.TryGetValue(id, out var client);
        var embedded = GetSurfaceClient(id);
        var surface = GetMstscaxSurface(id);
        _mstscaxTargets.TryGetValue(id, out var target);
        _channelCapture.TryGetValue(id, out var capture);
        bool Reused() => Config.Rdp.Channels.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        return () =>
        {
            if (Reused()) return true;
            var ok = true;
            if (hadClient && _channelMstsc.TryGetValue(id, out var current) && current.Equals(client))
                _channelMstsc.Remove(id);
            try
            {
                if (embedded is not null && ReferenceEquals(embedded, GetSurfaceClient(id))) DisposeSurface(id);
            }
            catch (Exception error) { FailureLog.Write("channel.remove.embedded", error, id); ok = false; }
            if (surface is null || Reused()) return ok;
            try
            {
                lock (GetChannelMstscaxLock(id))
                {
                    _mstscaxTargets.TryGetValue(id, out var now);
                    _channelCapture.TryGetValue(id, out var bound);
                    if (!ReferenceEquals(target, now) || !ReferenceEquals(capture, bound) ||
                        !_channelMstscax.TryRemove(new KeyValuePair<string, IMstscaxSurface>(id, surface))) return ok;
                    _mstscaxTargets.TryRemove(id, out _);
                    _surfaceFreezeCache.Forget(id);
                }
                try { if (capture is not null) DisposeCaptureSession(id, capture); }
                finally { surface.Dispose(); }
            }
            catch (Exception error) { FailureLog.Write("channel.remove.mstscax", error, id); ok = false; }
            return ok;
        };
    }
}
