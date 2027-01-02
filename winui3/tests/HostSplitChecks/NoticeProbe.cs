using Yomori.Models;
using Yomori.Services;

// Test-only event keys and switches. NotificationCenter supplies real persistence and
// change events, not the delivery policy. No Toast registration or production paths.
internal sealed class NoticeProbe
{
    private readonly NotificationCenter _center;
    private readonly HashSet<(string Batch, string Kind, string Target)> _seen = new();
    private readonly List<string> _added = new();
    private readonly string _seed;

    internal NoticeProbe(string root, string name)
    {
        _center = new NotificationCenter(Path.Combine(root, name));
        _center.ResetOnStartup(); // Host startup only. Never repeat on client attachment.
        var seed = _center.Add("previous", "fixture", AppNotificationKinds.Info);
        _center.MarkRead(seed);
        _seed = seed.Id;
        _center.Added += (_, item) => _added.Add(item.Id);
    }

    internal void Complete(string batch, string claim, int switches = 7)
    {
        Publish(1, "task", claim + "/test/1");
        Publish(2, "channel", claim);
        Publish(4, "batch", batch);

        void Publish(int flag, string kind, string target)
        {
            if ((switches & flag) != 0 && _seen.Add((batch, kind, target)))
                _center.Add(kind, batch + "/" + target, AppNotificationKinds.Info);
        }
    }

    internal NoticeHistory Read(int expected)
    {
        _center.Flush();
        var disk = new NotificationCenter(_center.FilePath);
        int replayed = 0;
        disk.Added += (_, _) => replayed++;
        disk.Load();
        var live = _center.Items.OrderBy(i => i.Id).ToArray();
        if (replayed != 0 || _added.Count != expected || live.Length != expected + 1 ||
            _center.UnreadCount != expected || !live.Single(i => i.Id == _seed).IsRead ||
            !_added.Order().SequenceEqual(live.Where(i => !i.IsRead).Select(i => i.Id)) ||
            !live.Select(Fields).SequenceEqual(disk.Items.OrderBy(i => i.Id).Select(Fields)))
            throw new InvalidOperationException("Missing, replayed or changed notification history");
        string? Id(string kind) => live.SingleOrDefault(i => i.Title == kind)?.Id;
        return new(_seed, Id("task"), Id("channel"), Id("batch"), _center.UnreadCount);

        static object Fields(AppNotification item) => new { item.Id, item.Title, item.Body, item.IsRead, item.Kind };
    }

    internal static void CheckSwitches(string root)
    {
        for (int mask = 0; mask < 8; ++mask)
        {
            var probe = new NoticeProbe(root, $"mask-{mask}.json");
            probe.Complete("first", "claim", mask);
            probe.Complete("first", "claim", mask);
            var history = probe.Read(System.Numerics.BitOperations.PopCount((uint)mask));
            int actual = (history.TaskId == null ? 0 : 1) | (history.ChannelId == null ? 0 : 2) |
                (history.BatchId == null ? 0 : 4);
            if (actual != mask) throw new InvalidOperationException("Notification switches overlap");
        }
        Console.WriteLine("notifications simulated switches=8 duplicate events suppressed, Toast=untested");
    }
}

namespace Yomori.Services
{
    // Fail closed if any linked source inadvertently selects its production default.
    internal static class AppPaths
    {
        public static string BaseDir => throw new InvalidOperationException("Explicit test directory required");
    }
}
