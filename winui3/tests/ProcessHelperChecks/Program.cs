using System.Net;
using System.Runtime.InteropServices;
using Yomori.Services;

// Keep inherited stdout/stderr open until the observing test has returned. A fixed ping
// duration races heavily loaded runners and can finish before the reader observes timeout.
if (OperatingSystem.IsWindows() && args is ["--hold-output", var unique] && Guid.TryParseExact(unique, "N", out _))
{
    using var release = EventWaitHandle.OpenExisting("Yomori-test-pipes-" + unique);
    Console.WriteLine("fixture-private-pipe-output");
    release.WaitOne(TimeSpan.FromSeconds(45));
    return 0;
}

if (args is ["--task-scheduler-readonly"])
{
    var name = "YomoriAgent_DiagnosticAbsent_" + Guid.NewGuid().ToString("N");
    var check = AgentTaskInspection.ReadLocalTaskXml(name);
    Equal(AgentTaskInspection.TaskXmlQueryStatus.NotFound, check.Status, $"Win32 GetTask: {check.Error}");
    Console.WriteLine("PASS Task Scheduler read-only probe for an inert random name");
    return 0;
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("TTL and normalized keys", TestTtlAndNormalizedKeys),
    ("Concurrent lookup coalescing", TestConcurrentCoalescing),
    ("Query failure caching", TestFailureCaching),
    ("CIM probe results distinguish misses, failures and malformed output", TestCommandlineProbeResults),
    ("Process image fallback distinguishes confirmed misses and malformed output", TestTasklistImageResults),
    ("Bounded capacity eviction", TestCapacityEviction),
    ("AgentAutoStartTask CSV parsing and user scoping", TestAutoStartTaskParsingAndScoping),
    ("Ambiguous local autostart query uses a read-only scheduler result and fails closed", TestLocalAutostartQueryFallback),
    ("Agent key diagnostics preserve existing keys and omit file contents", TestAgentKeyDiagnostics),
    ("Nonzero command results retain the original correlation and exit code", TestCommandResultCorrelation),
    ("Command timeouts record the root process cleanup separately", TestCommandTimeoutCleanup),
    ("Command exit and inherited output pipe timeout are recorded separately", TestCommandPipeTimeout),
    ("RDP tool launch, exit, timeout and cancellation diagnostics", TestRdpToolRunDiagnostics),
    ("RDP tool exit code survives an inherited output pipe", TestRdpToolInheritedPipes),
    ("RDP tool process evidence distinguishes absence, partial snapshots and reused PIDs", TestRdpToolProcessEvidence),
    ("GitHub token verification preserves current credentials and omits secrets", TestGitHubTokenDiagnostics),
    ("RDP operation lock distinguishes contention, fallback and release errors", TestRdpOperationLockDiagnostics),
    ("WTS query logs the original session error and decodes strings within the returned buffer", TestWtsQueryDiagnostics),
    ("Controller return distinguishes command failures, cancellation and console readback", TestControllerReturnDiagnostics),
};

var failures = new List<string>();
foreach (var test in tests)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failures.Add($"{test.Name}: {ex.Message}");
        Console.WriteLine($"FAIL {test.Name}: {ex.Message}");
    }
}

Console.WriteLine($"{tests.Length - failures.Count}/{tests.Length} test groups passed.");
if (failures.Count > 0)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, failures));
    return 1;
}

return 0;

static Task TestWtsQueryDiagnostics()
{
    const string id = "812df207b3a1";
    const string privateUser = "private-wts-fixture-user";
    var empty = Marshal.StringToHGlobalUni("");
    var name = Marshal.StringToHGlobalUni(privateUser);
    try
    {
        Assert(WtsSessionQuery.ReadTerminatedString(empty, sizeof(char)) == "", "a terminated empty WTS field is a valid observation");
        Assert(WtsSessionQuery.ReadTerminatedString(name, (uint)(privateUser.Length * sizeof(char))) is null,
            "reading an unterminated result must stop at the reported size");
        Assert(WtsSessionQuery.ReadTerminatedString(name, 3) is null, "an odd byte count is invalid UTF-16");
        Assert(WtsSessionQuery.ReadTerminatedString(name, (uint)((privateUser.Length + 1) * sizeof(char))) == privateUser,
            "a valid WTS string retains its contents");
    }
    finally
    {
        Marshal.FreeHGlobal(empty);
        Marshal.FreeHGlobal(name);
    }

    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    var directory = Directory.CreateTempSubdirectory("yomori-wts-diagnostics-");
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        const uint missingSession = 0x7FFFFFFF;
        var queried = NativeMethods.WTSQuerySessionInformationW(IntPtr.Zero, missingSession, NativeMethods.WtsUserName, out var buffer, out _);
        var nativeCode = Marshal.GetLastPInvokeError();
        if (queried && buffer != IntPtr.Zero) NativeMethods.WTSFreeMemory(buffer);
        Assert(!queried && nativeCode != 0, "the invalid session must fail the native WTS query");
        Assert(WtsSessionQuery.ReadString(IntPtr.Zero, missingSession, NativeMethods.WtsUserName, id) is null,
            "an unknown session cannot be treated as a valid empty user name");
        var journal = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        Assert(journal.Any(line => line.Contains("rdp-session.query-wts-attribute ") &&
            line.Contains($" {id} {missingSession} warning ") && line.Contains($"native={nativeCode} count=5")),
            "WTS reports the session, invalid-session Win32 code and user-name attribute");
        Assert(journal.All(line => !line.Contains(privateUser)), "the diagnostic journal contains no WTS string payload");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
    return Task.CompletedTask;
}

