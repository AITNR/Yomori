using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Editing;

internal static class ChannelRemovalChecks
{
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    public static void Run()
    {
        var today = new DateOnly(2026, 12, 30);
        static RdpChannel Channel(string id) => new() { Id = id, Name = id, Host = "127.0.0.1", User = "user-" + id };
        static CalendarSlot Slot(string id) => new() { Id = id, Queues = [new() { ChannelId = "a", Finish = "disconnect",
            Entries = [new() { TaskId = "one" }, new() { TaskId = "off", Enabled = false }] }] };
        var a = Channel("a"); var b = Channel("b");
        List<RdpChannel> list = [a, b];
        var doc = new CalendarDocument { Daily = [Slot("daily")], Week = { [2] = [Slot("weekly")] },
            Days = { ["2026-12-30"] = [Slot("date")] }, Bindings = [new() { ChannelId = "a", TargetKey = "old-host", TaskId = "one" }] };
        var plan = ChannelRemovalPlan.Prepare(a, list, doc, today)!;
        Check(plan.Prompt.References.Count == 4 && plan.Prompt.EnabledToday == 1, "all rules and bindings, enabled today distinguished");
        Check(plan.Prompt.Targets[0].Key == TaskScopePlanner.KeepOrphan, "no implicit local reassignment");
        Check(!plan.TryProject(null, list, doc.Revision, out _, out _), "cancel");
        Check(!plan.TryProject("b", list, doc.Revision + 1, out _, out _), "revision stale");
        b.User = "replaced";
        Check(!plan.TryProject("b", list, doc.Revision, out _, out _), "replaced endpoint");
        b.User = "user-b";
        Check(plan.TryProject(TaskScopePlanner.KeepOrphan, list, doc.Revision, out var keep, out _) && keep is null,
            "keep orphan doesn't mutate queues, mode, binding or revisions");
        Check(plan.TryProject("b", list, doc.Revision, out var next, out _) && next!.Bindings.Count == 0 &&
            next.Daily.Single().Queues.Single().Finish == "disconnect" && next.Week[2][0].Queues[0].ChannelId == "b" &&
            next.Days["2026-12-30"][0].Queues[0].ChannelId == "b" && doc.Daily[0].Queues[0].ChannelId == "a",
            "all rule references reassigned, overrides not transferred, caller unmodified");
        var conflict = doc.Copy(); conflict.Week[2][0].Queues.Add(new() { ChannelId = "b" });
        Check(!ChannelRemovalPlan.Prepare(a, list, conflict, today)!.TryProject("b", list, 0, out _, out _), "refuse queue collision");

        foreach (var stage in new[] { "prepared", "config", "calendar" })
        {
            var dir = Directory.CreateTempSubdirectory("yomori-calendar-channel-");
            try
            {
                var cfg = Path.Combine(dir.FullName, "config.json");
                var v2 = Path.Combine(dir.FullName, "daily_orchestration.v2.json");
                var mgr = new ConfigManager(cfg);
                var settings = new AppConfig(); settings.Rdp.Channels = list;
                mgr.Save(settings);
                var onDisk = mgr.LoadExisting();
                var store = new CalendarStore(v2); Check(store.Save(doc.Copy(), 0), "seed");
                var x = onDisk.Rdp.Channels.Single(ch => ch.Id == "a");
                var current = ChannelRemovalPlan.Prepare(x, onDisk.Rdp.Channels, store.Read(), today)!;
                try
                {
                    ChannelRemovalFiles.Commit(cfg, current, x, "b", onDisk.Rdp.Channels,
                        s => { if (s == stage) throw new IOException("synthetic interruption"); });
                    throw new Exception("fault wasn't reached");
                }
                catch (IOException e) when (e.Message == "synthetic interruption") { }
                Check(ChannelRemovalFiles.Pending(cfg), "durable intent");
                ChannelRemovalFiles.Recover(cfg);
                Check(!ChannelRemovalFiles.Pending(cfg) && mgr.LoadExisting().Rdp.Channels.All(ch => ch.Id != "a") &&
                    store.Read().Days["2026-12-30"][0].Queues[0].ChannelId == "b", "pair recovered together");
                var rev = store.Read().Revision;
                ChannelRemovalFiles.Recover(cfg);
                Check(store.Read().Revision == rev, "no repeated write");
            }
            finally { dir.Delete(recursive: true); }
        }
    }
}
