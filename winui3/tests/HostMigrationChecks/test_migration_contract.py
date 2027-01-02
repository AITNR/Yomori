"""Read-only checks of production wiring and a synthetic failure matrix. Never launch a Host."""
import unittest
from pathlib import Path
from xml.etree import ElementTree

HERE = Path(__file__).resolve().parent
SRC = HERE.parents[1] / "src"


def read(project, file):
    return (SRC / ("Yomori." + project) / file).read_text(encoding="utf-8-sig")


def host(part):
    return read("Host", f"HostMigration{part}.cs")


def ordered(case, text, *parts):
    offset = 0
    for part in parts:
        found = text.find(part, offset)
        case.assertNotEqual(found, -1, part)
        offset = found + len(part)


class MigrationContract(unittest.TestCase):
    def test_worker_is_isolated_and_paired(self):
        program = read("Host", "Program.cs")
        ordered(self, program, 'args is ["--migration"]', 'HostMigrationMode.Run()', 'HostMigrationMode.Enter(',
                'WorkspaceMcp.Configure(', 'new Workspace(', 'new HostState(')
        for forbidden in ("new Workspace(", "new HostState(", "StartAsync(", "AgentSessionServer", "LoadForStartup("):
            self.assertNotIn(forbidden, host("Mode"))
        ordered(self, host("Mode"), "LocalPipe.Verify(", "ReadAsync<MigrationRequest>", "request.Build != LocalPipe.Build", "Store().Handle(", "PeekNamedPipe(", "CheckWriters(peer)")
        ordered(self, read("App", "HostMigration.cs"), "ProductVersion != LocalPipe.Build", "Process.Start(launch)", "LocalPipe.Verify(pipe, image) != worker.Id", "WriteAsync(pipe, request", "ReadAsync<MigrationResult>")

    def test_notification_and_discovery_are_read_only(self):
        tx = host("Transaction")
        match = tx.split('request.Action == "match"', 1)[1].split('request.Action == "inspect"', 1)[0]
        self.assertIn("wanted != bound", match)
        self.assertNotIn("Discover(", match)
        for part in (host("Discovery"), match):
            for token in ("LoadForWorkspace(", "LoadForStartup(", "Directory.CreateDirectory(", "File.Write", "File.Move(", "File.Delete("):
                self.assertNotIn(token, part)
        ordered(self, host("Discovery"), "i < 8", "if (config || assets) break;", "if (folder != null)", "Owned(pair.Key)")
        self.assertIn('"offline.bin"', read("App", "WorkspaceLaunchStore.cs"))
        self.assertIn('"pending.bin"', read("App", "WorkspaceLaunchStore.cs"))
        self.assertNotIn(".Choice", read("App", "HostMigrationDialog.cs").split("internal static async")[0])

    def test_cutover_order_and_retained_evidence(self):
        tx = host("Transaction")
        ordered(self, tx, "Freeze();", "current.Preview != request.Preview", "Save(pending, first: true)", "Publish(pending, locks", "Archive(src.Path", "Prepare(job, candidate)",
                'Stage = "prepared"', 'Directory.Move(candidate, target)', 'Stage = "published"', 'CheckPublished(job)', 'Seal(Owner, authority)', 'verifyClient?.Invoke()', 'Write(Binding,', 'Stage = "bound"')
        ordered(self, tx.split('private MigrationResult Accept(', 1)[1], 'CheckPublished(job)', 'verified.View.Pending', 'completed.bin', 'File.Delete(Pending)')
        ordered(self, host("Conversion"), "ChannelRemovalFiles.Recover(config)", "LegacyQueueRetirement.Upgrade(config, job.Day)", "before.Runs.Any", 'data["CalendarMode"] = false', "Fingerprint(after)", "Inspect(candidate")
        self.assertIn('"NTFS"', host("Storage"))
        self.assertIn("CryptProtectData", host("Storage"))
        self.assertIn("CryptUnprotectData", host("Storage"))
        self.assertNotIn("Directory.Delete(", tx)

    def test_exit_proof_requires_positive_ack_and_correct_epoch(self):
        program = read("Host", "Program.cs")
        ordered(self, program, "await Task.WhenAll(listeners)", "await clock", "Volatile.Read(ref shutdownAcknowledged)", "HostMigrationMode.RecordExit(workspaceId, state.Epoch)")
        ordered(self, program, "await LocalPipe.WriteAsync(pipe, reply, token)", 'request.Command.Method == "shutdown" && reply.Error == null', "Interlocked.Exchange(ref shutdownAcknowledged, 1)")
        ordered(self, host("Transaction"), "lease.Add(Freeze())", '"transaction.lock"', "File.Delete(StopReceipt)")
        check = host("Rollback")
        ordered(self, check, "using var held = OfflineLocks(target)", "Read<Stopped>(StopReceipt)", "stop.Build != Build", "stop.Epoch != epoch", "source.View.Pending != 0", "Pin(source, held)", "MigrationPackage.Check(", '"rollback-preview"', '"rollback-prepare"', 'Archive(root, Files(root)', '"rollback-release"', 'VerifyArchive(', 'verifyClient?.Invoke()', 'Seal(OfflineGate, transfer, false)')
        self.assertIn('"launch.lock"', check)
        self.assertIn('"pending"', check)
        self.assertIn('FileShare.None', check)
        self.assertIn("HostMigration.ReviewRollbackAsync(RootGrid.XamlRoot)", read("App", "Views/MainWindow.Close.cs"))
        self.assertIn("ReviewRollbackAsync(XamlRoot root, CancellationToken cancellationToken = default)", read("App", "HostMigration.cs"))

    def test_package_validation_does_not_launch_or_extract(self):
        package = host("Package")
        ordered(self, package, 'SHA256.HashData(file)', 'Same.Equals(hash, trusted)', 'new ZipArchive(', 'Inspect(Required("Yomori.dll")', 'Contains("WorkspaceWindow")', '"CalendarDocument:V2"', 'host.Build != app.Build')
        for token in ("Assembly.Load", "Process.Start", "ExtractToDirectory", "ExtractToFile", "File.Copy("):
            self.assertNotIn(token, package)
        rollback = host("Rollback")
        ordered(self, rollback, 'if (transfer.Package.Monolith)', 'Directory.Move(stage, output)', 'return new(Build, "offline-complete"', 'transfer.Package.VerifyInstalled(_app)', 'File.Delete(OfflineGate)')
        self.assertNotIn('File.Delete(Binding)', rollback)
        self.assertNotIn('File.Delete(Owner)', rollback)

    def test_history_is_read_only_and_matches_consumer(self):
        archive = host("History")
        ordered(self, archive, "rows.GroupBy(row => row.SessionId", "Fingerprint(new { origin, group.Key })", "previous != digest", "known.Add(key, digest)")
        queries = archive.split("internal static IEnumerable<Batch> Batches", 1)[1]
        for fragment in ("CreateDirectory", "Ensure(", "Seal(", "Write("):
            self.assertNotIn(fragment, queries)
        self.assertIn("if (!Exists(directory, true)) yield break;", host("Storage"))
        consumer = read("Host", "HostState.HistoryLegacy.cs")
        ordered(self, consumer, "HostMigrationHistory.Summaries(root)", "HostMigrationHistory.Batches(root)", "!summaries.Contains(batch.Origin)")

    def test_reverse_projection_and_failure_boundaries(self):
        source = host("Rollback")
        reverse = source.split("private static Export Reverse(", 1)[1].split("private static void VerifyDisabled(", 1)[0]
        ordered(self, reverse, "RejectSecrets(raw)", "LegacyQueueRetirement.HasLegacy(raw)", '"windows_startup"',
                '"mcp_enabled"', '"local_execution_enabled"', 'row["credential_saved"] = false', 'VerifyDisabled(config.Settings)',
                "calendar.Bindings.Any(", 'document["CalendarMode"] = false', "Fingerprint(check) != Fingerprint(calendar)")
        self.assertNotIn("Runs.Clear()", reverse)
        self.assertNotIn("Write(", reverse)
        ordered(self, source, "Seal(OfflineGate, transfer, false)", "Fingerprint(Read<OfflineTransfer>(OfflineGate))", '"offline-frozen"',
                "if (transfer.Package.Monolith)", "VerifyDisabled(new ConfigManager", "_checkStartup(transfer.Exit.Target)",
                "verifyClient?.Invoke()", "Directory.Move(stage, output)")
        project = ElementTree.parse(HERE / "HostMigrationChecks.csproj")
        self.assertTrue(any("HostMigration*.cs" in node.get("Include", "") for node in project.iter("Compile")))
        checks = (HERE / "Program.cs").read_text(encoding="utf-8-sig")
        for checkpoint in ("moved", "published", "parked", "owner", "binding", "bound"):
            self.assertIn('"' + checkpoint + '"', checks)


if __name__ == "__main__":
    unittest.main()