static Task TestAgentKeyDiagnostics()
{
    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    var directory = Directory.CreateTempSubdirectory("yomori-key-diagnostics-");
    var keyPath = Path.Combine(directory.FullName, "agent.key");
    const string id = "faca7799bead";
    const string synthetic = "private-test-key-content";
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        Assert(AgentKeyStore.ReadKey(keyPath, id) is null, "an absent key remains a normal unconfigured state");
        File.WriteAllText(keyPath, " ");
        Assert(AgentKeyStore.ReadKey(keyPath, id) is null, "an empty file is rejected");
        File.WriteAllText(keyPath, synthetic);
        Assert(AgentKeyStore.ReadKey(keyPath, id) is null, "malformed key data is rejected");
        File.WriteAllText(keyPath, new string('a', 4097));
        Assert(AgentKeyStore.ReadKey(keyPath, id) is null, "oversize key data is rejected");
        var original = Convert.ToBase64String(new byte[32]);
        File.WriteAllText(keyPath, original);
        Assert(AgentKeyStore.ReadKey(keyPath, id) == original, "valid 32-byte key data remains readable");
        Assert(!AgentKeyStore.WriteKey(keyPath, "", "fixture", "", true, out _, id) &&
            File.ReadAllText(keyPath) == original, "rejected rotation preserves the previous file");

        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        if (principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            using (File.Open(keyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var changed = AgentKeyStore.WriteKey(keyPath, synthetic, "fixture", identity.Name, true, out var reason, id);
                Assert(!changed && reason.StartsWith("替换 agent.key 失败", StringComparison.Ordinal), "a locked key fails specifically at replacement");
                Assert(File.ReadAllText(keyPath) == original, "atomic replacement leaves the previous key intact");
            }
            Assert(AgentKeyStore.WriteKey(keyPath, synthetic, "fixture", identity.Name, true, out _, id), "replacement succeeds once the file is released");
            Assert(AgentKeyStore.ReadKey(keyPath, id) == AgentKeyStore.DeriveKey(synthetic, "fixture"), "the protected file contains the whole new key");
            Assert(!Directory.EnumerateFiles(directory.FullName, "agent.key.*.tmp").Any(), "the attempt leaves no temporary key files");
        }

        var journal = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "failures-*.log").SelectMany(File.ReadAllLines).ToArray();
        foreach (var stage in new[] { "read-empty", "read-invalid", "read-oversize", "empty-password" })
            Assert(journal.Any(line => line.Contains($"[failure-v1] agent-key.{stage} ", StringComparison.Ordinal) &&
                line.Contains($" {id} ", StringComparison.Ordinal)), $"Missing diagnostic {stage}.");
        Assert(!journal.Any(line => line.Contains(synthetic, StringComparison.Ordinal) || line.Contains(original, StringComparison.Ordinal)),
            "credential and key contents stay out of all diagnostic lines");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
    return Task.CompletedTask;
}

static Task TestCommandResultCorrelation()
{
    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    var directory = Directory.CreateTempSubdirectory("yomori-command-result-");
    const string id = "faca7799bead";
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var outcome = ProcessHelper.RunCommand(command, "/d /c exit 17", timeoutMs: 8000, correlation: id);
        Assert(!outcome.Ok && outcome.ExitCode == 17, "starting a child process does not imply that its command succeeded");
        var records = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "failures-*.log").SelectMany(File.ReadAllLines);
        Assert(records.Any(line => line.Contains("[failure-v1] process.nonzero-exit ", StringComparison.Ordinal) &&
            line.Contains($" {id} 17 error", StringComparison.Ordinal)), "the exit code and caller ID reach the journal together");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
    return Task.CompletedTask;
}

static Task TestCommandTimeoutCleanup()
{
    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    var directory = Directory.CreateTempSubdirectory("yomori-command-stop-");
    const string id = "a03da57c9f87";
    const string privateArgument = "private-timeout-command";
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var result = ProcessHelper.RunCommand(command, $"/d /q /c ping.exe -n 30 127.0.0.1 >nul & rem {privateArgument}",
            timeoutMs: 500, correlation: id);
        Assert(!result.Ok && result.ExitCode == -1 && result.Detail.Contains("超时"), "cleanup preserves the original timeout result");
        var rows = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "failures-*.log").SelectMany(File.ReadAllLines).ToArray();
        Assert(rows.Any(row => row.Contains("[failure-v1] process.wait-timeout ") && row.Contains($" {id} 500 error")),
            "the caller ID and original wait limit reach the journal");
        var confirmed = rows.Single(row => row.Contains("[failure-v1] process.command-root-exited ") && row.Contains($" {id} "));
        var fields = confirmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var idIndex = Array.IndexOf(fields, id);
        Assert(idIndex >= 0 && int.TryParse(fields[idIndex + 1], out var pid) && pid > 0 && fields[idIndex + 2] == "info",
            "the separate root exit confirmation carries the actual PID");
        Assert(rows.All(row => !row.Contains(privateArgument)), "command arguments stay out of the journal");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
    return Task.CompletedTask;
}

static Task TestTasklistImageResults()
{
    const string image = "fixture.exe";
    Assert(ProcessHelper.ParseTasklistImage("\"fixture.exe\",\"1234\",\"Console\",\"1\",\"5,000 K\"\r\n", image) is true,
        "a valid CSV row for the exact image is a confirmed match");
    Assert(ProcessHelper.ParseTasklistImage("\"other-fixture.exe\",\"1234\",\"Console\",\"1\",\"5,000 K\"\r\n", image) is false,
        "a longer filename containing the target is a miss");
    Assert(ProcessHelper.ParseTasklistImage("INFO: No tasks are running which match the specified criteria.", image) is false,
        "an English empty result confirms absence");
    Assert(ProcessHelper.ParseTasklistImage("信息: 没有运行的任务匹配指定标准。", image) is false,
        "a Chinese empty result confirms absence");
    Assert(ProcessHelper.ParseTasklistImage("\"没有运行的任务.exe\",\"1234\",\"Console\",\"1\",\"5,000 K\"", "没有运行的任务.exe") is true,
        "an image name inside a CSV row cannot be mistaken for a status message");
    Assert(ProcessHelper.ParseTasklistImage("", image) is null &&
        ProcessHelper.ParseTasklistImage("ERROR: fixture.exe access denied", image) is null &&
        ProcessHelper.ParseTasklistImage("\"fixture.exe\",\"x\"", image) is null &&
        ProcessHelper.ParseTasklistImage("\"other.exe\",\"1234\"", image) is null &&
        ProcessHelper.ParseTasklistImage("\"other.exe\",\"1234\",\"Console\",\"1\",\"5,000 K\"\ntruncated", image) is null,
        "empty, denied and malformed output cannot confirm absence or presence");

    if (OperatingSystem.IsWindows())
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Assert(ProcessHelper.ObserveProcessName(process.ProcessName) is true, "the managed image probe finds the current process");
        Assert(ProcessHelper.ObserveProcessName($"yomori-missing-{Guid.NewGuid():N}") is false, "a successful empty enumeration confirms absence");
    }
    return Task.CompletedTask;
}

static (EventWaitHandle Gate, string Command) HoldOutput()
{
    var id = Guid.NewGuid().ToString("N");
    var image = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test process image");
    var entry = Path.GetFileNameWithoutExtension(image).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        ? $" \"{System.Reflection.Assembly.GetExecutingAssembly().Location}\"" : "";
    return (new EventWaitHandle(false, EventResetMode.ManualReset, "Yomori-test-pipes-" + id),
        $"start \"\" /b \"{image}\"{entry} --hold-output {id}");
}

