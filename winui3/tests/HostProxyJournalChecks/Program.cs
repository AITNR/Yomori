using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Yomori.Backend.Windows;
using Yomori.Services;
using Journal = Yomori.Backend.Windows.ProxySettingsJournal;
using Evidence = Yomori.Backend.Windows.ProxySettingsJournal.Evidence;
using Pause = Yomori.Backend.Windows.ProxySettingsJournal.Pause;

internal sealed class Program(Guid id)
{
    private const string Old = "http://old.invalid:8111", Next = "http://next.invalid:8112";
    private static byte[] ConfigBytes(string address) => Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(
        """{ /*保留*/ "update_proxy_url" : "URL", "extra":[1,2,], }""".Replace("URL", address))).ToArray();
    private string Root => Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!, "proxy-journal-" + id.ToString("N"));
    private string Config => Path.Combine(Root, "config.json");
    private string Marker => Journal.PathFor(Config);
    private string Receipt => Config + ".proxy.paused";
    private string Stage => Config + ".fixture.tmp";
    private WorkspaceConfiguration Reopen() => new(id, Config);

    private static int Main(string[] args)
    {
        try
        {
            Check(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true",
                "Windows Actions required");
            var temp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
            Check(temp != null && Path.IsPathFullyQualified(temp) && Directory.Exists(temp) &&
                new DriveInfo(Path.GetPathRoot(temp)!).DriveType == DriveType.Fixed, "runner temporary directory");
            Workspace.CheckPath(temp!);
            if (args.Length == 0)
            {
                Console.WriteLine($"Runner file system: {new DriveInfo(Path.GetPathRoot(temp!)!).DriveFormat}");
                // Collect independent evidence even if this runner rejects pinned replacement.
                var cases = new (string Name, Action<Program> Test)[]
                {
                    (nameof(PinnedReplacement), f => f.PinnedReplacement()),
                    (nameof(SealedEnvelope), f => f.SealedEnvelope()),
                    (nameof(ChangedIdentity), f => f.ChangedIdentity()),
                    (nameof(InterruptedIsolation), f => f.InterruptedIsolation()),
                    (nameof(TransactionSupport), f => f.TransactionSupport())
                };
                int failed = 0;
                foreach (var (name, test) in cases)
                {
                    try { Run(name, test); Console.WriteLine($"PASS {name}"); }
                    catch (Exception error) { Report(error); failed++; }
                }
                if (failed != 0) return 1;
            }
            else if (args is [var step, var token] && step is ("rollback" or "resume-isolation" or "interrupted-reset") &&
                Guid.TryParseExact(token, "N", out var workspace) && workspace != Guid.Empty)
            {
                new Program(workspace).Resume(step);
            }
            else throw new ArgumentException();
            Check(RdpCredentialStore.Mutations == 0, "credential mutation attempted");
            return 0;
        }
        catch (Exception error)
        {
            Report(error);
            return 1;
        }
    }

    private static void Report(Exception error)
    {
        // Never print paths, payloads, proofs or exception messages originating in production.
        var frames = new StackTrace(error, true).GetFrames();
        var caller = frames.FirstOrDefault(f => f.GetMethod()?.DeclaringType == typeof(Program) &&
            f.GetMethod()?.Name is not (nameof(Reject) or nameof(Check)));
        Console.Error.WriteLine($"Proxy journal failure: {error.GetType().Name} 0x{error.HResult:X8} in {frames.FirstOrDefault()?.GetMethod()?.Name} " +
            $"at {caller?.GetMethod()?.Name}:{caller?.GetFileLineNumber()}");
    }

    private static void Run(string name, Action<Program> test)
    {
        var fixture = new Program(Guid.NewGuid());
        string root = fixture.Root;
        Check(!Directory.Exists(root), "new sandbox");
        Directory.CreateDirectory(root);
        Workspace.CheckPath(root);
        try
        {
            Console.WriteLine($"Checking {name}");
            using (var seed = new FileStream(fixture.Config, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                seed.Write(ConfigBytes(Old));
            test(fixture);
            Check(RdpCredentialStore.Mutations == 0, "no credential writes");
        }
        finally
        {
            Workspace.CheckPath(root);
            foreach (var file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static void Check(bool condition, string label)
    {
        if (condition) return;
        Console.Error.WriteLine(label);
        throw new InvalidOperationException();
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("unexpected success");
    }

    private static Evidence Snapshot(string path)
    {
        using var file = Journal.Open(path, writable: false);
        return Evidence.Capture(file);
    }

    private static byte[] Content(FileStream file)
    {
        // Read through the actual handle, bypassing bytes buffered by Capture before rename.
        var handle = file.SafeFileHandle;
        byte[] bytes = new byte[RandomAccess.GetLength(handle)];
        for (int offset = 0; offset < bytes.Length;)
        {
            int n = RandomAccess.Read(handle, bytes.AsSpan(offset), offset);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        return bytes;
    }

    private static void VerifyBytes(string path, string address) =>
        Check(File.ReadAllBytes(path).SequenceEqual(ConfigBytes(address)), "byte-exact config including BOM and comments");

    private void Restart(string step)
    {
        var exe = Environment.ProcessPath!;
        Check(Path.GetFileName(exe) == "HostProxyJournalChecks.exe", "own apphost");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { step, id.ToString("N") } };
        using var child = Process.Start(start) ?? throw new InvalidOperationException();
        if (!child.WaitForExit(30_000))
        {
            child.Kill();
            child.WaitForExit();
            throw new TimeoutException();
        }
        Check(child.ExitCode == 0, "fresh process failed");
    }

    private void Resume(string step)
    {
        Check(Directory.Exists(Root), "existing sandbox");
        Workspace.CheckPath(Root);
        foreach (var item in Directory.EnumerateFileSystemEntries(Root)) Workspace.CheckPath(item);
        var config = Reopen();
        switch (step)
        {
            case "rollback":
                Check(!config.ProxyRecoveryPending && config.InspectProxyRecovery(out _) == "clean", "rollback closed");
                VerifyBytes(Config, Old);
                break;
            case "resume-isolation":
                Check(config.ProxyRecoveryPending && config.InspectProxyRecovery(out _) == step, "await fresh confirmation");
                Reject<ProxyRecoveryRequiredException>(() => config.PrepareProxyEdit(Guid.NewGuid()));
                var approval = config.PrepareProxyIsolation(Guid.NewGuid(), reset: false);
                config.IsolateProxy(approval, step);
                Check(config.ProxyRecoveryPending && config.InspectProxyRecovery(out _) == "isolated", "preserve pause");
                break;
            case "interrupted-reset":
                Check(config.ProxyRecoveryPending && config.InspectProxyRecovery(out _) == "isolated", "reset stayed paused");
                Reject<ProxyRecoveryRequiredException>(() => config.PrepareProxyEdit(Guid.NewGuid()));
                VerifyBytes(Config, Next);
                break;
            default: throw new ArgumentException();
        }
    }

    private Journal ReplaceWhilePinned()
    {
        var before = Snapshot(Config);
        var journal = Reopen().StageInterruptedEdit(Stage, Next);
        var staged = Snapshot(Stage);
        Check(staged == new Evidence(journal.PublishedId, journal.After) && before.Digest == journal.Before &&
            before.Id != staged.Id, "two distinct checked inputs");
        using (var marker = Journal.Open(Marker, writable: false))
        using (var replacement = new ProxyFileReplacement(Stage, Config))
        {
            var source = replacement.Source;
            var target = replacement.Target;
            Check(Journal.Read(marker, id).Ticket == journal.Ticket && Evidence.Capture(source) == staged &&
                Evidence.Capture(target) == before, "pinned evidence");
            // Probe both sides of the sharing contract. These observers close before Rename.
            // A reader of the DELETE-capable source must offer FILE_SHARE_DELETE in return.
            using (var reader = File.Open(Stage, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                Check(Evidence.Capture(reader) == staged, "compatible reader can observe stage");
            Reject<IOException>(() => Journal.Open(Stage, writable: false).Dispose());
            Reject<IOException>(() => Journal.Open(Config, writable: true).Dispose());
            foreach (var path in new[] { Stage, Config })
            {
                Reject<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete).Dispose());
                Reject<IOException>(() => File.Delete(path));
            }
            Check(Snapshot(Config) == before, "parallel read permitted");
            Journal.Rename(source, Config, replacePinnedConfig: true);
            Check(Content(target).SequenceEqual(ConfigBytes(Old)), "old target still readable through pinned handle");
            Check(Evidence.Capture(source) == staged && Content(source).SequenceEqual(ConfigBytes(Next)), "same staged handle");
            replacement.Commit();
        }
        Check(!Journal.Exists(Stage) && Snapshot(Config) == staged, "published name resolves to source");
        VerifyBytes(Config, Next);
        return journal;
    }

    // This runner probe is independent of the four required production cases.
    private void TransactionSupport()
    {
        File.WriteAllBytes(Stage, ConfigBytes(Next));
        var before = Snapshot(Config);
        var staged = Snapshot(Stage);
        // A failed second open must release the first handle and leave both names intact.
        using (var busy = File.Open(Config, FileMode.Open, FileAccess.Read, FileShare.None))
            Reject<IOException>(() => new ProxyFileReplacement(Stage, Config).Dispose());
        Check(Snapshot(Config) == before && Snapshot(Stage) == staged, "busy target preserves both files");
        foreach (bool commit in new[] { false, true })
        {
            using (var change = new ProxyFileReplacement(Stage, Config))
            {
                Check(Evidence.Capture(change.Source) == staged && Evidence.Capture(change.Target) == before,
                    "transaction pinned both files");
                foreach (string path in new[] { Stage, Config })
                {
                    Reject<IOException>(() => File.Open(path, FileMode.Open, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete).Dispose());
                    Reject<IOException>(() => File.Delete(path));
                    Reject<IOException>(() => File.Move(path, path + ".moved"));
                    var other = path + ".other";
                    File.WriteAllBytes(other, [4, 5, 6]);
                    Reject<IOException>(() => File.Move(other, path, overwrite: true));
                    File.Delete(other);
                }
                Reject<IOException>(() => Journal.Open(Stage, writable: false).Dispose());
                Reject<IOException>(() => Journal.Open(Config, writable: true).Dispose());
                using (var reader = File.Open(Stage, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    Check(Evidence.Capture(reader) == staged, "compatible stage reader outside transaction");
                Check(Snapshot(Config) == before, "read outside transaction");
                Journal.Rename(change.Source, Config, replacePinnedConfig: true);
                Check(Content(change.Target).SequenceEqual(ConfigBytes(Old)) && Evidence.Capture(change.Source) == staged,
                    "both handles valid before commit");
                if (commit) change.Commit();
            }
            if (commit) Check(!Journal.Exists(Stage) && Snapshot(Config) == staged, "committed replacement");
            else Check(Snapshot(Config) == before && Snapshot(Stage) == staged, "rollback preserves both files");
        }
    }

    private void PinnedReplacement()
    {
        var journal = ReplaceWhilePinned();
        Restart("rollback");
        Check(!Journal.Exists(Marker) && Snapshot(Config).Id != journal.PublishedId, "rollback replaced published file");
        VerifyBytes(Config, Old);
        var restored = Snapshot(Config);
        var config = Reopen();
        Check(!config.ProxyRecoveryPending && Snapshot(Config) == restored, "idempotent reopen");
        Check(config.PublishAddress(config.PrepareProxyEdit(Guid.NewGuid()), Next), "normal production publish");
        VerifyBytes(Config, Next);
        Check(Snapshot(Config).Id != restored.Id && !Journal.Exists(Marker) && !config.ProxyRecoveryPending,
            "applied marker completed by handle");
    }

    private void SealedEnvelope()
    {
        var config = Reopen();
        var expected = config.StageInterruptedEdit(Stage, Next);
        var initial = Snapshot(Marker);
        var raw = File.ReadAllBytes(Marker);
        foreach (var field in new[] { expected.OriginalToken, expected.Key })
        {
            var encoded = Encoding.UTF8.GetBytes(Convert.ToBase64String(field));
            Check(raw.AsSpan().IndexOf(field) < 0 && raw.AsSpan().IndexOf(encoded) < 0,
                "no plaintext or JSON-encoded journal material");
        }
        using (var marker = Journal.Open(Marker, writable: false))
        {
            var saved = Journal.Read(marker, id);
            Check(saved.MarkerId == initial.Id && saved.Key.SequenceEqual(expected.Key) &&
                saved.OriginalToken.SequenceEqual(expected.OriginalToken) &&
                (saved with { MarkerId = "", Key = expected.Key, OriginalToken = expected.OriginalToken }) == expected,
                "DPAPI round trip and binding");
            Reject<InvalidDataException>(() => Journal.Read(marker, Guid.NewGuid()));
            Reject<IOException>(() => Journal.Complete(marker));
        }
        Reject<IOException>(() => expected.Publish(Marker));
        Check(Snapshot(Marker) == initial, "publish never replaces an existing marker");
        File.Copy(Marker, Marker + ".copy");
        using (var copy = Journal.Open(Marker + ".copy", writable: false))
            Reject<InvalidDataException>(() => Journal.Read(copy, id));
        Check(config.InspectProxyRecovery(out var ticket) == "unchanged" && ticket == expected.Ticket,
            "unpublished stage is inert");
        var corrupt = raw.ToArray();
        corrupt[0] ^= 1;
        File.WriteAllBytes(Marker, corrupt);
        using (var marker = Journal.Open(Marker, writable: false))
            Reject<CryptographicException>(() => Journal.Read(marker, id));
        Check(Reopen().InspectProxyRecovery(out _) == "invalid" && File.ReadAllBytes(Marker).SequenceEqual(corrupt),
            "corrupt envelope retained");
        File.WriteAllBytes(Marker, raw);
        Check(Snapshot(Marker) == initial && !Reopen().ProxyRecoveryPending && !Journal.Exists(Marker),
            "interruption before config rename clears only verified marker");
        Check(Journal.Exists(Stage), "unpublished stage not replayed");
        VerifyBytes(Config, Old);
    }

    // Keep the old file alive so that even identical copies cannot reuse its file ID.
    private static Evidence Substitute(string path)
    {
        var previous = Snapshot(path);
        File.Move(path, path + ".previous");
        File.Copy(path + ".previous", path);
        var replacement = Snapshot(path);
        Check(replacement.Id != previous.Id && replacement.Digest == previous.Digest, "same bytes, different identity");
        return replacement;
    }

    private void ChangedIdentity()
    {
        var config = Reopen();
        var approval = config.PrepareProxyEdit(Guid.NewGuid());
        var other = Substitute(Config);
        Check(!config.PublishAddress(approval, Next) && Snapshot(Config) == other &&
            Snapshot(Config + ".previous") == approval.Config, "stale edit must not replace config");
        VerifyBytes(Config, Old);
        File.Delete(Config + ".previous");
        var journal = ReplaceWhilePinned();
        var marker = Snapshot(Marker);
        var replacement = Substitute(Config);
        var reopened = Reopen();
        Check(reopened.ProxyRecoveryPending && reopened.InspectProxyRecovery(out var ticket) == "conflict" &&
            ticket == Guid.Empty, "same name and digest do not authorize rollback");
        Reject<IOException>(() => reopened.ConfirmProxyRecovery(journal.Ticket, "rollback"));
        Check(Snapshot(Config) == replacement && Snapshot(Marker) == marker, "preserve both sides of conflict");
        VerifyBytes(Config, Next);
        File.Delete(Config);
        File.Move(Config + ".previous", Config);
        File.WriteAllBytes(Config, ConfigBytes("http://external.invalid:8113"));
        var changed = Snapshot(Config);
        Check(changed.Id == journal.PublishedId && changed.Digest != journal.After, "published file edited in place");
        var edited = Reopen();
        Check(edited.InspectProxyRecovery(out _) == "conflict", "same identity, different content");
        Reject<IOException>(() => edited.ConfirmProxyRecovery(journal.Ticket, "rollback"));
        Check(Snapshot(Config) == changed && Snapshot(Marker) == marker, "preserve external edit");
    }

    private void InterruptedIsolation()
    {
        File.WriteAllBytes(Marker, [1, 2, 3]);
        var original = Snapshot(Marker);
        var before = Snapshot(Config);
        var config = Reopen();
        Check(config.ProxyRecoveryPending && config.InspectProxyRecovery(out _) == "invalid", "invalid marker blocked");
        var approval = config.PrepareProxyIsolation(Guid.NewGuid(), reset: false);
        Check(approval.Action == "invalid" && approval.Marker == original, "approve only observed marker");
        var foreign = Substitute(Marker);
        Reject<IOException>(() => config.IsolateProxy(approval, "invalid"));
        Check(!Journal.Exists(Receipt) && Snapshot(Marker) == foreign && Snapshot(Config) == before,
            "stale approval cannot isolate a new marker");
        File.Delete(Marker);
        File.Move(Marker + ".previous", Marker);
        approval = config.PrepareProxyIsolation(Guid.NewGuid(), reset: false);
        // Simulate process loss after Pause.Publish, before the verified original is moved.
        var pause = new Pause(id, approval.Ticket, "", original);
        using (var pin = Journal.Open(Config, writable: false))
        using (var marker = Journal.Open(Marker, writable: true))
        {
            Check(Evidence.Capture(pin) == before && Evidence.Capture(marker) == original, "pin before pausing");
            pause.Publish(Receipt);
        }
        string archive = pause.Archive(Receipt);
        var receipt = Snapshot(Receipt);
        using (var file = Journal.Open(Receipt, writable: false))
        {
            Check(Pause.Read(file, id) == (pause with { ReceiptId = receipt.Id }), "receipt bound to file and original");
            Reject<InvalidDataException>(() => Pause.Read(file, Guid.NewGuid()));
        }
        Reject<IOException>(() => pause.Publish(Receipt));
        File.WriteAllBytes(archive, [4, 5, 6]);
        var collision = Snapshot(archive);
        using (var marker = Journal.Open(Marker, writable: true))
            Reject<IOException>(() => Journal.Rename(marker, archive));
        Check(Snapshot(archive) == collision && Snapshot(Marker) == original && Snapshot(Receipt) == receipt &&
            Reopen().InspectProxyRecovery(out _) == "pause-unavailable", "archive collision blocks isolation");
        File.Delete(archive);
        var substituted = Substitute(Marker);
        var blockedResume = Reopen();
        Check(blockedResume.InspectProxyRecovery(out _) == "pause-unavailable", "different marker cannot resume");
        Reject<IOException>(() => blockedResume.PrepareProxyIsolation(Guid.NewGuid(), reset: false));
        Check(Snapshot(Marker) == substituted && Snapshot(Receipt) == receipt, "preserve substituted marker");
        File.Delete(Marker);
        File.Move(Marker + ".previous", Marker);
        Restart("resume-isolation");
        Check(!Journal.Exists(Marker) && Snapshot(archive) == original && Snapshot(Receipt) == receipt &&
            Snapshot(Config) == before, "isolation moves only the observed marker");

        foreach (var path in new[] { Receipt, archive })
        {
            var approved = Reopen();
            var stale = approved.PrepareProxyIsolation(Guid.NewGuid(), reset: true);
            var replacement = Substitute(path);
            if (path == Receipt) Reject<InvalidDataException>(() => approved.PublishAddress(stale, Next));
            else Reject<IOException>(() => approved.PublishAddress(stale, Next));
            var blocked = Reopen();
            Check(blocked.ProxyRecoveryPending && blocked.InspectProxyRecovery(out _) == "pause-unavailable",
                "substitution must stay paused");
            if (path == Receipt) Reject<InvalidDataException>(() => blocked.PrepareProxyIsolation(Guid.NewGuid(), reset: true));
            else Reject<IOException>(() => blocked.PrepareProxyIsolation(Guid.NewGuid(), reset: true));
            Check(Snapshot(path) == replacement && Snapshot(Config) == before, "substitution left intact");
            File.Delete(path);
            File.Move(path + ".previous", path);
        }

        File.WriteAllBytes(archive, [1, 2, 4]);
        var altered = Snapshot(archive);
        Check(altered.Id == original.Id && altered.Digest != original.Digest, "altered in place");
        var blockedReset = Reopen();
        Check(blockedReset.InspectProxyRecovery(out _) == "pause-unavailable", "changed archive cannot authorize reset");
        Reject<IOException>(() => blockedReset.PrepareProxyIsolation(Guid.NewGuid(), reset: true));
        Check(Snapshot(archive) == altered && Snapshot(Receipt) == receipt && Snapshot(Config) == before,
            "preserve altered archive");
        File.WriteAllBytes(archive, [1, 2, 3]);

        var reset = Reopen();
        var first = reset.PrepareProxyIsolation(Guid.NewGuid(), reset: true);
        reset.InterruptOnReload = true;
        Reject<InterruptedReset>(() => reset.PublishAddress(first, Next));
        Restart("interrupted-reset");
        Check(!Journal.Exists(Marker) && Snapshot(Receipt) == receipt && Snapshot(archive) == original,
            "no automatic reset or replay");
        var retry = Reopen();
        Check(retry.PublishAddress(retry.PrepareProxyIsolation(Guid.NewGuid(), reset: true), Old), "new reset approval");
        Check(!Journal.Exists(Receipt) && !Journal.Exists(Marker) && Snapshot(archive) == original &&
            !Reopen().ProxyRecoveryPending, "only successful reset removes pause");
        VerifyBytes(Config, Old);
    }
}
