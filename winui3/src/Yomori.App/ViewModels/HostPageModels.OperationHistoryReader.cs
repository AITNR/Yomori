using System.IO;
using Yomori.Contracts;

namespace Yomori.ViewModels;

// One reader per dialog. Only the diagnostic projection reaches the view.
internal sealed class OperationHistoryReader(Guid epoch, Func<Cursor?> current, Func<int, Task<Reply>> read)
{
    internal sealed record Page(int Number, bool More, string Text);

    private readonly HashSet<Guid> _seen = [];
    private Cursor? _position;
    private int? _nextOffset;
    private OperationInfo? _last;

    internal bool Connected => epoch != Guid.Empty && current()?.Epoch == epoch;

    internal async Task<Page> ReadAsync(bool first, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Connected) throw new InvalidOperationException();
        int offset = first ? 0 : _nextOffset ?? throw new InvalidOperationException();
        _nextOffset = null; // After a failed read only a fresh first page is valid.
        if (first)
        {
            _position = null;
            _last = null;
            _seen.Clear();
        }

        // Cancelling an in-flight exchange would take the shared session offline.
        var reply = await read(offset);
        ct.ThrowIfCancellationRequested();
        if (reply.Error != null || current() is not { } live || live.Epoch != epoch || reply.Position.Epoch != epoch)
            throw new InvalidOperationException();
        if (live.Sequence > reply.Position.Sequence || _position != null && reply.Position != _position ||
            reply.Operations is not { } rows || rows.Length > Protocol.PageSize ||
            reply.More && rows.Length != Protocol.PageSize || !first && rows.Length == 0)
            throw new InvalidDataException();

        // A rejection can be recorded without advancing the change cursor. Detect shifted
        // page boundaries using the Host order (unresolved first, then ascending id).
        foreach (var row in rows)
        {
            if (row == null || row.Id == Guid.Empty || !_seen.Add(row.Id) || _last != null && !Follows(_last, row))
                throw new InvalidDataException();
            _last = row;
        }
        _position = reply.Position;
        if (reply.More) _nextOffset = checked(offset + rows.Length);
        return new(offset / Protocol.PageSize + 1, reply.More,
            rows.Length == 0 ? "暂无操作记录。" : string.Join("\n\n", rows.Select(Describe)));
    }

    private static bool Follows(OperationInfo previous, OperationInfo row)
    {
        bool pending = previous.State == "uncertain";
        return pending == (row.State == "uncertain") ? previous.Id.CompareTo(row.Id) < 0 : pending;
    }

    private static string Describe(OperationInfo row)
    {
        var state = row.State switch
        {
            "pending" => "处理中", "queued" => "已排队", "transferring" => "传输中",
            "rejected" => "已拒绝", "cancelled" => "已取消", "interrupted" => "已中断",
            "acknowledged" => "已核实中断，结果未知", "desktop-open" => "桌面已打开",
            "desktop-exited" => "桌面已退出", _ => HostShellProjection.Label(row.State)
        };
        // Imported or older journals can contain arbitrary strings. Only render known
        // operation names. This list is for display and never grants command access.
        var method = row.Method switch
        {
            "append-entry" or "append-wait" or "archive-task" or "arguments" or "automatic" or
            "channel-apply" or "channel-target" or "complete-wizard" or "configure-channel" or "control.live" or
            "copy-slot" or "copy-task" or "create-entry" or "delete-child" or "delete-slot" or "delete-task" or
            "edit-wait" or "import-calendar" or "manual-input" or "move-child" or "move-entry" or "move-slot" or
            "open-desktop" or "package-check" or "package-inspect" or "package-install" or "profile" or
            "queue-finish" or "read-notice" or "remove-channel" or "remove-entry" or "remove-watchdog" or
            "repair-agent" or "replace-monitor" or "replace-monitor-keep" or "reset-rule" or "rest-day" or
            "retime-slot" or "save-child" or "save-replay" or "save-slot" or "save-task" or "settings" or
            "sky-navigation" or "sky-probe" or "start" or "surface-connect" or "surface-prepare" or "task-edit" or
            "task-game" or "task-log" or "task-paths" or "task-picture" or "task-stall" or "timeout" or
            "toggle-entry" or "toggle-queue" or "undo" or "update-check" or "update-download" or
            "wait-keep-game" or "wait-mode" => row.Method,
            _ => "未知操作"
        };
        var error = row.Error switch
        {
            null => "", "denied" or "rejected" or "stale" or "cancelled" or "interrupted" or "pending" or
                "uncertain" or "storage" or "invalid" or "busy" or "unknown" => $" · 故障 {row.Error}",
            _ => " · 其他故障"
        };
        var batch = Guid.TryParseExact(row.Batch, "N", out var id) ? $"\n批次 {id:N}" : "";
        return $"{method} · {state}{error}\n操作 {row.Id:N}{batch}";
    }
}