static Task TestCommandPipeTimeout()
{
    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    var directory = Directory.CreateTempSubdirectory("yomori-command-pipe-");
    const string id = "e3a0982b0fff";
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var hold = HoldOutput();
        using var release = hold.Gate;
        (bool Ok, int ExitCode, string Detail) result;
        try { result = ProcessHelper.RunCommand(command, "/d /q /c " + hold.Command + " & exit /b 0",
            timeoutMs: 10000, preserveOutput: true, correlation: id); }
        finally { release.Set(); }
        Assert(!result.Ok && result.ExitCode == 0, $"expected root exit and retained pipe, got ok={result.Ok}, code={result.ExitCode}");
        var journal = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        Assert(journal.Any(row => row.Contains("[failure-v1] process.command-pipes-timeout ", StringComparison.Ordinal) &&
            row.Contains($" {id} 0 error", StringComparison.Ordinal)), "pipe timeout retains the actual exit code and operation ID");
        Assert(journal.All(row => !row.Contains("--hold-output") && !row.Contains("fixture-private-pipe-output")), "command arguments and pipe content stay out of logs");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
    return Task.CompletedTask;
}

static async Task TestRdpToolRunDiagnostics()
{
    var directory = Directory.CreateTempSubdirectory("yomori-rdp-tool-");
    const string id = "8ac62335d082";
    const string privateOutput = "synthetic-private-tool-output";
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var failed = await RdpToolRunner.RunAsync(command,
            $"/d /c \"echo {privateOutput} 1>&2 & exit /b 17\"", TimeSpan.FromSeconds(10), CancellationToken.None, id);
        Assert(failed.ExitCode == 17 && failed.ExitCodeObserved && !failed.TimedOut && !failed.OutputDrainInterrupted && failed.ProcessId > 0,
            "tool result preserves the exit code, output completion and PID");
        Assert(failed.OutputTail.Contains(privateOutput, StringComparison.Ordinal), "result still includes the original output tail");

        var missing = await RdpToolRunner.RunAsync(Path.Combine(directory.FullName, "missing.exe"), "",
            TimeSpan.FromSeconds(3), CancellationToken.None, id);
        Assert(missing.ExitCode == -1 && missing.ProcessId == 0, "failed startup has no PID");

        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        const string waitArgs = "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 2\"";
        Yomori.Models.RdpToolProcessRecord? registered = null;
        var timedOut = await RdpToolRunner.RunAsync(shell, waitArgs, TimeSpan.FromMilliseconds(100), CancellationToken.None, id,
            record => registered = record);
        Assert(timedOut.TimedOut && timedOut.ProcessId > 0 && registered is not null && registered.Pid == timedOut.ProcessId &&
            registered.StartTimeUtcTicks == timedOut.StartTimeUtcTicks && registered.StartTimeUtcTicks > 0,
            "the start callback captures the identity used to recheck the timed-out tool");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = await RdpToolRunner.RunAsync(shell, waitArgs, TimeSpan.FromSeconds(10), cancellation.Token, id,
            _ => throw new IOException(privateOutput));
        Assert(cancelled.TimedOut && cancelled.Cancelled && !cancelled.ExitCodeObserved,
            "caller retains the result-unknown contract for an interrupted wait");
        RdpToolRunner.DescribeRunning(new RdpToolRunResult(-1, true, ""), "测试工具", id);

        var records = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        Assert(records.Any(line => line.Contains("[failure-v1] rdp-tool.exit ", StringComparison.Ordinal) &&
            line.Contains($" {id} 17 error", StringComparison.Ordinal)), "journal records the actual nonzero exit code");
        foreach (var operation in new[] { "start", "timed-out", "cancelled", "record-started-process", "running-pid-unavailable" })
            Assert(records.Any(line => line.Contains($"[failure-v1] rdp-tool.{operation} ", StringComparison.Ordinal) &&
                line.Contains($" {id} ", StringComparison.Ordinal)), $"missing correlated record for {operation}");
        Assert(records.All(line => !line.Contains(privateOutput, StringComparison.Ordinal) &&
            !line.Contains(directory.FullName, StringComparison.OrdinalIgnoreCase)), "journal omits paths, arguments and child output");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
}

static async Task TestRdpToolInheritedPipes()
{
    if (!OperatingSystem.IsWindows()) return;
    var directory = Directory.CreateTempSubdirectory("yomori-rdp-tool-pipe-");
    const string id = "36a299f812be";
    const string privateText = "fixture-private-tool-args";
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var timeout = TimeSpan.FromSeconds(3);
        var hold = HoldOutput();
        using var release = hold.Gate;
        RdpToolRunResult result;
        try { result = await RdpToolRunner.RunAsync(command, $"/d /q /c echo {privateText} & {hold.Command} & exit /b 17",
            timeout, CancellationToken.None, id); }
        finally { release.Set(); }
        Assert(result.ExitCodeObserved && result.ExitCode == 17 && result.OutputDrainInterrupted && !result.TimedOut && !result.Cancelled,
            "the real root exit code survives inherited-pipe timeout");
        Assert(result.DescribeIncompleteWait(timeout)?.Contains("退出码 17", StringComparison.Ordinal) == true,
            "callers still treat unfinished output as a distinct incomplete result");
        var journal = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        var exit = Array.FindIndex(journal, line => line.Contains("[failure-v1] rdp-tool.exit ") && line.Contains($" {id} 17 error"));
        var drain = Array.FindIndex(journal, line => line.Contains("[failure-v1] rdp-tool.output-drain-timeout ") &&
            line.Contains($" {id} 17 warning") && line.Contains(" count="));
        Assert(exit >= 0 && drain > exit && journal.All(line => !line.Contains(privateText) && !line.Contains("fixture-private-pipe-output")),
            "the journal records the known exit before the redacted pipe timeout");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
}

