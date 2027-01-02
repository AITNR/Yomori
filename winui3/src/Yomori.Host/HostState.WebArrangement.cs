using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Yomori.Contracts;
using Yomori.Models;

[assembly: InternalsVisibleTo("WebArrangementChecks")]

namespace Yomori.Host;

// One explicitly approved queue. The trusted caller supplies the current grant and
// its revocation token independently of the request. Never deserialize this from Web.
internal sealed record WebArrangementGrant(Guid Workspace, Guid DeviceId, Guid Epoch, Guid GrantId,
    DateTimeOffset ExpiresAt, CancellationToken Revoked, string ProfileVersion, string Scope,
    string Slot, string Channel, ImmutableArray<string> TaskIds, bool Move, bool Toggle, bool Undo,
    Func<bool>? Recheck)
{
    public override string ToString() => nameof(WebArrangementGrant);
}

internal sealed partial class HostState
{
    // Only ownership is local to this Host epoch. LocalCalendar owns the actual
    // undo stack, including desktop edits, eviction, persistence and restoration.
    private sealed record WebEditOwner(Guid Device, Guid Grant, DateTimeOffset Until,
        CancellationToken Revoked, Command Edit, string[] Affected);
    private readonly List<WebEditOwner> _webEdits = [];

    // Deliberately separate from DispatchAsync and the web-readonly pipe role.
    internal async Task<Reply> ApplyWebArrangementAsync(Request request, WebArrangementGrant? grant,
        CancellationToken wait = default)
    {
        var id = request.Id;
        Reply Denied() => Failure(id, "denied", "arrangement", "当前授权不允许这项编排。", "请刷新授权和今日安排。");
        await _gate.WaitAsync(wait);
        try
        {
            if (request.Epoch != Epoch) return Failure(id, "resync", "identity", "后端已重启。", "请重新获取授权。");
            if (ShuttingDown || _maintenance || _blocked || _repairOperation.HasValue || _inputOperation.HasValue ||
                _active.HasValue || _owner.ActiveBatch != null) return Busy(id);
            var c = request.Command;
            if (grant == null || id == Guid.Empty || c == null || c.Operation == Guid.Empty ||
                grant.Workspace.ToString("N") != Path.GetFileName(_workspace.Root) || grant.Epoch != Epoch ||
                grant.DeviceId == Guid.Empty || grant.GrantId == Guid.Empty || !grant.Revoked.CanBeCanceled ||
                grant.Revoked.IsCancellationRequested || grant.ExpiresAt <= _clock.GetUtcNow() ||
                grant.TaskIds.IsDefaultOrEmpty || !grant.TaskIds.All(ArrangementId) || !ArrangementId(grant.Slot) ||
                grant.TaskIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != grant.TaskIds.Length ||
                grant.Channel is not { Length: <= 64 } || grant.Channel.Equals("local", StringComparison.OrdinalIgnoreCase) ||
                !grant.Channel.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                c.Channel != grant.Channel || c.Scope != grant.Scope || grant.ProfileVersion != _config.Version)
                return Denied();

            using var pin = _config.PinCurrent();
            var doc = _calendar.Read();
            if (c.Revision != doc.Revision || c.Version != _config.Version || c.ExpectedDay != DayKey ||
                c.Scope != doc.EffectiveScope(Today))
                return Failure(id, "revision", "arrangement", "今日安排或通道已改变。", "请刷新后重试。") with { Revision = doc.Revision };
            // Never let a journal replay claim ownership of a desktop operation.
            if (_entries.ContainsKey(c.Operation))
                return Failure(id, "conflict", "arrangement", "操作编号已使用。", "请核对原操作和最新修订。");
            if (grant.Channel != "" && !_config.IsConfiguredChannel(grant.Channel) &&
                _agent?.All.Any(a => a.Channel == grant.Channel) != true) return Denied();
            var slot = doc.Resolve(Today).SingleOrDefault(s => s.Id.Equals(grant.Slot, StringComparison.OrdinalIgnoreCase));
            if (slot?.Id != grant.Slot) return Denied();
            var queue = slot.Queues.SingleOrDefault(q => q.ChannelId.Equals(grant.Channel, StringComparison.OrdinalIgnoreCase));
            if (queue?.ChannelId != grant.Channel) return Denied();

            var head = _calendar.LastEdit(doc.Revision);
            int ownerIndex = _webEdits.FindLastIndex(o => o.Edit.Operation == head);
            var undo = c.Method == "undo";
            var edit = c;
            WebEditOwner? original = null;
            if (undo)
            {
                if (!grant.Undo || head == null || ownerIndex < 0 || c != new Command("undo", c.Operation, c.Revision,
                    head.Value.ToString("N"), Scope: grant.Scope, Channel: grant.Channel,
                    Version: c.Version, ExpectedDay: c.ExpectedDay)) return Denied();
                original = _webEdits[ownerIndex];
                edit = original.Edit;
                if (original.Device != grant.DeviceId || original.Grant != grant.GrantId ||
                    original.Revoked.IsCancellationRequested || original.Until <= _clock.GetUtcNow() ||
                    edit.Version != c.Version || edit.ExpectedDay != c.ExpectedDay) return Denied();
            }
            var affected = CheckWebEntries(doc, queue.Entries, grant, edit, undo);
            if (affected == null || original != null && !original.Affected.SequenceEqual(affected)) return Denied();

            // Trusted in-memory check only. Never retain the caller or its request lifetime.
            bool Current()
            {
                try
                {
                    return !wait.IsCancellationRequested && c.ExpectedDay == DayKey &&
                        !grant.Revoked.IsCancellationRequested && grant.ExpiresAt > _clock.GetUtcNow() &&
                        grant.Recheck?.Invoke() == true;
                }
                catch (Exception) { return false; }
            }
            if (!Current()) return Denied();
            wait.ThrowIfCancellationRequested();
            if (grant.Revoked.IsCancellationRequested || grant.ExpiresAt <= _clock.GetUtcNow() ||
                original != null && (original.Revoked.IsCancellationRequested || original.Until <= _clock.GetUtcNow()))
                return Denied();
            var result = Write(id, c, automatic: false, editCurrent: Current);
            if (result.Error != null) return result;
            RecordWebOwnership(head, ownerIndex, undo ? null : new(grant.DeviceId, grant.GrantId,
                grant.ExpiresAt, grant.Revoked, c, affected));
            return result;
        }
        catch (InvalidOperationException) { return Denied(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return Failure(id, "storage", "arrangement", "无法核对工作区编排。", "请在主控电脑检查工作区。");
        }
        finally { _gate.Release(); }
    }

    private void RecordWebOwnership(Guid? priorHead, int ownerIndex, WebEditOwner? added)
    {
        // Desktop undo can expose an older Web edit. Drop the popped suffix before
        // recording a new branch, without creating a second undo stack.
        if (priorHead == null) _webEdits.Clear();
        else if (ownerIndex >= 0)
        {
            int keep = added == null ? ownerIndex : ownerIndex + 1;
            _webEdits.RemoveRange(keep, _webEdits.Count - keep);
        }
        else if (_webEdits.Count != 0)
        {
            // A desktop edit on top can hide intervening desktop undos. Retire those
            // owners before applying the capacity limit or a reachable step is lost.
            long oldest = _webEdits[0].Edit.Revision;
            foreach (var row in _entries.Values)
                if (row is { State: "completed", Intent.Method: "undo" } && row.Intent.Revision > oldest &&
                    Guid.TryParseExact(row.Intent.Target, "N", out var undone))
                    _webEdits.RemoveAll(o => o.Edit.Operation == undone);
        }
        if (added == null) return;
        _webEdits.Add(added);
        if (_webEdits.Count > 20) _webEdits.RemoveAt(0);
    }

    private static bool ArrangementId(string? id) => id is { Length: > 0 and <= 160 } &&
        id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    // Positions include waits and disabled entries. Moving an item also shifts
    // every intervening item, so the whole interval must be authorized both ways.
    private static string[]? CheckWebEntries(CalendarDocument doc, List<CalendarEntry> entries,
        WebArrangementGrant grant, Command edit, bool undo)
    {
        bool move = edit.Method == "move-entry";
        if (move ? !grant.Move || edit.Destination == null :
            !grant.Toggle || edit.Method != "toggle-entry" || edit.Enabled == null) return null;
        if (edit.Index is not int from || edit != new Command(edit.Method, edit.Operation, edit.Revision,
            grant.Slot, edit.Name, Enabled: move ? null : edit.Enabled, Scope: grant.Scope,
            Channel: grant.Channel, FromChannel: grant.Channel, Index: from, Destination: move ? edit.Destination : null,
            Version: grant.ProfileVersion, ExpectedDay: edit.ExpectedDay)) return null;
        int to = edit.Destination ?? from;
        if (from < 0 || to < 0 || Math.Max(from, to) >= entries.Count || entries[undo ? to : from].TaskId != edit.Name)
            return null;
        if (!move && (undo ? entries[from].Enabled != edit.Enabled : entries[from].Enabled == edit.Enabled ||
            !CalendarEntryRules.CanSetEnabled(entries, from, edit.Enabled!.Value))) return null;
        var range = entries.GetRange(Math.Min(from, to), Math.Abs(from - to) + 1);
        if (move && range.All(e => e.TaskId == entries[from].TaskId && e.Enabled == entries[from].Enabled)) return null;
        var affected = range.Select(e => e.TaskId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var id in affected)
        {
            if (!grant.TaskIds.Contains(id)) return null;
            var item = doc.Library.SingleOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (item == null || item.Id != id || item.Archived) return null;
        }
        return affected;
    }
}
