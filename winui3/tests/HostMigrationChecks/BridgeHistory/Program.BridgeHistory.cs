using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Yomori.Contracts;
using Yomori.Host;

static partial class Program
{
    private const string BridgeRows = """[{"Time":"2026-09-10 09:30:00","TaskName":"bridge-only","ElapsedSeconds":11}]""";
    private const string SlotRows = """[{"Time":"2026-09-10 09:30:00","SessionId":"same-session","TaskName":"slot","ElapsedSeconds":19}]""";
    private const string BridgeTotals = """{"bridge-only":{"count":7,"totalSeconds":81}}""";
    private const string SlotTotals = """{"slot":{"Count":2,"TotalSeconds":38}}""";

    private sealed class HistoryClock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(2026, 9, 11, 12, 0, 0, TimeSpan.Zero);
    }

    // Data creates a fresh temporary tree with an assets boundary on every construction.
    // Recreate the store on each operation with the same explicit test root.
    private sealed class BridgeFixture : IDisposable
    {
        internal readonly Data Tree = new();
        internal string History => Path.Combine(Tree.User, "history-fixture");
        internal string BridgeRoot => Path.Combine(History, "rdp");
        internal string Bridge => Path.Combine(BridgeRoot, "fixture");
        internal string Run => Path.Combine(Bridge, "runtime_runs", "run-" + new string('a', 64) + ".json");
        internal string Stats => Path.Combine(Bridge, "stats.json");
        internal string Slot(string name) => Path.Combine(History, name, "runtime_stats", "fixture", "session_copy.json");
        internal string State => Path.Combine(Tree.User, "Yomori", "HostMigration");
        internal string Pending => Path.Combine(State, "pending.bin");
        internal string BindingFile => Path.Combine(Tree.User, "Yomori", "WorkspaceLaunch",
            MigrationStorage.Hash(Tree.App.ToUpperInvariant()), "default.id");

        internal BridgeFixture()
        {
            File.WriteAllText(Tree.Source, """{"rdp":{"channels":[{"id":"old-channel","host":"127.0.0.2","user":"fixture","enabled":true}]}}""");
            Directory.CreateDirectory(History);
        }

        internal void SeedBridge()
        {
            Put(Run, BridgeRows);
            Put(Stats, BridgeTotals);
        }

        internal MigrationStore Store(Action<string>? checkpoint = null) => new(Tree.User, Tree.App,
            () => [], _ => { }, checkCredentials: false, clock: new HistoryClock(), checkpoint: checkpoint,
            syntheticHistoryRoot: History);

        internal MigrationResult Inspect() => Store().Handle(new(Build, "inspect"));
        internal MigrationResult Act(string action, MigrationResult view) =>
            Store().Handle(new(Build, action, Preview: view.Preview));

        internal MigrationRequest Choose()
        {
            var view = Inspect();
            var source = view.Sources!.Single(s => s.Choice == MigrationStorage.Hash(Tree.App.ToUpperInvariant()));
            Check(view.State == "choose" && source.Selectable && view.Preview != null);
            return new(Build, "select", Choice: source.Choice, Preview: view.Preview);
        }

        internal MigrationResult Interrupt(string step)
        {
            var request = Choose();
            var store = Store(stage => { if (stage == step) throw new TimeoutException(step); });
            Reject<TimeoutException>(() => store.Handle(request));
            var view = Inspect();
            Check(view.CanRevert && view.State == (step == "bound" ? "review" : "recover"));
            return view;
        }

        internal string Accept(MigrationResult view)
        {
            if (view.State == "recover") view = Act("continue", view);
            Check(view.State == "review");
            var result = Act("accept", view);
            Check(result.State == "ready" && result.Target != null && !File.Exists(Pending));
            var id = result.Target!.Value;
            Check(Tree.Binding.Matches(id) && Directory.EnumerateDirectories(Tree.Folders).Single() == Tree.Target(id));
            return Tree.Target(id);
        }

        internal void Revert(MigrationResult view, Guid? prior = null)
        {
            Check(File.Exists(Pending) && Act("revert", view).State == "reverted");
            Check(!File.Exists(Pending) && !File.Exists(Path.Combine(State, "owner.bin")));
            var remaining = Directory.EnumerateDirectories(Tree.Folders);
            if (prior is Guid id) Check(Tree.Binding.Matches(id) && remaining.Single() == Tree.Target(id));
            else Check(!remaining.Any() && !File.Exists(BindingFile));
        }

        public void Dispose()
        {
            // Refuse recursive cleanup if a failed junction teardown left a reparse point.
            _ = MigrationStorage.Exists(BridgeRoot, directory: true);
            Tree.Dispose();
        }
    }

    private static void Put(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }

    private static void CheckBridgeArchive(string workspace)
    {
        var batch = HostMigrationHistory.Batches(workspace).Single();
        var summary = HostMigrationHistory.Summaries(workspace).Single();
        Check(batch.Origin == summary.Origin && batch.Rows.Single() is
            { SessionId: "", TaskName: "bridge-only", ElapsedSeconds: 11 });
        Check(batch.BatchKey == MigrationStorage.Fingerprint(new { origin = batch.Origin, archive = new string('A', 64) }));
        Check(summary.Totals.Single().Key == "bridge-only" && summary.Totals["bridge-only"] is { Count: 7, TotalSeconds: 81 });
        Check(!Directory.Exists(Path.Combine(workspace, "operations")));
    }

    private static void BridgeRestarts()
    {
        foreach (var step in new[] { "frozen", "prepared", "published", "bound" })
        {
            using var f = new BridgeFixture();
            f.SeedBridge();
            var before = MigrationStorage.Stamp(f.Run);
            var workspace = f.Accept(f.Interrupt(step));
            CheckBridgeArchive(workspace);
            Check(MigrationStorage.Stamp(f.Run) == before && File.ReadAllText(f.Stats) == BridgeTotals);
            var archive = Path.Combine(workspace, "legacy-history");
            var saved = MigrationStorage.Files(archive).Select(MigrationStorage.Stamp).ToArray();
            File.WriteAllText(f.Run, "[]");
            using (File.Open(f.Stats, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var again = f.Inspect();
                Check(again.State == "ready" && again.Target != null && f.Tree.Target(again.Target.Value) == workspace);
                Check(saved.SequenceEqual(MigrationStorage.Files(archive).Select(MigrationStorage.Stamp)));
                CheckBridgeArchive(workspace);
            }
            Console.WriteLine($"PASS bridge history restart after {step} and stable cutover");
        }
    }

    private static void BridgeCopies()
    {
        // Both agent slots and the app copy contain the same session. A bridge summary
        // wins independently of which feed supplies the rows.
        foreach (bool bridgeDetail in new[] { false, true })
        {
            using var f = new BridgeFixture();
            Put(f.Stats, BridgeTotals);
            if (bridgeDetail) Put(f.Run, BridgeRows);
            Put(f.Slot("agent"), SlotRows);
            Put(f.Slot("agent_b"), SlotRows);
            Put(Path.Combine(Path.GetDirectoryName(f.Slot("agent"))!, "runtime_history.json"), SlotTotals);
            Put(Path.Combine(f.Tree.App, "runtime_stats", "fixture", "session_local.json"), SlotRows);
            var workspace = f.Accept(f.Store().Handle(f.Choose()));
            if (bridgeDetail) CheckBridgeArchive(workspace);
            else
            {
                var batch = HostMigrationHistory.Batches(workspace).Single();
                var summary = HostMigrationHistory.Summaries(workspace).Single();
                Check(batch.Origin == summary.Origin && batch.Rows.Single() is
                    { SessionId: "same-session", TaskName: "slot", ElapsedSeconds: 19 });
                Check(summary.Totals.Single().Value is { Count: 7, TotalSeconds: 81 });
            }
        }
        using (var f = new BridgeFixture())
        {
            Put(f.Stats, BridgeTotals);
            var workspace = f.Accept(f.Store().Handle(f.Choose()));
            Check(!HostMigrationHistory.Batches(workspace).Any());
            Check(HostMigrationHistory.Summaries(workspace).Single().Totals["bridge-only"].Count == 7);
        }
        using (var f = new BridgeFixture())
        {
            Put(f.Slot("agent_b"), SlotRows);
            var workspace = f.Accept(f.Store().Handle(f.Choose()));
            Check(HostMigrationHistory.Batches(workspace).Single().Rows.Single().SessionId == "same-session");
            Check(!HostMigrationHistory.Summaries(workspace).Any());
        }
        using (var f = new BridgeFixture())
        {
            Put(f.Slot("agent"), SlotRows);
            Put(f.Slot("agent_b"), SlotRows.Replace("19", "33"));
            var request = f.Choose();
            Reject<MigrationConflict>(() => f.Store().Handle(request));
            var pending = f.Inspect();
            Check(pending.State == "recover");
            f.Revert(pending);
        }
        // A command digest can identify only one origin even when both files are identical.
        using (var f = new BridgeFixture())
        {
            Put(f.Tree.Source, """
                {"rdp":{"channels":[
                    {"id":"first","host":"127.0.0.2","user":"fixture","enabled":true},
                    {"id":"second","host":"127.0.0.2","user":"other","enabled":true}
                ]}}
                """);
            Put(f.Run, BridgeRows);
            Put(Path.Combine(f.BridgeRoot, "other", "runtime_runs", Path.GetFileName(f.Run)), BridgeRows);
            var request = f.Choose();
            Reject<MigrationConflict>(() => f.Store().Handle(request));
            var pending = f.Inspect();
            Check(pending.State == "recover" && !File.Exists(f.BindingFile));
            f.Revert(pending);
        }
        Console.WriteLine("PASS bridge history priority, single feeds and duplicate copies");
    }

    private static void BridgeChanges()
    {
        using (var f = new BridgeFixture())
        {
            Put(f.Slot("agent_b"), SlotRows);
            var request = f.Choose();
            Put(f.Run, BridgeRows);
            Reject<MigrationConflict>(() => f.Store().Handle(request));
            Check(!File.Exists(f.Pending) && !Directory.Exists(f.Tree.Folders));
        }
        using (var f = new BridgeFixture())
        {
            Put(f.Slot("agent"), SlotRows);
            var view = f.Interrupt("prepared");
            Put(f.Stats, BridgeTotals);
            Reject<MigrationConflict>(() => f.Act("continue", view));
            Check(!Directory.EnumerateDirectories(f.Tree.Folders).Any());
            f.Revert(view);
            Check(File.ReadAllText(f.Stats) == BridgeTotals);
        }
        using (var f = new BridgeFixture())
        {
            f.SeedBridge();
            string slot = f.Slot("agent_b");
            Put(slot, SlotRows);
            var view = f.Interrupt("published");
            string stamp = MigrationStorage.Stamp(slot);
            // Keep the original alive outside the candidate set so NTFS cannot reuse its file ID.
            string original = Path.Combine(f.History, "original.bin");
            File.Move(slot, original);
            File.Copy(original, slot);
            Check(File.ReadAllBytes(slot).SequenceEqual(File.ReadAllBytes(original)));
            Check(MigrationStorage.Stamp(slot) != stamp);
            Reject<MigrationConflict>(() => f.Act("continue", view));
            Check(!File.Exists(f.BindingFile));
            f.Revert(view);
            Check(File.ReadAllText(slot) == SlotRows && File.ReadAllText(original) == SlotRows);
        }
        Console.WriteLine("PASS bridge history stale preview, new source and identical replacement");
    }

    private static void BridgeBackupDamage()
    {
        foreach (bool index in new[] { true, false })
        {
            using var f = new BridgeFixture();
            f.SeedBridge();
            var prior = f.Tree.Existing(bind: true);
            var view = f.Interrupt(index ? "prepared" : "bound");
            var backup = Directory.EnumerateDirectories(f.State, "statistics", SearchOption.AllDirectories).Single();
            MigrationStorage.VerifyArchive(backup);
            if (index)
            {
                File.WriteAllBytes(Path.Combine(backup, "index.bin"), new byte[1]);
                Reject<MigrationConflict>(() => f.Act("continue", view));
            }
            else
            {
                var chunks = Directory.EnumerateFiles(backup, "*.bin").Where(p => Path.GetFileName(p) != "index.bin").ToArray();
                Check(chunks.Length == 2);
                File.WriteAllBytes(chunks[0], new byte[4]); // invalid chunk length, index still intact
                Reject<InvalidDataException>(() => f.Act("accept", view));
            }
            using (File.Open(f.Run, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                f.Revert(view, prior);
            Check(File.ReadAllText(f.Run) == BridgeRows && File.ReadAllText(f.Stats) == BridgeTotals);
        }
        Console.WriteLine("PASS bridge history damaged index and payload, withdrawal restores prior binding");
    }

    private static void BridgeLocks()
    {
        using var f = new BridgeFixture();
        f.SeedBridge();
        using (File.Open(f.Run, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(!f.Inspect().Sources!.Single().Selectable);
        var request = f.Choose();
        bool held = false;
        var review = f.Store(stage =>
        {
            if (stage != "backed-up") return;
            // Close our own reader so only the store can block this writer.
            Check(File.ReadAllText(f.Run) == BridgeRows);
            Reject<IOException>(() => File.Open(f.Run, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
            held = true;
        }).Handle(request);
        Check(held && review.State == "review");
        using (File.Open(f.Run, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Reject<MigrationConflict>(() => f.Act("accept", review));
            f.Revert(review);
        }
        Check(f.Inspect().Sources!.Single().Selectable && File.ReadAllText(f.Run) == BridgeRows);
        Console.WriteLine("PASS bridge history exclusive lock, pinned read and withdrawal");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, nint security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int size,
        nint output, int outputSize, out uint returned, nint overlapped);

    // NTFS directory junctions do not require the symbolic-link privilege. Both paths are
    // siblings in this fixture. A setup failure must fail the check, never silently skip it.
    private static void SetBridgeJunction(string directory, string target)
    {
        const uint mountPoint = 0xA0000003, setReparsePoint = 0x000900A4;
        const uint genericWrite = 0x40000000, openExisting = 3, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        byte[] substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        byte[] display = Encoding.Unicode.GetBytes(target);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(mountPoint);
        writer.Write(checked((ushort)(8 + substitute.Length + 2 + display.Length + 2)));
        writer.Write((ushort)0); // reserved
        writer.Write((ushort)0); // substitute offset
        writer.Write((ushort)substitute.Length);
        writer.Write((ushort)(substitute.Length + 2));
        writer.Write((ushort)display.Length);
        writer.Write(substitute);
        writer.Write((ushort)0);
        writer.Write(display);
        writer.Write((ushort)0);
        using var handle = CreateFileW(directory, genericWrite, FileShare.None, 0, openExisting,
            backupSemantics | openReparsePoint, 0);
        if (handle.IsInvalid || !DeviceIoControl(handle, setReparsePoint, buffer.ToArray(), (int)buffer.Length, 0, 0, out _, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static void BridgeDirectoryBoundaries()
    {
        using (var manual = new BridgeFixture())
        {
            manual.SeedBridge();
            var folder = Directory.CreateDirectory(Path.Combine(manual.Tree.User, "manual")).FullName;
            File.Move(manual.Tree.Source, Path.Combine(folder, "config.json"));
            var view = manual.Store().Handle(new(Build, "inspect", Folder: folder));
            Check(view.State == "choose" && !view.Sources!.Single().Selectable);
            Check(!Directory.Exists(manual.Tree.Folders));
        }
        using var f = new BridgeFixture();
        f.SeedBridge();
        var request = f.Choose();
        string alias = Path.Combine(f.History, "alias.bin");
        if (!CreateHardLinkW(alias, f.Run, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            Check(!f.Inspect().Sources!.Single().Selectable);
            Reject<MigrationConflict>(() => f.Store().Handle(request));
        }
        finally { File.Delete(alias); }
        Check(f.Inspect().Sources!.Single().Selectable);
        string target = Path.Combine(f.History, "other");
        Directory.Move(f.BridgeRoot, target);
        Directory.CreateDirectory(f.BridgeRoot);
        try
        {
            SetBridgeJunction(f.BridgeRoot, target);
            Check(File.GetAttributes(f.BridgeRoot).HasFlag(FileAttributes.ReparsePoint));
            Check(!f.Inspect().Sources!.Single().Selectable);
            Reject<MigrationConflict>(() => f.Store().Handle(request));
        }
        finally { Directory.Delete(f.BridgeRoot, recursive: false); }
        Check(File.ReadAllText(Path.Combine(target, "fixture", "stats.json")) == BridgeTotals);
        Check(!File.Exists(f.Pending) && !Directory.Exists(f.Tree.Folders));
        Console.WriteLine("PASS bridge history hard link and ancestor junction rejected");
    }

    private static void BridgeHistoryChecks()
    {
        BridgeRestarts();
        BridgeCopies();
        BridgeChanges();
        BridgeBackupDamage();
        BridgeLocks();
        BridgeDirectoryBoundaries();
    }
}