static Task TestRdpToolProcessEvidence()
{
    var directory = Directory.CreateTempSubdirectory("yomori-rdp-tree-");
    const string id = "dee0b776012a";
    const string privateName = "fixture-private-tool.exe";
    const string privateMessage = "fixture-private-os-message";
    var root = new Yomori.Models.RdpToolProcessRecord { Pid = 400, StartTimeUtcTicks = 100 };
    List<RdpToolProcessTree.RdpProcess> snapshot = [new(400, 1, privateName), new(500, 400, "child.exe")];
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        var running = RdpToolProcessTree.Observe(root, snapshot, false, _ => 100, id);
        Assert(running.State == RdpToolProcessTree.ProcessState.Running && running.Detail.Contains("pid 500"),
            "an incomplete snapshot can still prove the matching root and child are active");
        var reused = RdpToolProcessTree.Observe(root, snapshot, true, _ => 200, id);
        Assert(reused.State == RdpToolProcessTree.ProcessState.Unverified && !reused.Detail.Contains(privateName),
            "reused PIDs cannot attribute the current descendants to the old run");
        Assert(RdpToolProcessTree.Observe(root, [snapshot[0]], true, _ => 200, id).State == RdpToolProcessTree.ProcessState.Exited,
            "a reused root with a complete snapshot and no conflicting child has exited");
        Assert(RdpToolProcessTree.Observe(root, [snapshot[1]], true, _ => throw new InvalidOperationException(), id).State ==
            RdpToolProcessTree.ProcessState.Running, "a complete snapshot still finds an orphaned child");
        Assert(RdpToolProcessTree.Observe(root, [snapshot[1]], false, _ => null, id).State == RdpToolProcessTree.ProcessState.Unverified,
            "a partial snapshot omitting the root cannot confirm child ownership");
        Assert(RdpToolProcessTree.Observe(root, [], false, _ => null, id).State == RdpToolProcessTree.ProcessState.Unverified &&
            RdpToolProcessTree.Observe(root, [], true, _ => null, id).State == RdpToolProcessTree.ProcessState.Exited,
            "incomplete silence is distinct from a confirmed absence");
        var denied = RdpToolProcessTree.Observe(root, [snapshot[0]], true,
            _ => throw new System.ComponentModel.Win32Exception(5, privateMessage), id);
        Assert(denied.State == RdpToolProcessTree.ProcessState.Unverified, "denied identity query cannot confirm exit");
        var legacy = new Yomori.Models.RdpToolProcessRecord { Pid = root.Pid };
        Assert(RdpToolProcessTree.Observe(legacy, [snapshot[0]], true, _ => throw new InvalidOperationException(), id).State ==
            RdpToolProcessTree.ProcessState.Running, "older PID-only records retain their existing fallback");

        var records = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        foreach (var operation in new[] { "process-pid-reused", "process-descendants-unverified", "process-tree-unverified",
            "read-process-start-time", "process-pid-only" })
            Assert(records.Any(row => row.Contains($"[failure-v1] rdp-tool.{operation} ") && row.Contains($" {id} 400 ")),
                $"{operation} preserves the caller correlation and target PID");
        Assert(records.Any(row => row.Contains($" {id} 400 warning ") && row.Contains("native=5")) &&
            records.All(row => !row.Contains(privateName) && !row.Contains(privateMessage)),
            "structured identity diagnostics retain the original Win32 code and omit private strings");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
    return Task.CompletedTask;
}

static async Task TestGitHubTokenDiagnostics()
{
    var directory = Directory.CreateTempSubdirectory("yomori-github-token-test-");
    const string id = "ad85395f20be";
    const string firstValue = "test_fixture_first_token_not_real";
    const string secondValue = "test_fixture_latest_token_not_real";
    string? entry = null;
    var readFails = false;
    var deleteFails = false;
    var deleteCalls = 0;
    var store = new GitHubTokenStore(
        _ => (readFails ? CredentialReadStatus.Failed : entry is null ? CredentialReadStatus.Missing : CredentialReadStatus.Found, entry),
        (value, _) => { entry = value; return true; },
        _ => { deleteCalls++; if (deleteFails) return false; entry = null; return true; });

    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        Assert(store.DescribeState(id).StartsWith("未配置", StringComparison.Ordinal), "missing credential is reported as absent");
        readFails = true;
        Assert(store.DescribeState(id).Contains(id, StringComparison.Ordinal), "credential read failure exposes a diagnostic ID");
        readFails = false;

        var first = store.Save(firstValue, id).Saved!;
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pendingClient = new HttpClient(new TokenProbeHandler(async (request, _) =>
        {
            Assert(request.Headers.Authorization?.Parameter == firstValue, "probe is sent with the token from its own save");
            var delayed = await response.Task;
            delayed.RequestMessage = request;
            return delayed;
        }));
        var pendingProbe = GitHubTokenProbeRunner.ProbeAsync(pendingClient, first, id);
        var latest = store.Save(secondValue, id).Saved!;
        response.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert((await pendingProbe).State == GitHubTokenProbe.Invalid, "GitHub 401 identifies the rejected snapshot");
        Assert(store.RemoveRejected(first, id) == GitHubTokenStore.RejectedTokenRemoval.Superseded &&
            entry == secondValue && deleteCalls == 0, "a late rejection cannot clear the newer entry");

        Assert(await Probe(HttpStatusCode.OK, "{}") == GitHubTokenProbe.Unverified, "missing quota fields are inconclusive");
        Assert(await Probe(HttpStatusCode.OK, "{" + secondValue) == GitHubTokenProbe.Unverified, "invalid JSON is inconclusive");
        Assert(await Probe(HttpStatusCode.OK, """{"resources":{"core":{"limit":60,"remaining":50}}}""") ==
            GitHubTokenProbe.Unverified, "an anonymous quota does not prove the credential is invalid");
        Assert(await Probe(HttpStatusCode.OK, """{"resources":{"core":{"limit":5000,"remaining":4312}}}""") ==
            GitHubTokenProbe.Valid, "an authenticated quota can validate the saved credential");
        Assert(await Probe(HttpStatusCode.TooManyRequests, "") == GitHubTokenProbe.Unverified, "a rate limit preserves the credential");
        Assert(await Probe(HttpStatusCode.Unauthorized, "", externalEndpoint: true) == GitHubTokenProbe.Unverified,
            "a response from another endpoint cannot invalidate the credential");
        Assert(await Probe(HttpStatusCode.Unauthorized, "", stripAuthorization: true) == GitHubTokenProbe.Unverified,
            "a final request without authorization cannot invalidate the credential");
        Assert(await Probe(HttpStatusCode.Unauthorized, "") == GitHubTokenProbe.Invalid, "GitHub 401 can invalidate the current entry");
        using var timeoutClient = new HttpClient(new TokenProbeHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException())));
        Assert((await GitHubTokenProbeRunner.ProbeAsync(timeoutClient, latest, id)).State == GitHubTokenProbe.Unverified,
            "an interrupted HTTP request without caller cancellation is inconclusive");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert((await GitHubTokenProbeRunner.ProbeAsync(timeoutClient, latest, id, cancellation.Token)).State == GitHubTokenProbe.Unverified,
            "caller cancellation is recorded separately");

        deleteFails = true;
        Assert(store.RemoveRejected(latest, id) == GitHubTokenStore.RejectedTokenRemoval.Failed && entry == secondValue,
            "credentials are preserved when deletion fails");
        deleteFails = false;
        Assert(store.RemoveRejected(latest, id) == GitHubTokenStore.RejectedTokenRemoval.Cleared && entry is null,
            "the current rejected credential can be cleared after the failure is resolved");

        var journal = File.ReadAllText(Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "*.log").Single());
        foreach (var stage in new[] { "read-failed", "probe-rejected", "stale-rejection", "probe-invalid-quota", "probe-parse-response",
            "probe-quota-unconfirmed", "probe-http", "probe-unexpected-endpoint", "probe-authorization-missing",
            "probe-timeout", "probe-cancelled", "clear-failed" })
            Assert(journal.Split('\n').Any(line => line.Contains($"github-token.{stage} ", StringComparison.Ordinal) &&
                line.Contains($" {id} ", StringComparison.Ordinal)), $"Missing correlated diagnostic {stage}.");
        Assert(!journal.Contains(firstValue, StringComparison.Ordinal) && !journal.Contains(secondValue, StringComparison.Ordinal),
            "no complete token or malformed response body reaches the journal");

        async Task<GitHubTokenProbe> Probe(HttpStatusCode status, string json, bool externalEndpoint = false, bool stripAuthorization = false)
        {
            using var redirected = externalEndpoint ? new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/rate_limit") : null;
            using var client = new HttpClient(new TokenProbeHandler((request, _) =>
            {
                if (stripAuthorization) request.Headers.Authorization = null;
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    RequestMessage = redirected ?? request,
                    Content = new StringContent(json),
                });
            }));
            return (await GitHubTokenProbeRunner.ProbeAsync(client, latest, id)).State;
        }
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
}

