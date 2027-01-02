using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    internal NotificationCenter Notifications { get; } = NotificationCenter.CreateProjection();
    private readonly Dictionary<string, AppNotification> _historyInbox = new(StringComparer.Ordinal);
    private readonly HashSet<(Guid Epoch, string? Scope, string Target)> _historyWrites = new();
    private bool _historyNoticesCurrent, _historyNoticesReading, _historyNoticesNext;

    private async void HistoryRefreshNotices()
    {
        if (_historyNoticesReading) { _historyNoticesNext = true; return; }
        _historyNoticesReading = true;
        try
        {
            do
            {
                _historyNoticesNext = false;
                var ct = _historyLifetime.Token;
                try
                {
                    var reply = await HistoryBackend().ReadAsync(new("notices"), ct);
                    if (ct.IsCancellationRequested || _detached) continue;
                    HistoryProjectNotices(reply.Notices ?? throw new InvalidOperationException());
                    _historyNoticesCurrent = true;
                }
                catch (Exception)
                {
                    if (!ct.IsCancellationRequested && HistoryCurrent(_historyEpoch))
                        FailureLog.Write("history.read-notices", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                    if (ct.IsCancellationRequested) continue;
                    _historyNoticesCurrent = false;
                    Report("无法读取后台通知，已保留上次内容。");
                }
            } while (_historyNoticesNext && !_detached);
        }
        finally { _historyNoticesReading = false; }
    }

    private void HistoryProjectNotices(Notice[] rows)
    {
        if (rows.Length > NotificationCenter.MaxItems || rows.Any(n => string.IsNullOrWhiteSpace(n.Id)) ||
            rows.DistinctBy(n => n.Id).Count() != rows.Length) throw new InvalidOperationException();
        var local = Notifications.Items.Where(item => !_historyInbox.ContainsKey(item.Id)).ToArray();
        var items = new List<AppNotification>();
        bool changed = false;
        foreach (var row in rows)
        {
            var target = Guid.TryParseExact(row.Batch, "N", out var id) && id != Guid.Empty ? id.ToString("N") : "";
            if (!_historyInbox.TryGetValue(row.Id, out var item) || item.ActionTarget != target || item.Title != row.Title ||
                row.CreatedAt != null && item.CreatedAt != row.CreatedAt)
            {
                item = new AppNotification
                {
                    Id = row.Id, Title = row.Title, Kind = row.Kind ?? AppNotificationKinds.Info,
                    CreatedAt = row.CreatedAt ?? DateTimeOffset.MinValue,
                    ActionKind = target.Length == 0 ? AppNotificationActions.None : "workspace-run", ActionTarget = target
                };
            }
            changed |= item.IsRead != row.Read || item.Body != row.Message;
            item.Body = row.Message;
            item.IsRead = row.Read;
            items.Add(item);
        }
        _historyInbox.Clear();
        foreach (var item in items) _historyInbox.Add(item.Id, item);
        // Transient tips from the shell stay local. They have no Host identity.
        var next = items.Concat(local).OrderByDescending(n => n.CreatedAt).ToArray();
        if (!changed && Notifications.Items.SequenceEqual(next)) return;
        Notifications.ReplaceProjection(next);
        Notify("HasUnreadNotifications");
    }

    void INotificationDetails.MarkRead(AppNotification item)
    {
        if (item.IsRead || !Notifications.Items.Contains(item)) return;
        if (_historyInbox.ContainsKey(item.Id)) _ = HistoryWriteNoticeAsync(null, item.Id, _historyEpoch);
        else Notifications.MarkRead(item);
    }

    internal Task RemoveNotificationAsync(AppNotification item)
    {
        if (!Notifications.Items.Contains(item)) return Task.CompletedTask;
        if (_historyInbox.ContainsKey(item.Id)) return HistoryWriteNoticeAsync("remove", item.Id, _historyEpoch);
        Notifications.Remove(item);
        return Task.CompletedTask;
    }

    internal Task ReadAllNotificationsAsync() => HistoryBulkNoticeAsync(false);
    internal Task ClearNotificationsAsync() => HistoryBulkNoticeAsync(true);

    private async Task HistoryBulkNoticeAsync(bool clear)
    {
        var epoch = _historyEpoch;
        var items = Notifications.Items.ToArray();
        if (items.Length == 0) return;
        var hosted = items.Where(item => _historyInbox.ContainsKey(item.Id)).ToArray();
        var local = items.Except(hosted).ToArray();
        if (clear && await DialogHelper.ShowMessageAsync("清空通知？", "将移除当前通知列表中的消息。运行记录和日志仍会保留。",
            "取消", "清空") != ContentDialogResult.Primary) return;
        if (_detached) return;
        if (hosted.Any(item => clear || !item.IsRead) && !await HistoryWriteNoticeAsync(clear ? "clear" : "read-all",
            HistoryNotices.Version(hosted.Select(item => item.Id)), epoch)) return;
        foreach (var item in local)
        {
            if (clear) Notifications.Remove(item);
            else Notifications.MarkRead(item);
        }
    }

    private async Task<bool> HistoryWriteNoticeAsync(string? scope, string target, Guid epoch)
    {
        if (!_historyNoticesCurrent || !HistoryCurrent(epoch))
        {
            Report("通知已过期，请重新接入并刷新后再操作。");
            if (HistoryCurrent(epoch)) HistoryRefreshNotices();
            return false;
        }
        var key = (epoch, scope, target);
        if (!_historyWrites.Add(key)) return false;
        try
        {
            var reply = await _session.SendForEpochAsync(new("read-notice", Guid.NewGuid(), Target: target, Scope: scope), epoch);
            if (!HistoryCurrent(epoch) || reply.Position.Epoch != epoch) return false;
            if (reply.Error is { } error) Report(error.MayHaveApplied ? "通知操作结果待核实，请先刷新。" : error.Message);
            else if (scope == null && _historyInbox.TryGetValue(target, out var read) && !read.IsRead)
            {
                Notifications.MarkRead(read);
                Notify("HasUnreadNotifications");
            }
            HistoryRefreshNotices();
            return reply.Error == null;
        }
        catch (Exception)
        {
            if (HistoryCurrent(epoch))
                FailureLog.Write("history.write-notice", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Report("通知操作未确认，请检查后台连接和未决操作。"); return false;
        }
        finally { _historyWrites.Remove(key); }
    }

    Task INotificationDetails.ExecuteNotificationActionAsync(AppNotification item)
    {
        if (_historyNoticesCurrent && _historyInbox.TryGetValue(item.Id, out var current) && ReferenceEquals(current, item) &&
            item.ActionKind == "workspace-run" && Guid.TryParseExact(item.ActionTarget, "N", out var batch)) return LocateRunAsync(batch);
        Report("此通知已失效或不支持直接操作，请从对应页面查看。");
        return Task.CompletedTask;
    }

    async void INotificationDetails.OpenNotificationPage(AppNotification item, string url)
    {
        if (!Notifications.Items.Contains(item) || item.Update?.PageUrl != url ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
        { Report("无法确认通知的发布页地址。"); return; }
        try { if (!await Windows.System.Launcher.LaunchUriAsync(uri)) Report("无法打开发布页。"); }
        catch (Exception)
        {
            if (!_detached)
                FailureLog.Write("history.open-notice", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Report("无法打开发布页。");
        }
    }
}
