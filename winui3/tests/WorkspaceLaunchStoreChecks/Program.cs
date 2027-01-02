using System.Diagnostics;
using System.Reflection;
using Binding = Yomori.WorkspaceLaunchStore.Binding;

namespace Yomori.WorkspaceLaunchStoreChecks;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--worker"]) return Worker();
            if (args.Length != 0) return 2;
            var scratch = Directory.CreateTempSubdirectory("Yomori-WorkspaceLaunch-");
            try { CheckStore(scratch.FullName); }
            finally { scratch.Delete(recursive: true); }
            Console.WriteLine("PASS workspace launch store and scratch cleanup");
            return 0;
        }
        catch (Exception error)
        {
            var line = new StackTrace(error, true).GetFrames()
                .FirstOrDefault(frame => frame.GetMethod()?.DeclaringType == typeof(Program)
                    && frame.GetMethod()?.Name is not (nameof(Check) or nameof(Reject)))?.GetFileLineNumber();
            Console.Error.WriteLine($"FAIL {error.GetType().Name}, line {line}, HRESULT {error.HResult:X8}");
            return 1;
        }
    }

    private static void CheckStore(string root)
    {
        var user = Directory.CreateDirectory(Path.Combine(root, "User A")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(root, "App A")).FullName;
        var data = Path.Combine(user, "Yomori");
        var host = Path.Combine(data, "HostWorkspaces");
        var launch = Path.Combine(data, "WorkspaceLaunch");
        var store = new Binding(user, app);
        Check(store.List().Count == 0 && !Directory.Exists(data));
        Reject<InvalidOperationException>(() => new Binding("", app));
        Reject<InvalidOperationException>(() => new Binding(user, "."));

        var old = Guid.NewGuid();
        var existing = Directory.CreateDirectory(Path.Combine(host, old.ToString("N"))).FullName;
        var script = Path.Combine(app, "Open-Workspace.cmd");
        var config = Path.Combine(app, "config.json");
        File.WriteAllText(script, $"Yomori.exe --host-workspace {old:N}");
        File.WriteAllText(config, "legacy");
        Check(store.List().SequenceEqual([old]) && !Directory.Exists(launch));

        Guid initial;
        using (File.Open(script, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(config, FileMode.Open, FileAccess.Read, FileShare.None))
            initial = ConcurrentStartup(root);
        var directory = Directory.GetDirectories(launch).Single();
        var record = Path.Combine(directory, "default.id");
        var heldLock = Directory.GetFiles(launch, "*.lock").Single();
        Check(heldLock == directory + ".lock" && Path.GetFileName(directory).Length == 64);
        Check(initial != Guid.Empty && initial != old && File.ReadAllText(record) == initial.ToString("N"));
        Check(new FileInfo(record).Length == 32 && store.GetOrCreate() == initial);
        Check(Directory.GetDirectories(host).Single() == existing && Directory.GetFiles(directory).Single() == record);
        Console.WriteLine("PASS concurrent first launch, no legacy adoption or Host data creation");

        File.SetLastWriteTimeUtc(record, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var stamp = File.GetLastWriteTimeUtc(record);
        File.WriteAllText(Path.Combine(app, "version.txt"), "updated");
        Check(new Binding(user, Path.Combine(app, "..", "APP A", ".") + Path.DirectorySeparatorChar).GetOrCreate() == initial);
        Check(File.GetLastWriteTimeUtc(record) == stamp);
        var otherApp = Directory.CreateDirectory(Path.Combine(root, "App B")).FullName;
        var otherUser = Directory.CreateDirectory(Path.Combine(root, "User B")).FullName;
        var separate = new Binding(user, otherApp);
        var separateId = separate.GetOrCreate();
        Check(separateId != initial && separateId != old);
        var independent = new Binding(otherUser, app);
        Check(independent.List().Count == 0 && independent.GetOrCreate() != initial);
        Reject<DirectoryNotFoundException>(() => independent.SetDefault(old));
        var unbound = new Binding(user, Directory.CreateDirectory(Path.Combine(root, "App C")).FullName);
        unbound.SetDefault(old);
        Check(unbound.GetOrCreate() == old && store.GetOrCreate() == initial);
        Console.WriteLine("PASS upgrade, normalized application path and per-user isolation");

        var fileId = Guid.NewGuid();
        File.WriteAllText(Path.Combine(host, fileId.ToString("N")), "file");
        foreach (var invalid in new[] { Guid.Empty.ToString("N"), Guid.NewGuid().ToString("D"), "other", new string('x', 32) })
            Directory.CreateDirectory(Path.Combine(host, invalid));
        Check(store.List().SequenceEqual([old]));
        Reject<ArgumentException>(() => store.SetDefault(Guid.Empty));
        Reject<UnauthorizedAccessException>(() => store.SetDefault(fileId));
        Reject<DirectoryNotFoundException>(() => store.SetDefault(initial));
        Check(store.GetOrCreate() == initial);
        using (File.Open(Path.Combine(existing, ".host.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            store.SetDefault(old);
        Check(new Binding(user, app).GetOrCreate() == old && separate.GetOrCreate() == separateId);
        Directory.Delete(existing, recursive: true);
        Reject<DirectoryNotFoundException>(() => separate.SetDefault(old));
        Check(separate.GetOrCreate() == separateId);
        Directory.CreateDirectory(existing);
        Check(File.ReadAllText(script) == $"Yomori.exe --host-workspace {old:N}" && File.ReadAllText(config) == "legacy");
        Console.WriteLine("PASS explicit selection, stale selections and independent Host lock");

        foreach (var bad in new[] { "", Guid.Empty.ToString("N"), old.ToString("D"), new string('g', 32),
                     old.ToString("N") + "\n", "\uFEFF" + old.ToString("N"), new string('a', 65536) })
        {
            File.WriteAllText(record, bad);
            var original = File.ReadAllBytes(record);
            Reject<InvalidDataException>(() => store.GetOrCreate());
            Reject<InvalidDataException>(() => store.SetDefault(old));
            Check(File.ReadAllBytes(record).SequenceEqual(original));
        }
        File.WriteAllText(record, initial.ToString("N"));
        Directory.CreateDirectory(Path.Combine(host, initial.ToString("N")));
        Check(store.List().SequenceEqual(new[] { old, initial }.Order()));
        Directory.Delete(Path.Combine(host, initial.ToString("N")));
        File.SetAttributes(record, FileAttributes.ReadOnly);
        try
        {
            Check(store.GetOrCreate() == initial);
            Reject<UnauthorizedAccessException>(() => store.SetDefault(old));
            Check(File.ReadAllText(record) == initial.ToString("N") && Directory.GetFiles(directory).Single() == record);
        }
        finally { File.SetAttributes(record, FileAttributes.Normal); }
        using (File.Open(record, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Reject<IOException>(() => store.GetOrCreate());
        using (File.Open(heldLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Reject<TimeoutException>(() => store.SetDefault(old));
        Check(store.GetOrCreate() == initial);
        Console.WriteLine("PASS corrupt, read-only, inaccessible and lock timeout preserve prior bytes");

        CheckLinks(root, user, app, host, launch, record, initial, old);
    }

    private static void CheckLinks(string root, string user, string app, string host, string launch,
        string record, Guid initial, Guid old)
    {
        var store = new Binding(user, app);
        var target = Directory.CreateDirectory(Path.Combine(root, "redirected")).FullName;
        var link = Path.Combine(host, initial.ToString("N"));
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception error) when ((error.HResult & 0xffff) is 1 or 1314)
        {
            Console.WriteLine("SKIP reparse tests require symbolic link support and permission");
            return;
        }
        Check(store.List().SequenceEqual([old]));
        Reject<UnauthorizedAccessException>(() => store.SetDefault(initial));
        Reject<UnauthorizedAccessException>(() => store.GetOrCreate());
        Directory.Delete(link);
        var appLink = Path.Combine(root, "app-link");
        Directory.CreateSymbolicLink(appLink, app);
        Reject<UnauthorizedAccessException>(() => new Binding(user, appLink));
        Directory.Delete(appLink);

        var saved = Path.Combine(target, "saved");
        File.Move(record, saved);
        File.CreateSymbolicLink(record, saved);
        Reject<UnauthorizedAccessException>(() => store.GetOrCreate());
        Reject<UnauthorizedAccessException>(() => store.SetDefault(old));
        Check(File.ReadAllText(saved) == initial.ToString("N"));
        File.Delete(record);
        File.Move(saved, record);
        var lockPath = Path.GetDirectoryName(record)! + ".lock";
        File.Delete(lockPath);
        File.CreateSymbolicLink(lockPath, saved);
        Reject<UnauthorizedAccessException>(() => store.GetOrCreate());
        Check(!File.Exists(saved));
        File.Delete(lockPath);

        foreach (var folder in new[] { Path.GetDirectoryName(record)!, launch, host, Path.GetDirectoryName(host)! })
        {
            var backup = folder + ".original";
            Directory.Move(folder, backup);
            Directory.CreateSymbolicLink(folder, target);
            Reject<UnauthorizedAccessException>(() => store.GetOrCreate());
            Reject<UnauthorizedAccessException>(() => store.SetDefault(old));
            if (folder == host || folder == Path.GetDirectoryName(host))
                Reject<UnauthorizedAccessException>(() => store.List());
            Check(!Directory.EnumerateFileSystemEntries(target).Any());
            Directory.Delete(folder);
            Directory.Move(backup, folder);
        }
        Check(store.GetOrCreate() == initial);
        Console.WriteLine("PASS redirected application, user data, Host, binding, lock and record paths");
    }

    private static Guid ConcurrentStartup(string root)
    {
        const int count = 8;
        var workers = new List<Process>();
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            start.ArgumentList.Add("--worker");
            for (int i = 0; i < count; i++) workers.Add(Process.Start(start)!);
            Check(SpinWait.SpinUntil(() => Directory.GetFiles(root, "*.ready").Length == count, 10000));
            File.WriteAllText(Path.Combine(root, "go"), "");
            var ids = new HashSet<Guid>();
            foreach (var worker in workers)
            {
                Check(worker.WaitForExit(10000) && worker.ExitCode == 0);
                ids.Add(Guid.ParseExact(worker.StandardOutput.ReadToEnd(), "N"));
            }
            return ids.Single();
        }
        finally
        {
            foreach (var worker in workers)
            {
                if (!worker.HasExited) { worker.Kill(); worker.WaitForExit(); }
                worker.Dispose();
            }
        }
    }

    private static int Worker()
    {
        var root = Directory.GetCurrentDirectory();
        Check(Path.GetFileName(root).StartsWith("Yomori-WorkspaceLaunch-", StringComparison.Ordinal));
        var binding = new Binding(Path.Combine(root, "User A"), Path.Combine(root, "App A"));
        File.WriteAllText($"{Environment.ProcessId}.ready", "");
        Check(SpinWait.SpinUntil(() => File.Exists("go"), 15000));
        Console.Write(binding.GetOrCreate().ToString("N"));
        return 0;
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed.");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
