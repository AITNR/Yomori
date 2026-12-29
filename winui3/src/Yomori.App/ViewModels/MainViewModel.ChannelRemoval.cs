using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal bool ChannelRemovalBusy => IsRunning || IsRdpBusy || _applyingConfig || _savingChannelRemoval;

    internal bool RemoveAssociatedChannel(RdpChannel channel, out int removed)
    {
        removed = 0;
        if (ChannelRemovalBusy) return false;
        var plan = Yomori.UseCases.Editing.ChannelRemovalPlan.Prepare(channel, Tasks, Config.Rdp.Channels, TaskListRevision);
        if (plan is null) return false;
        var id = channel.Id;
        var release = CaptureRemovedChannelResources(id);
        var selection = (SelectedChannel, SelectedScope, SelectedTask);
        var retry = _autoSaveScheduled;
        _savingChannelRemoval = true;
        try
        {
            var result = plan.Commit(TaskScopePlanner.KeepOrphan, Tasks, Config.Rdp.Channels, TaskListRevision,
                IsRunning || IsRdpBusy || _applyingConfig, ConfigSaveCoordinator, () =>
                {
                    SelectedChannel = selection.SelectedChannel;
                    SelectedScope = selection.SelectedScope;
                    SelectedTask = selection.SelectedTask;
                }, deleteAssociated: true);
            if (result != Yomori.UseCases.Editing.ChannelRemovalResult.Applied)
            {
                if (retry && !_autoSaveScheduled && _autoSaver.HasPending) RestartAutoSaveTimer();
                return false;
            }
            removed = plan.AssociatedTaskCount;
            if (removed != 0) TaskListRevision++;
            channel.PropertyChanged -= OnNestedConfigChangedForAutoSave;
            try { release(); }
            catch (Exception error) { FailureLog.Write("channel.remove.release", error, id); }
            try
            {
                ReloadChannels(refreshReadiness: false);
                if (removed != 0) RefreshChannelScopes();
            }
            catch (Exception error) { FailureLog.Write("channel.remove.refresh", error, id); }
            return true;
        }
        finally { _savingChannelRemoval = false; }
    }

    private bool _savingChannelRemoval;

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
