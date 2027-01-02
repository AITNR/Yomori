using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Contracts;
using Yomori.Host;
using Yomori.Transport;
using Binding = Yomori.WorkspaceLaunchStore.Binding;

static partial class Program
{
    private static readonly string Build = LocalPipe.Build;
    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new Exception($"Assertion at {line}");
    }
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    private sealed class Data : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("Yomori-Migration-Synthetic-").FullName;
        internal string User => Path.Combine(_root, "测试用户");
        internal string App => Path.Combine(_root, "旧 程序");
        internal string Folders => Path.Combine(User, "Yomori", "HostWorkspaces");
        internal string Source => Path.Combine(App, "config.json");
        internal string Calendar => Path.Combine(App, "daily_orchestration.v2.json");
        internal string Target(Guid id) => Path.Combine(Folders, id.ToString("N"));
        internal Binding Binding => new(User, App);
        internal Data()
        {
            Directory.CreateDirectory(User);
            Directory.CreateDirectory(Path.Combine(App, "assets"));
        }
        internal void Legacy()
        {
            File.WriteAllText(Source, """{"theme":"dark","rdp":{"channels":[]},"future":{"flag":false},"local_execution_enabled":false,"prefer_mirrorchyan_for_scripts":false}""");
            File.WriteAllText(Calendar, """{"SchemaVersion":2,"Revision":4,"CalendarMode":true,"Library":[],"Days":{},"Week":{},"Daily":[],"Bindings":[],"Runs":[{"Token":"record","SlotId":"retired","ChannelId":"","Day":"2026-11-02","Status":"completed"}],"futureCalendarSetting":true}""");
        }
        internal Guid Existing(bool bind = false)
        {
            Guid id = Guid.NewGuid();
            Directory.CreateDirectory(Target(id));
            File.WriteAllText(Path.Combine(Target(id), "config.json"), """{"theme":"light","local_execution_enabled":true}""");
            File.WriteAllText(Path.Combine(Target(id), ".host.lock"), "");
            if (bind) Binding.SetDefault(id);
            return id;
        }
        internal MigrationStore Store(Action<string>? signal = null, Action<Guid>? startup = null) => new(User, App, () => [], startup ?? (_ => { }), checkpoint: signal);
        internal MigrationResult Probe() => Store().Handle(new(Build, "inspect"));
        internal MigrationRequest Choose(int index = 0)
        {
            var view = Probe();
            Check(view.State == "choose");
            return new(Build, "select", Choice: view.Sources![index].Choice, Preview: view.Preview);
        }
        internal MigrationResult Perform(string action, MigrationResult view) => Store().Handle(new(Build, action, Preview: view.Preview));
        public void Dispose() => Directory.Delete(_root, true);
    }
