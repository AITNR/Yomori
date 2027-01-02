using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Contracts;
using Yomori.Host;
using Yomori.Models;
using Yomori.Services;
using Yomori.Transport;

// Cloud-only Windows harness. No installed programs, live profile, network or dispatch.
internal static class Program
{
    private static readonly string Build = LocalPipe.Build;
    private const string Original = """
        {"theme":"dark","auto_start_tasks":true,"local_execution_enabled":true,"rdp":{"channels":[]},"tasks":[
          {"task_kind":"script","name":"同名脚本","script_path":"X:/fixture/a.exe","daily_plan_id":"repeat","order":1},
          {"task_kind":"wait","wait_seconds":12,"order":2},
          {"task_kind":"script","name":"同名脚本","script_path":"X:/fixture/b.exe","daily_plan_id":"repeat","order":3}]}
        """;
    private const string Existing = """
        {"SchemaVersion":2,"Revision":7,"CalendarMode":true,"Migrated":true,
         "Library":[{"Id":"chosen","Task":{"name":"目标定义","script_path":"X:/fixture/keep.exe"}},
                    {"Id":"archived","Archived":true,"Task":{"name":"同名脚本"}}],
         "Daily":[{"Id":"keep-slot","Time":"12:00","Queues":[]}],"Week":{"2":[]},"Days":{"2027-01-09":[]},
         "Runs":[{"Day":"2027-01-01","SlotId":"keep-slot","ChannelId":"","Token":"fixture-receipt","Status":"completed"}]}
        """;
    private static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new Exception($"Queue check failed at {line}");
    }
    private static void Reject(Action action, [CallerLineNumber] int line = 0)
    {
        try { action(); }
        catch (MigrationConflict) { return; }
        throw new Exception($"Expected rejection at {line}");
    }
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2027, 1, 2, 8, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Fixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("Yomori-Queue-Checks-").FullName;
        internal readonly Clock Clock = new();
        internal string User => Path.Combine(root, "合成用户");
        internal string App => Path.Combine(root, "旧 程序");
        internal string Data => Path.Combine(User, "Yomori");
        internal string Workspaces => Path.Combine(Data, "HostWorkspaces");
        internal string Config => Path.Combine(App, "config.json");
        internal string V2 => Path.Combine(App, "daily_orchestration.v2.json");
        internal string V1 => Path.Combine(App, "daily_orchestration.json");
        internal Fixture()
        {
            Directory.CreateDirectory(User);
            Directory.CreateDirectory(Path.Combine(App, "assets"));
            File.WriteAllText(Config, Original);
            File.WriteAllText(V2, Existing);
        }
        internal string Stamp() => MigrationStorage.Fingerprint(Directory.GetFiles(App, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(f => new { Name = Path.GetRelativePath(App, f), Digest = MigrationStorage.Stamp(f) }));
        internal MigrationStore Store(Action<string>? checkpoint = null) =>
            new(User, App, () => [], _ => { }, clock: Clock, checkpoint: checkpoint);
        internal MigrationResult Send(MigrationRequest request) => Store().Handle(request);
        internal MigrationResult Inspect() => Send(new(Build, "inspect"));
        internal MigrationRequest Map()
        {
            var scan = Inspect();
            var source = scan.Sources!.First();
            Check(scan.State == "choose" && source.NeedsMapping && source.Selectable);
            return new(Build, "map", Choice: source.Choice, Preview: scan.Preview);
        }
        internal MigrationRequest Preview()
        {
            var request = Map();
            var result = Send(request);
            var view = result.Queue!;
            Check(result.State == "map" && result.Preview == request.Preview && view.Revision == 7);
            Check(view.Rows.Select(r => r.Row).SequenceEqual(new[] { 0, 2 }) && view.Targets.Length == 1);
            var wire = JsonSerializer.Serialize(view);
            Check(!wire.Contains("X:/fixture") && !wire.Contains("chosen") && !wire.Contains("repeat"));
            return request with { Action = "preview-map", Queue = new(view.Source, view.SourceHash, view.Revision, view.Day,
                [new(0, view.Targets.Single().Key), new(2, "new")]) };
        }
        internal MigrationRequest Choose()
        {
            var request = Preview();
            var result = Send(request);
            Check(result.State == "map-review" && result.Sources!.Single().Tasks == 3 && result.Preview != request.Preview);
            return request with { Action = "select", QueueProof = result.Preview };
        }
        internal MigrationResult Confirm(string action, MigrationResult view) => Send(new(Build, action, Preview: view.Preview));
        internal void VerifyTarget(Guid id)
        {
            var folder = Path.Combine(Workspaces, id.ToString("N"));
            var calendar = new CalendarStore(Path.Combine(folder, "daily_orchestration.v2.json")).Read();
            Check(!calendar.CalendarMode && calendar.Revision == 9 && File.Exists(Path.Combine(folder, "recovery-hold.json")));
            Check(calendar.Daily.Count == 2 && calendar.Daily[0].Id == "keep-slot" && calendar.Daily[1].Time == null);
            Check(calendar.Days["2027-01-09"].Count == 0 && calendar.Week[2].Count == 0);
            Check(calendar.Runs.Single().Token == "fixture-receipt" && calendar.Library.Count == 3);
            var entries = calendar.Daily[1].Queues.Single().Entries;
            Check(entries.Count == 3 && entries[0].TaskId == "chosen" && entries[1].WaitSeconds == 12);
            Check(calendar.Library.Single(t => t.Id == "chosen").Task.Name == "目标定义");
            Check(calendar.Library.Single(t => t.Id == entries[2].TaskId).Task.ScriptPath == "X:/fixture/b.exe");
            Check(!JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "config.json")))!.AsObject().ContainsKey("tasks"));
        }
        public void Dispose() => Directory.Delete(root, true);
    }

    private static void ExplicitAndReadOnly()
    {
        using var f = new Fixture();
        var before = f.Stamp();
        var select = f.Choose();
        Check(!Directory.Exists(f.Data) && f.Stamp() == before);
        Reject(() => f.Send(select with { Queue = null, QueueProof = null }));
        var review = f.Send(select);
        Check(review.State == "review" && review.CanRevert);
        var ready = f.Confirm("accept", review);
        Check(ready.State == "ready" && f.Inspect().Target == ready.Target && before == f.Stamp());
        f.VerifyTarget(ready.Target!.Value);
    }

    private static void RejectBadInput()
    {
        using var f = new Fixture();
        var before = f.Stamp();
        var preview = f.Preview();
        var queue = preview.Queue!;
        var first = queue.Choices[0];
        foreach (var choices in new MigrationQueueChoice[][]
        {
            [], [first], [first, first], [new(1, "new"), new(2, "new")], [new(2, "new"), first],
            [new(0, MigrationStorage.Hash("definition:archived")), new(2, "new")],
            [new(0, "chosen"), new(2, "new")], Enumerable.Repeat(first, 257).ToArray()
        }) Reject(() => f.Send(preview with { Queue = queue with { Choices = choices } }));
        Reject(() => f.Send(preview with { Queue = queue with { SourceHash = new string('F', 64) } }));
        Reject(() => f.Send(preview with { Queue = queue with { Revision = 8 } }));
        Reject(() => f.Send(preview with { Queue = queue with { Day = queue.Day.AddDays(1) } }));
        Reject(() => f.Send(preview with { Action = "continue" }));
        Reject(() => f.Send(preview with { Requested = Guid.NewGuid() }));
        var select = f.Choose();
        Reject(() => f.Send(select with { QueueProof = new string('0', 64) }));
        Reject(() => f.Send(select with { Queue = queue with { Choices = [new(0, "new"), new(2, "new")] } }));
        Check(!Directory.Exists(Path.Combine(f.Data, "HostMigration")) ||
            !File.Exists(Path.Combine(f.Data, "HostMigration", "pending.bin")));
        Check(f.Stamp() == before);
        int verifications = 0;
        Reject(() => f.Store().Handle(select, () =>
        {
            if (++verifications == 2) f.Clock.Now = f.Clock.Now.AddDays(1);
        }));
        Check(verifications == 2 && !File.Exists(Path.Combine(f.Data, "HostMigration", "pending.bin")));
        Reject(() => f.Send(select));
        var current = f.Choose();
        File.AppendAllText(f.V2, " ");
        Reject(() => f.Send(current));
    }

    private static void Conflicts()
    {
        using var f = new Fixture();
        void Blocked()
        {
            var scan = f.Inspect();
            Check(!scan.Sources!.First().Selectable);
            Reject(() => f.Send(new(Build, "map", Choice: scan.Sources!.First().Choice, Preview: scan.Preview)));
        }
        File.WriteAllText(f.V2, Existing.Replace("completed", "pending"));
        Blocked();
        File.WriteAllText(f.V2, Existing);
        File.WriteAllText(f.Config, Original.Replace("\"wait_seconds\":12", "\"wait_seconds\":8000"));
        Blocked();
        File.WriteAllText(f.Config, Original.Replace("\"wait_seconds\":12", "\"wait_seconds\":12,\"future_option\":true"));
        Blocked();
        File.WriteAllText(f.Config, Original);
        var daily = new DailyPlanDocument();
        daily.Week[0].GetOrAdd("").TaskIds.Add("repeat");
        File.WriteAllBytes(f.V1, JsonSerializer.SerializeToUtf8Bytes(daily));
        Blocked();
        daily.Week[0] = new DailySchedule();
        daily.Days["2027-01-08"] = new DailySchedule();
        File.WriteAllBytes(f.V1, JsonSerializer.SerializeToUtf8Bytes(daily));
        Blocked();
        daily.Days.Clear();
        daily.Days["2027-01-09"] = new DailySchedule();
        File.WriteAllBytes(f.V1, JsonSerializer.SerializeToUtf8Bytes(daily));
        Check(f.Send(f.Preview()).State == "map-review");
        File.Delete(f.V1);
        File.WriteAllText(f.Config, Original.Replace("repeat", ""));
        Check(f.Send(f.Preview()).State == "map-review");
        File.WriteAllText(f.Config, Original.Replace("repeat", "chosen").Replace("\"chosen\",\"order\":3", "\"fresh\",\"order\":3"));
        Check(f.Send(f.Preview()).State == "map-review");
        File.WriteAllText(f.Config, """{"theme":"dark","tasks":[]}""");
        var clean = f.Inspect();
        Check(!clean.Sources!.Single().NeedsMapping);
        Reject(() => f.Send(new(Build, "map", Choice: clean.Sources!.Single().Choice, Preview: clean.Preview)));
    }

    private static void Recovery()
    {
        foreach (var stage in new[] { "frozen", "converted", "prepared", "published", "bound" })
        {
            using var f = new Fixture();
            var stamp = f.Stamp();
            var request = f.Choose();
            try { f.Store(s => { if (s == stage) throw new TimeoutException(); }).Handle(request); throw new Exception(stage); }
            catch (TimeoutException) { }
            var recover = f.Inspect();
            Check(recover.CanRevert && recover.State == (stage == "bound" ? "review" : "recover"));
            Reject(() => f.Send(request));
            Reject(() => f.Send(request with { Action = "continue", Preview = recover.Preview }));
            f.Clock.Now = f.Clock.Now.AddDays(1);
            var review = stage == "bound" ? recover : f.Confirm("continue", recover);
            Check(review.State == "review" && f.Stamp() == stamp);
            if (stage == "published") Check(f.Confirm("revert", review).State == "reverted" && f.Stamp() == stamp);
            else f.VerifyTarget(f.Confirm("accept", review).Target!.Value);
        }
    }

    private static void SourcesAndLegacyJournal()
    {
        using var f = new Fixture();
        var extra = Path.Combine(f.Workspaces, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extra);
        File.WriteAllText(Path.Combine(extra, "config.json"), Original);
        File.WriteAllText(Path.Combine(extra, "daily_orchestration.v2.json"), Existing);
        var request = f.Choose();
        var other = f.Inspect().Sources![1];
        Reject(() => f.Send(request with { Choice = other.Choice }));
        Reject(() => f.Send(request with { Choice = other.Choice, Queue = request.Queue! with { Source = other.Choice } }));
        // Simulate a previous version which only wrote its capture journal.
        var captured = LegacyQueueRetirement.Upgrade(f.Config, new DateOnly(2026, 12, 30));
        Check(!captured.Complete && captured.Backup != null);
        var digest = f.Stamp();
        var review = f.Send(f.Choose());
        Check(review.State == "review" && f.Confirm("revert", review).State == "reverted" && f.Stamp() == digest);
        File.WriteAllText(Path.Combine(captured.Backup!, "explicit-row-mappings.json"), "{}");
        Check(!f.Inspect().Sources!.First().NeedsMapping);
    }

    private static void ExistingHostAndPreviousBinding()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid();
        var existing = Path.Combine(f.Workspaces, id.ToString("N"));
        Directory.CreateDirectory(existing);
        var config = Path.Combine(existing, "config.json");
        var calendar = Path.Combine(existing, "daily_orchestration.v2.json");
        File.WriteAllText(config, Original);
        File.WriteAllText(calendar, Existing.Replace("completed", "uncertain"));
        var binding = new Yomori.WorkspaceLaunchStore.Binding(f.User, f.App);
        binding.SetDefault(id);
        Reject(() => f.Send(f.Map()));
        File.WriteAllText(calendar, Existing);
        var scan = f.Inspect();
        var take = new MigrationRequest(Build, "map", Choice: scan.Sources![1].Choice, Preview: scan.Preview);
        var view = f.Send(take).Queue!;
        var preview = take with { Action = "preview-map", Queue = new(view.Source, view.SourceHash, view.Revision, view.Day,
            [new(0, view.Targets.Single().Key), new(2, "new")]) };
        var proof = f.Send(preview).Preview;
        var review = f.Send(preview with { Action = "select", QueueProof = proof });
        Check(review.State == "review" && review.CanRevert);
        f.VerifyTarget(id);
        Check(f.Confirm("revert", review).State == "reverted");
        Check(File.ReadAllText(config) == Original && File.ReadAllText(calendar) == Existing && binding.Matches(id));
    }

    private static void UnmappedEnvelope()
    {
        using var f = new Fixture();
        File.WriteAllText(f.Config, """{"theme":"dark","local_execution_enabled":true}""");
        var scan = f.Inspect();
        var origin = scan.Sources!.Single();
        Check(!origin.NeedsMapping && !JsonSerializer.Serialize(origin).Contains("NeedsMapping"));
        var review = f.Send(new(Build, "select", Choice: origin.Choice, Preview: scan.Preview));
        var pending = MigrationStorage.Read<JsonObject>(Path.Combine(f.Data, "HostMigration", "pending.bin"))!;
        Check(!pending.ContainsKey("Queue") && pending["Source"]!["View"]!["NeedsMapping"] == null);
        Check(f.Inspect().Preview == review.Preview && f.Confirm("revert", review).State == "reverted");
    }

    private static void Main()
    {
        ExplicitAndReadOnly();
        RejectBadInput();
        Conflicts();
        Recovery();
        SourcesAndLegacyJournal();
        ExistingHostAndPreviousBinding();
        UnmappedEnvelope();
        Console.WriteLine("PASS explicit startup mapping, source and revision guards, conflict isolation, replay and withdrawal");
    }
}
