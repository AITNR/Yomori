using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Host;
using Yomori.Transport;
using Yomori.WebBridge;

internal static partial class Checks
{
    private static int _count;
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        _count++;
    }

    private static async Task<int> Main(string[] args)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = timeout.Token;
        try
        {
            if (args is ["--window"]) { await Console.In.ReadLineAsync(ct); return 0; }
            if (args is ["--verify-picker-components"])
            {
                // Verify the independently built managed factory without constructing any capture source.
                Check(WebWindowSelector.LoadTextures() != null, "picker component factory");
                Console.WriteLine("PASS picker component factory");
                return 0;
            }
            if (args is ["--refuse-picker-components"])
            {
                try { _ = WebWindowSelector.LoadTextures(); return 1; }
                catch (Exception error) when (error is InvalidDataException or IOException)
                {
                    Check(!System.Runtime.Loader.AssemblyLoadContext.All.Any(a => a.Name == "Yomori.WindowPicker"),
                        "loaded part of a rejected component set");
                    Console.WriteLine("PASS rejected before component loading");
                    return 0;
                }
            }
            if (args is ["--host", var workspace, var epoch, var viewer])
            {
                await SyntheticHostAsync(Guid.Parse(workspace), Guid.Parse(epoch), int.Parse(viewer), ct);
                return 0;
            }
            if (args is ["--bridge"]) await BridgeAsync(ct);
            else if (args is ["--unavailable", var id, var stamp]) await UnavailableAsync(Guid.Parse(id), Guid.Parse(stamp), ct);
            else if (args.Length == 0)
            {
                await ProofChecksAsync();
                await SelectionChecksAsync(ct);
                await SuiteAsync(ct);
            }
            else throw new ArgumentException();
            Console.WriteLine(_count);
            if (args.Length == 0) Console.WriteLine($"PASS WebObservationHostChecks ({_count} checks)");
            return 0;
        }
        catch (Exception error)
        {
            var origin = new StackTrace(error, true).GetFrames().FirstOrDefault(f => f.GetFileLineNumber() > 0);
            Console.Error.WriteLine($"FAIL {error.GetType().Name} 0x{error.HResult:X8} in {Path.GetFileName(origin?.GetFileName())}, line {origin?.GetFileLineNumber()}");
            if (error is InvalidOperationException && error.TargetSite?.Name == nameof(Check)) Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static Process Start(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(file)!, RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
    }

    private static async Task RunBridgeAsync(string file, CancellationToken ct, params string[] args)
    {
        using var child = Start(file, args);
        try
        {
            await child.WaitForExitAsync(ct);
            Check(child.ExitCode == 0, "fixture Bridge rejected");
            _count += int.Parse((await child.StandardOutput.ReadLineAsync(ct))!);
        }
        finally { await StopAsync(child); }
    }

    private static string Stage(string root, string image, string source = "WebObservationHostChecks")
    {
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, image);
        CopyFixtureFile(Path.Combine(AppContext.BaseDirectory, source + ".exe"), file);
        foreach (var pattern in new[] { "*.dll", source + ".*.json" })
            foreach (var dep in Directory.EnumerateFiles(AppContext.BaseDirectory, pattern))
                CopyFixtureFile(dep, Path.Combine(root, Path.GetFileName(dep)));
        return file;
    }

    private static void CopyFixtureFile(string source, string destination)
    {
        File.Copy(source, destination);
        // Windows copies the source attributes too; only normalize our private copy.
        var attrs = File.GetAttributes(destination);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(destination, attrs & ~FileAttributes.ReadOnly);
    }

    private static async Task DeleteSuiteAsync(DirectoryInfo suite)
    {
        // Child exits are joined before cleanup. The Windows image mapping can
        // briefly outlive the process handle. Do not retry the test itself.
        for (int attempt = 0; ; attempt++)
        {
            try { Directory.Delete(suite.FullName, recursive: true); return; }
            catch (DirectoryNotFoundException) when (!Directory.Exists(suite.FullName)) { return; }
            catch (Exception ex) when (attempt < 8 && ex is (UnauthorizedAccessException or IOException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }
        }
    }

    private static async Task SuiteAsync(CancellationToken ct)
    {
        var suite = Directory.CreateTempSubdirectory("Yomori-Observation-");
        bool bodyFailed = false;
        try
        {
            var server = Path.Combine(suite.FullName, "app", "server");
            string host = Stage(server, "Yomori.Host.exe", "Yomori.Host");
            string bridge = Stage(Path.Combine(suite.FullName, "app", "webbridge"), "Yomori.WebBridge.exe");
            const string allow = "--allow-web-observation", graphics = "--allow-graphics", web = "--allow-web";
            foreach (string[] flags in new string[][] { [allow], [allow, web], [allow, graphics], [web, allow, graphics, allow],
                [web, "--allow-web-tasks", allow], [web, graphics, allow, "--unknown"] })
            {
                using var invalid = Start(host, ["--workspace", Guid.NewGuid().ToString(), .. flags]);
                try { await invalid.WaitForExitAsync(ct); Check(invalid.ExitCode == 2, "invalid startup combination"); }
                finally { await StopAsync(invalid); }
            }

            foreach (string[] flags in new string[][] { [], [web, graphics], [web, graphics, "--allow-web-tasks"], [web, graphics, allow] })
            {
                Guid id = Guid.NewGuid();
                var work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Yomori", "HostWorkspaces", id.ToString("N"));
                Check(!Directory.Exists(work), "expected fresh workspace");
                using var process = Start(host, ["--workspace", id.ToString(), .. flags]);
                try
                {
                    var line = await process.StandardOutput.ReadLineAsync(ct);
                    Check(line?.StartsWith("ready pid=") == true, "isolated Host failed to start");
                    Guid epoch = Guid.ParseExact(line!.Split("epoch=")[1], "N");
                    string name = WebObservationHostWire.Name(id, server);
                    Check(name != WebTaskWire.Name(id, server) && name != LocalPipe.Name(id, server), "pipe separation");
                    if (flags.Contains(allow))
                    {
                        using var other = new LocalObservationHost(id, epoch, server, ct);
                        Check(!await other.IsAvailableAsync(ct), "unknown image accepted");
                        await RunBridgeAsync(bridge, ct, "--unavailable", id.ToString(), epoch.ToString());
                    }
                    else
                    {
                        using var pipe = Client(name);
                        try { await pipe.ConnectAsync(250, ct); Check(false, "unexpected observation listener"); }
                        catch (TimeoutException) { Check(true, "off by default"); }
                    }
                }
                finally
                {
                    await StopAsync(process);
                    if (Directory.Exists(work) && !File.GetAttributes(work).HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(work, true);
                }
            }

            // Same-suite test apphosts exercise the real pipe ACL, token/image checks and build handshake.
            Stage(Path.Combine(suite.FullName, "fixture", "server"), "Yomori.Host.exe");
            var testBridge = Stage(Path.Combine(suite.FullName, "fixture", "webbridge"), "Yomori.WebBridge.exe");
            await RunBridgeAsync(testBridge, ct, "--bridge");
        }
        catch { bodyFailed = true; throw; }
        finally
        {
            try { await DeleteSuiteAsync(suite); }
            catch (Exception cleanup) when (bodyFailed)
            {
                // Do not let a secondary cleanup error hide the first failing assertion.
                Console.Error.WriteLine($"Fixture cleanup also failed: {cleanup.GetType().Name} 0x{cleanup.HResult:X8}");
            }
        }
    }

    private static string Server => Path.GetFullPath("../server", AppContext.BaseDirectory);
    private static NamedPipeClientStream Client(string name) => new(".", name, PipeDirection.InOut,
        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
    private static ObservationHostHello Hello(Guid workspace, Guid epoch) => new(workspace, epoch,
        WebObservationHostWire.Role, LocalPipe.Build, Environment.ProcessId);

    private static async Task UnavailableAsync(Guid workspace, Guid epoch, CancellationToken ct)
    {
        using var client = new LocalObservationHost(workspace, epoch, Server, ct);
        Check(!await client.IsAvailableAsync(ct) && client.Inspect("a") == null, "missing selection source");
        using var probe = Client(WebObservationHostWire.Name(workspace, Server));
        await probe.ConnectAsync(1500, ct);
        int pid = WebTaskWire.Verify(probe, Path.Combine(Server, "Yomori.Host.exe"));
        var hello = Hello(workspace, epoch);
        await LocalPipe.WriteAsync(probe, hello, ct);
        var welcome = await WebTaskWire.ReadAsync<ObservationHostWelcome>(probe, ct);
        Check(!welcome.Available && welcome.Host == (hello with { Pid = pid }), "enabled Host did not refuse capability");
    }
}