private static void Transfers()
    {
        using (var data = new Data())
        {
            var initial = data.Existing(true);
            Check(data.Probe().Target == initial);
            Check(data.Store().Handle(new(Build, "match", Requested: Guid.NewGuid())).State == "unavailable");
            Check(data.Store().Handle(new(Build, "match", Requested: initial)).Target == initial);
            data.Legacy();
            var next = data.Existing();
            var preview = data.Probe();
            Check(preview.Sources!.Length == 3);
            Check(!JsonSerializer.Serialize(preview).Contains(next.ToString("N"), StringComparison.OrdinalIgnoreCase));
            var choice = preview.Sources.Single(s => s.Choice == MigrationStorage.Hash(data.Target(next).ToUpperInvariant()));
            var request = new MigrationRequest(Build, "select", Choice: choice.Choice, Preview: preview.Preview);
            using (File.Open(Path.Combine(data.Target(initial), ".host.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Reject<IOException>(() => data.Store().Handle(request));
            Check(data.Binding.Matches(initial));
            var review = data.Store().Handle(request);
            Check(review.State == "review" && !data.Binding.Matches(next));
            Reject<MigrationConflict>(() => data.Store().Enter(next, []));
            Check(data.Perform("revert", review).State == "reverted");
            Check(data.Binding.Matches(initial) && !File.Exists(Path.Combine(data.Target(next), "recovery-hold.json")));
            review = data.Store().Handle(request);
            var result = data.Perform("accept", review);
            Check(result.Target == next && data.Binding.Matches(next) && data.Probe().Target == next);
            Reject<MigrationConflict>(() => data.Store().Enter(initial, []));
            using var running = data.Store().Enter(next, []);
            Reject<MigrationConflict>(() => data.Store().Enter(next, []));
            Check(data.Probe().Target == next);
        }
        using (var data = new Data())
        {
            var empty = data.Binding.GetOrCreate();
            Check(data.Probe().Sources!.Single() is { Selectable: false });
            data.Legacy();
            var request = data.Choose();
            Check(!data.Binding.Matches(empty));
            File.AppendAllText(data.Source, " ");
            Reject<MigrationConflict>(() => data.Store().Handle(request));
            Check(!Directory.Exists(data.Folders));
            var review = data.Store().Handle(data.Choose());
            Check(data.Perform("revert", review).State == "reverted");
            Check(data.Binding.GetOrCreate() == empty && !Directory.EnumerateDirectories(data.Folders).Any());
        }
        using (var data = new Data())
        {
            data.Legacy();
            File.WriteAllText(data.Source, "broken");
            Reject<JsonException>(() => data.Probe());
            File.WriteAllText(data.Source, """{"theme":"light","password":"synthetic"}""");
            Reject<MigrationConflict>(() => data.Probe());
            Check(!Directory.Exists(data.Folders));
            File.Delete(data.Source);
            Reject<MigrationConflict>(() => data.Probe());
        }
        Console.WriteLine("PASS direct attach, multiple choices, locks, rollback, stale and damaged source");
    }

    private static void Crashes()
    {
        foreach (string step in new[] { "frozen", "backed-up", "converted", "verified", "prepared", "moved", "published", "owner", "binding", "bound" })
        {
            using var data = new Data();
            data.Legacy();
            var request = data.Choose();
            var store = data.Store(stage => { if (stage == step) throw new TimeoutException(); });
            Reject<TimeoutException>(() => store.Handle(request));
            var pending = data.Probe();
            Check(pending.State == (step == "bound" ? "review" : "recover"));
            Reject<MigrationConflict>(() => data.Store().Handle(request));
            if (pending.State == "recover") pending = data.Perform("continue", pending);
            var result = data.Perform("accept", pending);
            Check(data.Probe().Target == result.Target && Directory.EnumerateDirectories(data.Folders).Count() == 1);
        }
        using (var data = new Data())
        {
            data.Legacy();
            var request = data.Choose();
            bool lost = false;
            var store = data.Store(stage => { if (stage == "prepared") lost = true; });
            Reject<UnauthorizedAccessException>(() => store.Handle(request, () => { if (lost) throw new UnauthorizedAccessException(); }));
            Check(data.Probe().State == "recover" && !Directory.EnumerateDirectories(data.Folders).Any());
            File.AppendAllText(data.Source, " ");
            Reject<MigrationConflict>(() => data.Perform("continue", data.Probe()));
            Check(data.Perform("revert", data.Probe()).State == "reverted");
        }
        Console.WriteLine("PASS ten crash boundaries, lost client, stale recovery and no double import");
    }

    private static void Queue()
    {
        using var data = new Data();
        File.WriteAllText(data.Source, """{"theme":"dark","local_execution_enabled":true,"tasks":[{"name":"样本","daily_plan_id":"sample","task_kind":"script","script_path":"C:/unavailable/synthetic.exe"}],"auto_start_tasks":true,"extra":17}""");
        File.WriteAllText(data.Calendar, """{"SchemaVersion":2,"Revision":2,"Library":[],"Daily":[],"Week":{"2":[]},"Days":{},"Runs":[],"Bindings":[]}""");
        var request = data.Choose();
        var preview = data.Store().Handle(request);
        Check(preview.Sources!.Single().Tasks == 1);
        var result = data.Perform("accept", preview);
        var path = data.Target(result.Target!.Value);
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(path,"config.json")))!;
        var calendar = JsonNode.Parse(File.ReadAllText(Path.Combine(path,"daily_orchestration.v2.json")))!;
        Check(config["extra"]!.GetValue<int>() == 17 && config["auto_start_tasks"] == null && config["tasks"] == null);
        Check(calendar["Library"]!.AsArray().Count == 1 && calendar["Week"]!["2"]!.AsArray().Count == 0);
        Check(data.Probe().Target == result.Target && File.ReadAllText(data.Source).Contains("auto_start_tasks"));
        Console.WriteLine("PASS V2 and legacy queue preserve rest days and suppress autostart");
    }
    private static void ArchiveAndExit()
    {
        using var data = new Data();
        data.Legacy();
        Check(!HostMigrationHistory.Batches(data.App).Any() && !HostMigrationHistory.Summaries(data.App).Any());
        Check(!Directory.Exists(Path.Combine(data.App, "legacy-history")));
        string stats = Directory.CreateDirectory(Path.Combine(data.App, "runtime_stats")).FullName;
        const string rows = """[{"SessionId":"batch","TaskName":"样本","ElapsedSeconds":11}]""";
        File.WriteAllText(Path.Combine(stats, "session_a.json"), rows);
        File.WriteAllText(Path.Combine(stats, "session_b.json"), rows);
        File.WriteAllText(Path.Combine(stats, "runtime_history.json"), """{"样本":{"Count":1,"TotalSeconds":11}}""");
        var preview = data.Store().Handle(data.Choose());
        Guid id = data.Perform("accept", preview).Target!.Value;
        string target = data.Target(id);
        var batch = HostMigrationHistory.Batches(target).Single();
        var summary = HostMigrationHistory.Summaries(target).Single();
        Check(batch.Origin == summary.Origin && batch.Rows.Single().ElapsedSeconds == 11 && summary.Totals.Single().Value.Count == 1);
        Check(!Directory.EnumerateFiles(Path.Combine(target, "legacy-history")).Any(path => File.ReadAllText(path).Contains("样本")));
        var store = data.Store();
        var epoch = Guid.NewGuid();
        var request = new MigrationRequest(Build, "rollback-preview", Requested: id, ExitEpoch: epoch);
        using (store.Enter(id, []))
        {
            Reject<MigrationConflict>(() => data.Store().Handle(request));
            File.WriteAllText(Path.Combine(target, ".host.lock"), "");
            store.RecordExit(id, epoch);
        }
        string proof = Path.Combine(data.User, "Yomori", "HostMigration", "stopped.bin");
        Check(File.Exists(proof));
        Reject<MigrationConflict>(() => store.Handle(request with { ExitEpoch = Guid.NewGuid() }));
        Reject<MigrationConflict>(() => store.Handle(request)); // no independently verified portable package
        using (store.Enter(id, [])) Check(!File.Exists(proof));
        Reject<MigrationConflict>(() => store.Handle(request)); // simulated crash after reacquiring the lease
        Check(data.Binding.Matches(id));
        Console.WriteLine("PASS encrypted deduplicated history, exit witness, epoch, package and invalidation");
    }

    private static void ManualAndInterruptedUpgrade()
    {
        using var data = new Data();
        var manual = Directory.CreateDirectory(Path.Combine(data.User, "旧副本")).FullName;
        File.WriteAllText(Path.Combine(manual, "config.json"), """{"theme":"light","local_execution_enabled":false}""");
        var view = data.Store().Handle(new(Build, "inspect", manual));
        var preview = data.Store().Handle(new(Build, "select", manual, view.Sources!.Single().Choice, view.Preview));
        var id = data.Perform("accept", preview).Target!.Value;
        Check(data.Probe().Target == id);
        var cfg = Path.Combine(data.Target(id), "config.json");
        File.WriteAllText(cfg, """{"theme":"dark","local_execution_enabled":true,"auto_start_tasks":true,"tasks":[]}""");
        var choice = data.Choose(1);
        Reject<TimeoutException>(() => data.Store(stage => { if (stage == "parked") throw new TimeoutException(); }).Handle(choice));
        Check(!data.Binding.Matches(id));
        var resumed = data.Perform("continue", data.Probe());
        Check(data.Perform("accept", resumed).Target == id && data.Binding.Matches(id));
        Check(!File.ReadAllText(cfg).Contains("auto_start_tasks"));
        Console.WriteLine("PASS remembered manually selected source and identity-preserving upgrade across interruption");
    }

    private static void VerifyPackage(string portable, string trusted, string root)
    {
        var package = MigrationPackage.Check(portable, trusted);
        Check(!package.Monolith && StringComparer.OrdinalIgnoreCase.Equals(package.Sha256, trusted));
        Check(package.Manifest.ContainsKey("Yomori.exe") && package.Manifest.ContainsKey("Yomori.dll"));
        Check(package.Manifest.ContainsKey("server/Yomori.Host.exe") && package.Manifest.ContainsKey("client/Yomori.Control.exe"));
        // The packaged Host and Control must pass inspection without loose assembly fallbacks.
        Check(!package.Manifest.ContainsKey("server/Yomori.Host.dll") && !package.Manifest.ContainsKey("client/Yomori.Control.dll"));
        package.VerifyInstalled(root);
        var installed = MigrationStorage.Files(root)
            .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'));
        Check(package.Manifest.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(installed));

        string wrong = (trusted[0] == '0' ? '1' : '0') + trusted[1..];
        Reject<MigrationConflict>(() => MigrationPackage.Check(portable, wrong));
        Console.WriteLine($"PASS offline package and installed manifest ({package.Manifest.Count} files)");
    }

    static void Main(string[] args)
    {
        if (args is ["--verify-package", var portable, var trusted, var root])
        {
            try { VerifyPackage(portable, trusted, root); }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Offline package check failed ({error.GetType().Name})");
                Environment.ExitCode = 1;
            }
            return;
        }
        Check(args.Length == 0);
        using (var data = new Data())
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(data.App)!, "config.json"), "unrelated");
            var empty = data.Probe();
            Check(empty.State == "new" && !Directory.Exists(data.Folders));
            var start = data.Perform("initialize", empty);
            Check(start is { State: "ready", Target: not null } && data.Probe().Target == start.Target);
            Check(data.Binding.Matches(start.Target!.Value));
        }
        Console.WriteLine("PASS fresh install and assets boundary");
        using (var data = new Data())
        {
            data.Legacy();
            byte[] old = File.ReadAllBytes(data.Source);
            var choice = data.Choose();
            Check(!Directory.Exists(data.Folders));
            var review = data.Store().Handle(choice);
            Check(review.State == "review" && review.Sources!.Single().Claims == 1);
            var result = data.Perform("accept", review);
            Check(result.Target != null && data.Probe().Target == result.Target);
            string path = data.Target(result.Target!.Value);
            Check(File.ReadAllBytes(data.Source).SequenceEqual(old) && File.ReadAllBytes(Path.Combine(path, "config.json")).SequenceEqual(old));
            var calendar = JsonNode.Parse(File.ReadAllText(Path.Combine(path, "daily_orchestration.v2.json")))!;
            Check(calendar["CalendarMode"]!.GetValue<bool>() == false && calendar["Revision"]!.GetValue<long>() == 5 && calendar["futureCalendarSetting"]!.GetValue<bool>());
            Check(File.Exists(Path.Combine(path, "recovery-hold.json")));
            Reject<MigrationConflict>(() => data.Store().Enter(result.Target.Value, ["--allow-local"]));
        }
        Console.WriteLine("PASS legacy copy, claims, pause and unknown fields");
        Transfers();
        Crashes();
        Queue();
        ArchiveAndExit();
        ManualAndInterruptedUpgrade();
        BridgeHistoryChecks();
    }
}
