using System.Text.Json;
using Microsoft.UI.Dispatching;
using Yomori.Models;
using Yomori.Services;

internal static class WorkingSetTrimChecks
{
    public static void CheckConnectionTiming()
    {
        using var f = new Fixture();
        f.Now = 30 * 60_000;
        Expect(f.Dispatcher.Timer is null, "Elapsed idle time alone must not arm a timer.");

        f.Connect();
        Expect(f.Timer.Interval == TimeSpan.FromSeconds(18) && !f.Timer.IsRepeating,
            "A successful connection must arm one non-repeating 18-second timer.");
        var oldTick = f.Timer.CaptureTick();
        f.Now += 6_000;
        f.Connect();

        f.Now += 12_000;
        oldTick();
        Expect(f.TrimTimes.Count == 0 && f.Timer.Interval == TimeSpan.FromSeconds(6),
            "A queued tick from the first channel must respect the latest channel's deadline.");
        f.Now += 5_999;
        f.Timer.Fire();
        Expect(f.TrimTimes.Count == 0, "The timer must not trim before the deadline.");
        f.Now++;
        f.Timer.Fire();
        Expect(f.TrimTimes.SequenceEqual(new[] { f.Now }), "Two connections must yield exactly one trim.");
        Expect(f.Logs.Count == 3 && f.Logs[1].Contains("再等 18 秒", StringComparison.Ordinal) &&
            f.Logs[2].Contains("已请求回收工作集", StringComparison.Ordinal),
            "The merged request must log rearming and the result.");
        oldTick();
        f.Now += 30 * 60_000;
        f.Timer.Fire();
        Expect(f.TrimTimes.Count == 1, "An old tick or later idle time must not repeat the trim.");

        f.Connect();
        f.Now += 18_000;
        f.Timer.Fire();
        Expect(f.TrimTimes.Count == 2, "A later successful connection must get a new automatic trim.");
    }

    public static void CheckQueuedConnections()
    {
        using var f = new Fixture();
        f.Dispatcher.HasThreadAccess = false;
        f.Connect(); // At t=0; older event reaches the UI later.
        f.Now = 6_000;
        f.Dispatcher.HasThreadAccess = true;
        f.Connect();
        f.Now = 10_000;
        f.Dispatcher.Drain();
        Expect(f.Logs.Count == 1, "An older queued connection must not replace the latest one.");

        f.Now = 12_000;
        f.Dispatcher.HasThreadAccess = false;
        f.Connect(static () => false); // The source was disconnected or replaced before delivery.
        f.Dispatcher.Drain();
        Expect(f.Logs.Count == 1, "A retired connection event must not rearm the timer.");
        f.Now = 24_000;
        f.Timer.Fire();
        Expect(f.TrimTimes.SequenceEqual(new[] { f.Now }), "Use the latest valid event's original timestamp.");

        using var delayed = new Fixture();
        delayed.Dispatcher.HasThreadAccess = false;
        delayed.Connect();
        delayed.Now = 5_000;
        delayed.Dispatcher.Drain();
        Expect(delayed.Timer.Interval == TimeSpan.FromSeconds(13),
            "UI queue delay must not restart the entire delay.");
    }

    public static void CheckCancellationAndDisposal()
    {
        using var f = new Fixture();
        f.Enabled = false;
        f.Connect();
        f.Enabled = true;
        Expect(f.Dispatcher.Timer is null, "Re-enabling must not schedule old connections.");

        f.Dispatcher.HasThreadAccess = false;
        f.Connect();
        f.Enabled = false;
        f.Scheduler.Cancel();
        f.Enabled = true;
        f.Dispatcher.Drain();
        Expect(f.Dispatcher.Timer is null, "A queued event from before disabling must be discarded.");

        f.Connect();
        var cancelledTick = f.Timer.CaptureTick();
        f.Enabled = false;
        f.Scheduler.Cancel();
        f.Enabled = true;
        f.Now += 18_000;
        cancelledTick();
        Expect(f.TrimTimes.Count == 0 && !f.Timer.IsRunning, "Closing the switch must cancel an armed timer and any queued tick.");

        f.Connect();
        f.Enabled = false;
        f.Now += 18_000;
        f.Timer.Fire();
        Expect(f.TrimTimes.Count == 0, "The enabled state must be checked again just before trimming.");
        f.Scheduler.Cancel();
        f.Enabled = true;
        f.Now++;
        f.Connect();
        f.Dispatcher.HasThreadAccess = false;
        f.Enabled = false;
        f.Scheduler.Cancel();
        f.Dispatcher.HasThreadAccess = true;
        f.Enabled = true;
        f.Now++;
        f.Connect();
        f.Dispatcher.Drain(); // The earlier queued cancel must not clear the newer waiting request.
        f.Now += 18_000;
        f.Timer.Fire();
        Expect(f.TrimTimes.Count == 1, "A stale cancel cannot clear a later valid connection.");

        f.Now++;
        f.Connect();
        var exitTick = f.Timer.CaptureTick();
        f.Dispatcher.HasThreadAccess = false;
        f.Scheduler.Dispose();
        f.Now += 18_000;
        exitTick();
        f.Dispatcher.Drain();
        f.Connect();
        exitTick();
        Expect(f.TrimTimes.Count == 1 && !f.Timer.IsRunning, "Exit must prevent late ticks and new requests.");
    }

    public static void CheckConfigCompatibility()
    {
        const string key = "trim_working_set_on_idle";
        foreach (var (json, enabled) in new[]
        {
            ("{}", true),
            ("{\"trim_working_set_on_idle\":true}", true),
            ("{\"trim_working_set_on_idle\":false}", false),
        })
        {
            var config = JsonSerializer.Deserialize<AppConfig>(json)!;
            config.Sanitize();
            Expect(config.TrimWorkingSetOnIdle == enabled, $"Old setting did not load: {json}");
            var copy = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(System.Text.Json.JsonSerializer.Serialize(config))!;
            Expect(copy.TrimWorkingSetOnIdle == enabled, $"Config clone changed the setting: {json}");
            using var saved = JsonDocument.Parse(JsonSerializer.Serialize(copy));
            Expect(saved.RootElement.GetProperty(key).GetBoolean() == enabled, "Saving must retain the legacy key and value.");
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : IDisposable
    {
        public DispatcherQueue Dispatcher { get; } = new();
        public DispatcherQueueTimer Timer => Dispatcher.Timer ?? throw new InvalidOperationException("No timer was armed.");
        public List<long> TrimTimes { get; } = new();
        public List<string> Logs { get; } = new();
        public WorkingSetTrimScheduler Scheduler { get; }
        public long Now { get; set; }
        public bool Enabled { get; set; } = true;

        public Fixture() => Scheduler = new(Dispatcher, Logs.Add, () => Enabled, () => Now,
            _ =>
            {
                TrimTimes.Add(Now);
                return (100L, (long?)80L);
            });

        public void Connect(Func<bool>? isCurrent = null) => Scheduler.NotifyConnected("test connection", isCurrent ?? (static () => true));
        public void Dispose() => Scheduler.Dispose();
    }
}
