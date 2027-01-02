using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private Reply HistoryNotices(Guid id) => new(id, Position, Notices: _inbox.Center.Items
        .Select(n => new Notice(n.Id, n.Title, n.Body, n.IsRead, Inbox.RunOf(n), n.CreatedAt, n.Kind)).ToArray());

    private void ApplyHistoryNotice(Command command)
    {
        var center = _inbox.Center;
        if (command.Scope is "clear" or "read-all")
        {
            if (command.Target != Contracts.HistoryNotices.Version(center.Items.Select(n => n.Id)))
                throw new InvalidOperationException("通知列表已改变，请刷新并重新确认。");
            if (command.Scope == "clear") center.Clear();
            else center.MarkAllRead();
        }
        else
        {
            var item = center.Items.SingleOrDefault(n => n.Id == command.Target)
                ?? throw new InvalidOperationException("通知不存在，请刷新通知列表。");
            if (command.Scope == "remove") center.Remove(item);
            else if (command.Scope == null) center.MarkRead(item);
            else throw new InvalidOperationException("未知的通知操作。");
        }
        if (!center.TryFlush()) throw new InvalidOperationException("通知已在内存中更新，但未能保存，请检查存储后再试。");
    }

    private Reply HistoryFolder(Guid id, Command command)
    {
        // Activity, statistics, panel lines and raw archives share this fixed folder.
        // Never accept a relative or absolute path from the viewer.
        if (command != new Command("history-folder"))
            return Failure(id, "invalid", "history", "无效的目录请求。", "请从日志或统计页打开。");
        try
        {
            var folder = Path.Combine(_workspace.Root, "logs");
            for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
                Workspace.CheckPath(dir.FullName);
            if (Directory.Exists(folder)) return new(id, Position, ObjectId: folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Failure(id, "denied", "history", "无法验证归档目录。", "请检查目录权限和链接。");
        }
        return Failure(id, "unknown", "history", "归档目录不存在。", "请检查后台存储。");
    }
}
