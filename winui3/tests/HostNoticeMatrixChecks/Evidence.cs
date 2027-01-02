extern alias projection;
using Receiver = projection::Yomori.ViewModels.Receiver;
using Yomori.Backend;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Services;

internal sealed record Switches(bool Local, bool Remote, bool Channel, bool Batch);

// Compare at every boundary. Equal totals cannot hide a missing task replaced by
// a duplicate on another channel, or an early batch notice on the first return.
internal sealed class Evidence
{
    private readonly Inbox _inbox;
    private readonly Switches _flags;
    private readonly Dictionary<string, string> _expected = [];
    private readonly Dictionary<string, string> _ids = [];
    private readonly List<string> _added = [];
    private readonly List<(string Key, string Batch, string Title)> _delivered = [];
    private string? _read;

    internal Evidence(Inbox inbox, Switches flags)
    {
        _inbox = inbox;
        _flags = flags;
        Require(NotificationCenter.MaxItems >= 2 * (3 * 2 + 3 + 1), "case exceeds inbox retention");
        Require(inbox.Deliver == null && inbox.Center.Items.Count == 0, "fixture isolation");
        inbox.Center.Added += (_, item) => _added.Add(item.ActionTarget);
        // Inbox catches exceptions in Deliver. Record first and assert outside the callback.
        inbox.Deliver = (batch, title) => _delivered.Add((inbox.Center.Items[0].ActionTarget, batch, title));
    }

    internal static void Require(bool ok, string stage)
    {
        if (!ok) throw new InvalidOperationException(stage);
    }

    internal void TaskDone(Work work, int index)
    {
        if (work.Channel == "" ? _flags.Local : _flags.Remote)
            _expected.Add($"{work.Batch}/task/{work.Channel}/{index}", "任务已完成");
    }

    internal void Settled(Work work, bool final)
    {
        if (_flags.Channel) _expected.Add($"{work.Batch}/channel/{work.Channel}", "通道已完成");
        if (final && _flags.Batch) _expected.Add($"{work.Batch}/batch", "批次已完成");
    }

    private void CheckKeys(IEnumerable<string> actual, string stage)
    {
        var missing = _expected.Keys.ToHashSet(StringComparer.Ordinal);
        var extra = actual.Where(key => !missing.Remove(key)).ToArray();
        if (missing.Count == 0 && extra.Length == 0) return;
        var sample = missing.Concat(extra).First().Split('/');
        // Redact the generated identity, keep the notification class for CI triage.
        var kind = sample.Length > 1 && sample[1] is "task" or "channel" or "batch" ? sample[1] : "unknown";
        throw new InvalidOperationException($"{stage}: missing={missing.Count} extra={extra.Length} first={kind}");
    }

    private Notice[] Snapshot(NotificationCenter center)
    {
        CheckKeys(center.Items.Select(n => n.ActionTarget), "inbox keys");
        Require(center.Items.Select(n => n.Id).Distinct().Count() == _expected.Count, "duplicate ID");
        Require(center.UnreadCount == _expected.Count - (_read == null ? 0 : 1), "unread count");
        return center.Items.Select(item =>
        {
            var key = item.ActionTarget;
            var batch = key.Split('/')[0];
            Require(Inbox.RunOf(item) == batch && item.Title == _expected[key], "action or type");
            Require(!string.IsNullOrWhiteSpace(item.Id) && (_ids.TryAdd(key, item.Id) || _ids[key] == item.Id), "changed ID");
            Require(item.IsRead == (item.Id == _read), "read flag");
            return new Notice(item.Id, item.Title, item.Body, item.IsRead, batch, item.CreatedAt, item.Kind);
        }).OrderBy(n => n.Id).ToArray();
    }

    internal void Check(Receiver? receiver, Workspace? reload = null)
    {
        var expected = Snapshot(_inbox.Center);
        if (reload != null) Require(expected.SequenceEqual(Snapshot(new Inbox(reload).Center)), "disk reload");
        if (receiver != null)
            for (var refresh = 0; refresh < 2; refresh++)
                Require(expected.SequenceEqual(receiver.Refresh().OrderBy(n => n.Id)), "UI projection");
        CheckKeys(_added, "added events");
        CheckKeys(_delivered.Select(d => d.Key), "delivery callbacks");
        Require(_delivered.All(d => d.Batch == d.Key.Split('/')[0] && d.Title == _expected[d.Key]), "delivery type/batch");
    }

    internal void ReadOne(Receiver receiver)
    {
        if (_expected.Count == 0) return;
        _read = _inbox.Center.Items[0].Id;
        receiver.MarkRead(_read);
        Check(receiver);
    }

    internal void Report(int round, string batch)
    {
        foreach (var type in new[] { "task", "channel", "batch" })
        {
            var prefix = $"{batch}/{type}";
            int wanted = _expected.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal));
            int observed = _delivered.Count(d => d.Key.StartsWith(prefix, StringComparison.Ordinal));
            Console.Write($" {round}/{type}={observed}/{wanted}");
        }
    }
}