static async Task TestRdpOperationLockDiagnostics()
{
    if (!OperatingSystem.IsWindows()) return;
    var directory = Directory.CreateTempSubdirectory("yomori-operation-lock-test-");
    const string id = "529af933";
    const string privateDetail = "synthetic-lock-access-detail";
    var peerName = @"Local\Yomori.LockFixture." + Guid.NewGuid().ToString("N");
    using var peer = new Semaphore(1, 1, peerName);
    using var gate = new SemaphoreSlim(1, 1);
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        Semaphore Open(string name) => name.StartsWith(@"Global\", StringComparison.Ordinal)
            ? throw new UnauthorizedAccessException(privateDetail) : Semaphore.OpenExisting(peerName);

        Assert(RdpOperationLock.TryAcquireCore(gate, Open, TimeSpan.Zero, out var lease, out _, id) && lease is not null,
            "global access failure falls back to a local semaphore");
        using (lease)
        {
            Assert(lease!.Name.StartsWith(@"Local\", StringComparison.Ordinal) && lease.DiagnosticId == id,
                "lease reports the acquired scope and operation ID");
            Assert(!RdpOperationLock.TryAcquireCore(gate, Open, TimeSpan.Zero, out _, out var reason, id) &&
                reason.Contains(id, StringComparison.Ordinal), "a competing in-process attempt reports its diagnostic ID");
            await Task.Run(lease.Dispose);
            lease.Dispose();
        }

        Assert(peer.WaitOne(TimeSpan.Zero), "release is permitted across threads and disposal is idempotent");
        try
        {
            Assert(!RdpOperationLock.TryAcquireCore(gate, _ => Semaphore.OpenExisting(peerName), TimeSpan.Zero, out _, out _, id),
                "named semaphore contention has a distinct failure path");
            Assert(gate.CurrentCount == 1, "failed cross-process acquisition releases the in-process gate");
        }
        finally { peer.Release(); }

        Assert(RdpOperationLock.TryAcquireCore(gate, _ => Semaphore.OpenExisting(peerName), TimeSpan.Zero,
            out var releaseTest, out _, id), "lock can be reused after contention");
        using (releaseTest) peer.Release(); // Force the leased semaphore to be full before disposal.
        Assert(gate.CurrentCount == 1, "a failed named release does not strand the in-process gate");

        var journal = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        foreach (var operation in new[] { "open-global", "local-acquired", "in-process-timeout", "global-timeout", "release-named" })
            Assert(journal.Any(line => line.Contains($"rdp-operation-lock.{operation} ", StringComparison.Ordinal) &&
                line.Contains($" {id} ", StringComparison.Ordinal)), $"Missing correlated diagnostic {operation}.");
        Assert(journal.All(line => !line.Contains(privateDetail, StringComparison.Ordinal) &&
            !line.Contains(peerName, StringComparison.Ordinal)), "private exception text and semaphore names stay out of the journal");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
}

static async Task TestControllerReturnDiagnostics()
{
    if (!OperatingSystem.IsWindows()) return;
    const string id = "f76b836e2c14";
    const string privateText = "synthetic-controller-output";
    const string privateError = "synthetic-console-exception-detail";
    var directory = Directory.CreateTempSubdirectory("yomori-controller-return-");
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        var command = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /c \"echo {privateText} 1>&2 & exit /b 17\"");
        var exited = await ControllerSessionReturnService.RunCommandAsync(command, TimeSpan.FromSeconds(10), CancellationToken.None, id);
        Assert(exited.Started && exited.ExitCode == 17 && !exited.TimedOut, "actual nonzero exit code survives output draining");

        var missing = new System.Diagnostics.ProcessStartInfo(Path.Combine(directory.FullName, "missing.exe"));
        var failed = await ControllerSessionReturnService.RunCommandAsync(missing, TimeSpan.FromSeconds(3), CancellationToken.None, id);
        Assert(!failed.Started && failed.Error.Length != 0, "launch failure remains distinct from process exit");

        const uint expected = 9;
        var calls = 0;
        var verified = await ControllerSessionReturnService.WaitForConsoleAsync(() => ++calls == 1
            ? throw new IOException(privateError) : expected, expected, TimeSpan.FromSeconds(2), CancellationToken.None, id);
        Assert(verified.Verified && verified.SessionId == expected, "temporary console query error can recover to verified success");

        var absent = await ControllerSessionReturnService.WaitForConsoleAsync(() => NativeMethods.WtsNoActiveConsoleSession,
            expected, TimeSpan.Zero, CancellationToken.None, id);
        Assert(!absent.Verified && absent.SessionId is null, "an unattached console does not manufacture a session zero");
        var mismatch = await ControllerSessionReturnService.WaitForConsoleAsync(() => 5, expected, TimeSpan.Zero, CancellationToken.None, id);
        Assert(!mismatch.Verified && mismatch.SessionId == 5, "the observed mismatched session remains available");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var skipped = await ControllerSessionReturnService.RunCommandAsync(command, TimeSpan.FromSeconds(3), cancellation.Token, id);
        Assert(skipped.Cancelled && !skipped.Started, "pre-cancelled command never starts");
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var waiting = new System.Diagnostics.ProcessStartInfo(shell, "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 2\"");
        var timeout = await ControllerSessionReturnService.RunCommandAsync(waiting, TimeSpan.FromMilliseconds(100), CancellationToken.None, id);
        Assert(timeout.Started && timeout.TimedOut && !timeout.Cancelled, "a submitted process exceeding the wait budget is unconfirmed");
        var coordinator = new ControllerSessionReturnCoordinator(new ControllerSessionReturnService());
        coordinator.Dispose();
        coordinator.CancelPending();
        var disposed = await coordinator.RequestAsync("fixture", true, true, CancellationToken.None, id);
        Assert(disposed.Outcome == Yomori.Models.ControllerSessionReturnOutcome.Cancelled, "disposing the coordinator prevents new commands");

        var journal = string.Join('\n', Directory.EnumerateFiles(Path.Combine(directory.FullName, "failures"), "*.log")
            .SelectMany(File.ReadAllLines));
        foreach (var stage in new[] { "command-exit", "start-command", "verify-read-console", "verify-read-console-recovered",
            "verified", "verify-unconfirmed", "cancelled-before-start", "cancelled-before-query", "command-timeout" })
            Assert(journal.Split('\n').Any(line => line.Contains($"controller-return.{stage} ", StringComparison.Ordinal) &&
                line.Contains($" {id} ", StringComparison.Ordinal)), $"Missing controller return evidence for {stage}.");
        Assert(journal.Contains($" {id} 17 error", StringComparison.Ordinal), "journal includes the process exit code");
        Assert(!journal.Contains(privateText, StringComparison.Ordinal) && !journal.Contains(privateError, StringComparison.Ordinal) &&
            !journal.Contains(directory.FullName, StringComparison.OrdinalIgnoreCase), "journal omits output, raw exception messages and paths");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
}

static Task TestTtlAndNormalizedKeys()
{
    var now = 1000L;
    var queries = 0;
    var cache = new CommandlineKeywordQueryCache(
        _ => { queries++; return true; },
        TimeSpan.FromMilliseconds(750),
        capacity: 4,
        clock: () => now);

    Assert(cache.Lookup("Game.exe") == true, "first lookup returns the query result");
    Equal(1, queries, "first lookup runs exactly one query");

    now += 749;
    Assert(cache.Lookup("  game.EXE  ") == true, "a fresh case-insensitive entry is reused");
    Equal(1, queries, "fresh cache hit does not start another query");

    now += 1;
    Assert(cache.Lookup("GAME.exe") == true, "the boundary is refreshed after the TTL expires");
    Equal(2, queries, "expired entry runs a new query at the exact TTL boundary");
    return Task.CompletedTask;
}

static async Task TestConcurrentCoalescing()
{
    var queries = 0;
    var started = new ManualResetEventSlim(false);
    var release = new ManualResetEventSlim(false);
    var cache = new CommandlineKeywordQueryCache(
        _ =>
        {
            if (Interlocked.Increment(ref queries) == 1)
            {
                started.Set();
            }

            release.Wait(TimeSpan.FromSeconds(5));
            return true;
        },
        TimeSpan.FromSeconds(5),
        capacity: 4,
        clock: () => 0);

    var lookups = Enumerable.Range(0, 8)
        .Select(_ => Task.Run(() => cache.Lookup("same-keyword")))
        .ToArray();

    Assert(started.Wait(TimeSpan.FromSeconds(2)), "the first query starts");
    await Task.Delay(100);
    Equal(1, Volatile.Read(ref queries), "concurrent callers join one in-flight query");

    release.Set();
    var results = await Task.WhenAll(lookups).WaitAsync(TimeSpan.FromSeconds(5));
    Assert(results.All(result => result == true), "every joined caller receives the shared result");
    Equal(1, Volatile.Read(ref queries), "query count stays at one after all callers return");
}

static Task TestFailureCaching()
{
    var now = 0L;
    var queries = 0;
    var cache = new CommandlineKeywordQueryCache(
        _ =>
        {
            queries++;
            if (queries == 1) throw new InvalidOperationException("query failed");
            return false;
        },
        TimeSpan.FromMilliseconds(500),
        capacity: 4,
        clock: () => now);

    Assert(cache.Lookup("broken") is null, "an exception leaves the observation unresolved");
    Assert(cache.Lookup("BROKEN") is null, "the unresolved result is reused within its TTL");
    Equal(1, queries, "exception result is cached briefly instead of retrying every poll");

    now = 500;
    Assert(cache.Lookup("broken") == false, "a retry can prove absence after a failed observation");
    Equal(2, queries, "failure retry starts exactly one new query");
    return Task.CompletedTask;
}

static Task TestCommandlineProbeResults()
{
    var directory = Directory.CreateTempSubdirectory("yomori-commandline-probe-");
    const string id = "b244698def48";
    const string sensitive = "SYNTHETIC PRIVATE PROCESS COMMAND";
    FailureLog.Configure(directory.FullName, directory.FullName);
    try
    {
        bool? Parse(string result, int exitCode = 0, int stderr = 0, int extra = 0) =>
            ProcessHelper.ParseCommandlineQueryResult(result, result.Length + extra, stderr, exitCode, id, 17);
        Assert(Parse("hit\r\n") == true, "a complete hit token confirms presence");
        Assert(Parse("absent\r\n") == false, "a complete absence token confirms absence");
        Assert(Parse("absent", extra: 1024) is null, "a truncated token cannot confirm absence");
        Assert(Parse("absent", stderr: 73) is null, "an error stream invalidates apparent absence");
        Assert(Parse("error:-2146233088:6\r\n", exitCode: 1) is null, "CIM failure remains unresolved");
        Assert(Parse(sensitive) is null, "unrecognized output cannot confirm presence");
        var journal = Directory.GetFiles(Path.Combine(directory.FullName, "failures"), "failures-*.log").SelectMany(File.ReadAllLines).ToArray();
        Assert(journal.Any(line => line.Contains("process.commandline-cim-hresult ") && line.Contains($" {id} -2146233088 error")), "raw HRESULT retained");
        Assert(journal.Any(line => line.Contains("process.commandline-cim-status ") && line.Contains($" {id} 6 error")), "raw CIM status retained");
        Assert(journal.Any(line => line.Contains("process.commandline-stderr ") && line.Contains("count=73")), "stderr character count retained");
        Assert(!journal.Any(line => line.Contains(sensitive)), "unrecognized stdout stays private");
    }
    finally
    {
        FailureLog.Configure(null);
        directory.Delete(recursive: true);
    }
    return Task.CompletedTask;
}

static Task TestCapacityEviction()
{
    var now = 0L;
    var queries = 0;
    var cache = new CommandlineKeywordQueryCache(
        _ => { queries++; return true; },
        TimeSpan.FromSeconds(1),
        capacity: 2,
        clock: () => now);

    cache.Lookup("a");
    now = 100;
    cache.Lookup("b");
    Equal(2, queries, "two distinct entries are cached");

    now = 200;
    cache.Lookup("c");
    Equal(3, queries, "a third entry evicts the oldest completed entry");

    now = 300;
    cache.Lookup("b");
    cache.Lookup("c");
    Equal(3, queries, "the two newest entries remain cached");

    cache.Lookup("a");
    Equal(4, queries, "the evicted entry must be queried again");
    return Task.CompletedTask;
}

static Task TestLocalAutostartQueryFallback()
{
    const string name = "YomoriAgent_DiagnosticCleanInstall_test";
    const string brokenChinese = "┤φ╬≤: ╧╡═│╒╥▓╗╡╜╓╕╢¿╡─╬─╝■íú";
    var reply = (false, 1, brokenChinese);
    var reads = 0;
    var owner = AgentAutoStartTask.OwnerTagForConfigPath(@"C:\\synthetic\\A\\config.json");
    var other = AgentAutoStartTask.OwnerTagForConfigPath(@"C:\\synthetic\\B\\config.json");
    var foreignXml = AgentAutoStartTask.BuildXml("synthetic", @"C:\\synthetic\\agent.exe", "", @"C:\\synthetic",
        "test", other);

    AgentTaskInspection.TaskXmlQueryResult Probe(string n)
    {
        Equal(name, n, "fallback must query the exact root task");
        reads++;
        return new(AgentTaskInspection.TaskXmlQueryStatus.NotFound);
    }

    Equal(AgentTaskInspection.TaskXmlQueryStatus.Error, AgentAutoStartTask.ClassifyTaskXmlQuery(false, 1, brokenChinese),
        "old OEM mismatch is ambiguous");
    Equal(AgentTaskInspection.TaskXmlQueryStatus.NotFound, AgentAutoStartTask.ResolveLocalTaskXmlQuery(name, reply, Probe).Status,
        "an explicit scheduler absence resolves the mixed-codepage clean-install case");
    Equal(1, reads, "read exact task once");
    var exists = AgentAutoStartTask.ResolveLocalTaskXmlQuery(name, reply,
        _ => new(AgentTaskInspection.TaskXmlQueryStatus.Found, foreignXml));
    Assert(exists.Status == AgentTaskInspection.TaskXmlQueryStatus.Found
        && AgentAutoStartTask.HasConflictingOwner(exists.Xml, owner, out _), "foreign owned task remains protected");

    foreach (var error in new[] { "0x80070005", "0x800706BA", "timeout" })
    {
        var state = AgentAutoStartTask.ResolveLocalTaskXmlQuery(name, reply,
            _ => new(AgentTaskInspection.TaskXmlQueryStatus.Error, Error: error));
        Assert(state.Status == AgentTaskInspection.TaskXmlQueryStatus.Error && state.Error.Contains(error),
            "no confirmed absence on denied, unavailable, or timeout");
    }

    foreach (var bad in new[] { "", "<", "<Task/>", "<Injected/>" })
    {
        Equal(AgentTaskInspection.TaskXmlQueryStatus.Error,
            AgentAutoStartTask.ResolveLocalTaskXmlQuery(name, reply,
                _ => new(AgentTaskInspection.TaskXmlQueryStatus.Found, bad)).Status,
            "a malformed fallback reply must never permit update");
    }

    Equal(AgentTaskInspection.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ResolveLocalTaskXmlQuery(@"\\Other\\YomoriAgent_X", reply, Probe).Status,
        "no nested or non-root fallback");
    Equal(AgentTaskInspection.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ResolveLocalTaskXmlQuery(name, (false, -1, "timed out"), Probe).Status,
        "no fallback after a process timeout");
    Equal(AgentTaskInspection.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ResolveLocalTaskXmlQuery(name, (false, 1, "ERROR: Access is denied."), Probe).Status,
        "known permission denial must not enter the fallback");
    Equal(1, reads, "all invalid examples did zero extra scheduler reads");
    return Task.CompletedTask;
}

static Task TestAutoStartTaskParsingAndScoping()
{
    var csv = string.Join("\r\n", new[]
    {
        "\"\\YomoriAgent_Gamer_20a1dbbf\",\"N/A\",\"Ready\"",
        "\"\\YomoriAgent_Gamer_87a9a100\",\"N/A\",\"Ready\"",
        "\"\\YomoriAgent_Gamer\",\"N/A\",\"Ready\"",
        "\"\\YomoriAgent_Gamer2_1acafc0f\",\"N/A\",\"Ready\"",
        "\"\\Microsoft\\Windows\\YomoriAgent_Fake\",\"N/A\",\"Ready\"",
        "\"\\OtherTask\",\"N/A\",\"Ready\"",
        "\"\\yomoriagent_gamer_20a1dbbf\",\"N/A\",\"Ready\"",
    });

    var parsed = AgentAutoStartTask.ParseRootTaskNames(csv);
    Equal(4, parsed.Length, "parses root YomoriAgent_ tasks with leading backslash, ignores subfolders and deduplicates");
    Assert(parsed.Contains("YomoriAgent_Gamer_20a1dbbf"), "strips leading backslash from channel task");
    Assert(parsed.Contains("YomoriAgent_Gamer"), "keeps legacy unsuffixed root task");
    Assert(!parsed.Any(n => n.Contains("Fake", StringComparison.OrdinalIgnoreCase)), "excludes subfolder tasks");

    var ownerA = AgentAutoStartTask.OwnerTagForConfigPath(@"C:\Program Files\Yomori\config.json");
    var ownerB = AgentAutoStartTask.OwnerTagForConfigPath(@"D:\YomoriTest\config.json");
    Assert(ownerA.Length == 12 && ownerB.Length == 12 && ownerA != ownerB, "distinct config paths produce distinct owner tags");

    var xmlA = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", "87a9a100", ownerA);
    var xmlB = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23202", @"C:\ProgramData\Yomori\agent", "bbbb2222", ownerB);
    var xmlAlt = AgentAutoStartTask.BuildXml(
        "Gamer_Alt", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23203", @"C:\ProgramData\Yomori\agent", "cccc3333", ownerB);
    var xmlLegacy = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", "20a1dbbf");

    Assert(AgentAutoStartTask.IsOwnedByConfig(xmlA, ownerA), "config A owns its own Gamer task");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(xmlB, ownerA), "config A must not prune config B task sharing the same Gamer account");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(xmlAlt, ownerA), "config A must not prune Gamer_Alt task from another config");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(xmlLegacy, ownerA), "legacy task without owner tag must be preserved");
    Assert(AgentAutoStartTask.TryReadOwnerTag(xmlLegacy) is null, "legacy XML has no owner tag");

    var logon = AgentTaskInspection.ReadLogonTask(xmlA, 23201, "127.0.0.1");
    Assert(logon.Enabled && logon.Command == @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe", "owner-tagged XML remains readable by ReadLogonTask");
    Equal(AgentTaskInspection.LogonTaskProblem.EndpointMismatch,
        AgentTaskInspection.ReadLogonTask(xmlA, 23299, "127.0.0.1").Problem,
        "a wrong port is different from a missing or disabled scheduled task");
    var taskDocument = System.Xml.Linq.XDocument.Parse(xmlA);
    var taskNamespace = taskDocument.Root!.Name.Namespace;
    var logonTrigger = taskDocument.Root.Element(taskNamespace + "Triggers")!.Element(taskNamespace + "LogonTrigger")!;
    logonTrigger.SetElementValue(taskNamespace + "Enabled", "false");
    var disabledTrigger = AgentTaskInspection.ReadLogonTask(taskDocument.ToString(), 23201, "127.0.0.1");
    Equal(AgentTaskInspection.LogonTaskProblem.LogonTriggerDisabled, disabledTrigger.Problem, "disabled logon trigger reports its own reason");
    Equal(logon.Command, disabledTrigger.Command, "payload identity still remains available for the independent deployment check");
    logonTrigger.Remove();
    Equal(AgentTaskInspection.LogonTaskProblem.LogonTriggerMissing,
        AgentTaskInspection.ReadLogonTask(taskDocument.ToString(), 23201, "127.0.0.1").Problem, "missing logon trigger reports its own reason");
    taskDocument.Root.Element(taskNamespace + "Settings")!.SetElementValue(taskNamespace + "Enabled", "false");
    Equal(AgentTaskInspection.LogonTaskProblem.TaskDisabled,
        AgentTaskInspection.ReadLogonTask(taskDocument.ToString(), 23201, "127.0.0.1").Problem, "disabled scheduled task reports its own reason");
    var malformed = AgentTaskInspection.ReadLogonTask("<Task>", 23201, "127.0.0.1");
    Assert(malformed.Problem == AgentTaskInspection.LogonTaskProblem.InvalidXml && malformed.Error is System.Xml.XmlException,
        "damaged task XML retains the original parser exception for diagnostics");

    // 同名异主保护：两份配置共用 Gamer + default 通道时拒绝覆盖，升级前无标记任务允许原位更新。
    var defaultOwnedByA = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", "default", ownerA);
    Assert(!AgentAutoStartTask.HasConflictingOwner(defaultOwnedByA, ownerA, out _), "same owner can update its own task");
    Assert(AgentAutoStartTask.HasConflictingOwner(defaultOwnedByA, ownerB, out var conflictOwner) && conflictOwner == ownerA,
        "different config must detect conflicting owner on same-named default task");
    Assert(!AgentAutoStartTask.HasConflictingOwner(xmlLegacy, ownerB, out _), "untagged legacy task allows in-place upgrade");

    // 无后缀旧任务迁移保护：仅当明确归属当前配置时允许迁移删除。
    var unsuffixedOwnedByA = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", null, ownerA);
    var unsuffixedLegacy = AgentAutoStartTask.BuildXml(
        "Gamer", @"C:\ProgramData\Yomori\agent\Yomori.Agent.exe",
        "--agent --connect:127.0.0.1:23201", @"C:\ProgramData\Yomori\agent", null);
    Assert(AgentAutoStartTask.IsOwnedByConfig(unsuffixedOwnedByA, ownerA), "owned unsuffixed task can be migrated by its owner");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(unsuffixedOwnedByA, ownerB), "other config must not migrate owner A unsuffixed task");
    Assert(!AgentAutoStartTask.IsOwnedByConfig(unsuffixedLegacy, ownerA), "untagged unsuffixed legacy task must not be silently deleted");

    // XML 查询三态分类：确认不存在才允许新建；超时/拒绝访问/空输出一律判 Error 阻止盲目覆盖。
    Equal(AgentTaskInspection.TaskXmlQueryStatus.Found,
        AgentAutoStartTask.ClassifyTaskXmlQuery(true, 0, defaultOwnedByA), "non-empty exit-0 query is Found");
    Equal(AgentTaskInspection.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ClassifyTaskXmlQuery(true, 0, "   "), "empty exit-0 query must fail closed as Error");
    Equal(AgentTaskInspection.TaskXmlQueryStatus.NotFound,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, 1, "ERROR: The system cannot find the file specified."), "EN file-not-found is NotFound");
    Equal(AgentTaskInspection.TaskXmlQueryStatus.NotFound,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, 1, "错误: 系统找不到指定的文件。"), "ZH-CN file-not-found is NotFound");
    Equal(AgentTaskInspection.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, -1, "schtasks 超时（>15000ms）"), "timeout must fail closed as Error");
    Equal(AgentTaskInspection.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, 1, "ERROR: Access is denied."), "access denied must fail closed as Error");
    Equal(AgentTaskInspection.TaskXmlQueryStatus.Error,
        AgentAutoStartTask.ClassifyTaskXmlQuery(false, 1, ""), "empty error text must fail closed as Error");

    // 按需拉起计划任务缺失判定：兼容中/繁/英与 HRESULT，拒绝访问等权限错误不得误判为缺失。
    Assert(AgentAutoStartTask.IsMissingTaskError("错误: 系统找不到指定的文件。"), "ZH-CN missing task error recognized");
    Assert(AgentAutoStartTask.IsMissingTaskError("ERROR: The system cannot find the file specified."), "EN missing task error recognized");
    Assert(AgentAutoStartTask.IsMissingTaskError("0x80070002"), "HRESULT 0x80070002 missing task error recognized");
    Assert(!AgentAutoStartTask.IsMissingTaskError("ERROR: Access is denied."), "access denied must not be classified as missing task");
    return Task.CompletedTask;
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static void Equal<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"{message}; expected '{expected}', actual '{actual}'");
    }
}

sealed class TokenProbeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        send(request, cancellationToken);
}
