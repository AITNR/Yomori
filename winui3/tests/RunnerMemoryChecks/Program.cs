using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text;
using Yomori.Domain.Runs;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Configuration;
using Yomori.UseCases.Editing;

if (args.Length is 2 or 3 && args[0] == "--adaptations")
{
    ScriptAdaptationChecks.ValidatePayload(args[1], args.Length == 3 ? args[2] : null);
    return 0;
}

if (args is ["--calendar-v2"])
{
    LegacyQueueRetirementChecks.Run();
    await YomoriMcpServer.CheckOrchestrationAsync();
    await YomoriMcpServer.CheckCalendarTaskRpcAsync();
    OrchestrationBackupChecks.Run();
    Console.WriteLine("PASS calendar V2 MCP task isolation and backup/restore");
    return 0;
}

if (args is ["--task-log-gpu-parity", var assetDirectory, var backend])
{
    TaskLogModelChecks.RunGpuParity(assetDirectory, backend);
    return 0;
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("Skydive: legacy config, independent window preferences and model selection", SkydiveConfigChecks.Run),
    ("Skydive: HTTP loopback, local consent, caller and listener lifetime", YomoriMcpServer.CheckSkyAgentAsync),
    ("Missing scripts are skipped, not completed", () =>
    {
        var ev = new RdpTaskEvent { Kind = RdpEventKinds.TaskDone, TaskName = "fixture", IsAbnormal = true,
            Message = "脚本不存在，已跳过（00:00）" };
        if (ev.Result != ("skipped", "script_not_found", "脚本不存在，已跳过") || ev.Headline != "已跳过：fixture（脚本不存在）")
            throw new InvalidOperationException(ev.Headline);
        ev.Message = "无法访问脚本，已跳过";
        if (ev.Result.Code != "script_inaccessible") throw new InvalidOperationException("access denied != missing");
        ev.Message = "脚本不存在，已跳过：private path";
        if (ev.Result.Code != "task_abnormal" || ev.Result.Reason!.Contains("private")) throw new InvalidOperationException("raw event leak");
        ev.IsAbnormal = false;
        ev.Message = "正常结束";
        if (ev.Result.Stage != "ended" || ev.Headline != "已完成：fixture") throw new InvalidOperationException("next task");
        return Task.CompletedTask;
    }),
    ("RunAsync concurrent callers share one task", TestRunAsyncIsIdempotent),
    ("Agent frame reads honor cancellation and preserve buffered frames", TestAgentFrameReadCancellation),
    ("Unconfirmed stall keeps the channel open without contaminating the next command", () =>
    {
        var session=new RdpChannelSession(new RdpChannel(),new PollFailureGateway());
        var now=DateTimeOffset.UtcNow;
        const string id="123450000001";
        session.Begin(id,3,now);
        var ev=new RdpTaskEvent{Seq=1,Kind=RdpEventKinds.TaskDone,Index=2,Total=3,IsAbnormal=true,
            TaskName="same-name",ElapsedSeconds=61,Message="任务失败：画面卡死，未确认脚本退出（01:01）"};
        var st=new RdpStatus{CommandId=id,Phase="error",Progress=2,Total=3,UpdatedAt=now.ToString("O"),Events=[ev]};
        session.Tick(st,now,30);session.Tick(st,now,30);
        Assert(ev.Result.Code=="preview_stall_cleanup_unconfirmed" && session.PreserveStallSession && session.StallReasons.Count==1,
            "A failed cleanup preserves the real session and records a single failure at index 2.");
        ev.Kind=RdpEventKinds.Log;
        Assert(ev.Result.Code!="preview_stall_cleanup_unconfirmed","Do not classify free log lines.");
        session.Begin("123450000002",1,now);
        Assert(!session.PreserveStallSession && session.StallReasons.Count==0,"A new command starts clean.");
        return Task.CompletedTask;
    }),
    ("Channel status survives a failed live-log drain and cleanup", TestChannelPollFailure),
    ("Run batch records failed startup and finishes once despite broken UI observers", TestRunBatchCompletion),
    ("Dispatch rules and edit results come from one independent core assembly", TestCoreAssemblyBoundary),
    ("Dispatch attempt facts preserve delivery evidence and terminal idempotence", TestDispatchAttemptFactMatrix),
    ("Channel completion flags and stop precedence match the original polling rules", TestDispatchCompletion),
    ("Dispatch observations stay isolated from live batch settlement", () =>
    {
        DispatchObservationChecks.Run();
        return Task.CompletedTask;
    }),
    ("Run coordinator preserves host ownership, action counts, outcomes and bounded retention", () =>
    {
        RunCoordinatorChecks.Run();
        return Task.CompletedTask;
    }),
    ("Legacy concurrent-group tasks finish sequentially", TestLegacyConcurrentGroupSequential),
    ("TaskCompleted event exceptions do not hang and release workers", TestTaskCompletedExceptionReleasesSlots),
    ("Delayed Enter is cancellable without a dedicated sleeper", TestDelayedEnterCancellation),
    ("Task slot cap and stop-time slot return", TestTaskSlotCapAndStopReturn),
    ("Subtask starts during a long parent wait and joins before completion", () => TestSubtaskTiming(4, true)),
    ("Subtask runs after a zero-length parent wait and joins before completion", () => TestSubtaskTiming(0, false)),
    ("Stop cancels a delayed subtask before parent completion", TestSubtaskCancellation),
    ("Subtask exit evidence and first cleanup failure determine the local outcome", ScriptCleanupChecks.Run),
    ("Subtask startup errors and exit codes retain their run and process identifiers", TestSubtaskFailureLogs),
    ("Workspace tile bounds, bottom-right ordering and source aspect ratio", TestWorkspaceTiles),
    ("Concurrent PowerShell stderr is bounded, correlated and redacted", TestGuiReplayErrorCapture),
    ("Screenshot import locates circles without treating solid red as marks", TestRedMarks),
    ("Detect-marks only snaps existing clicks and never drops them", TestSnapMarks),
    ("Installer MCP consent is create-only", TestInstallMcp),
    ("Fresh config uses the installed preset without channel data", TestDefaultConfig),
    ("Existing configs are not replaced by the installed preset", TestExistingConfig),
    ("Telemetry defaults on for initialized upgrades without a prior choice", TestTelemetryUploadChoice),
    ("Config recovery preserves failed writes and original invalid data", TestConfigWriteRecovery),
    ("RDP transaction catalog reports damaged records and preserves a locked manifest", TestRdpLedgerRecovery),
    ("External log cleanup reports partial results and retries orphaned analysis", TestExternalLogCleanupFailures),
    ("Windows always start fully inside the display work area", TestWindowPlacement),
    ("Multi-view drag targets and visible slot swaps", SurfaceSwapChecks.Run),
    ("Multi-view responsive toolbar placements and widths", SurfaceToolbarLayoutChecks.Run),
    ("First-run failures retain key RDP evidence and the actual failed step", TestWizardFailureReport),
    ("RDP probes distinguish missing files from unreadable data and TCP query failure", TestRdpProbeReadFailures),
    ("TaskConfig.Clone detaches listeners and deep copies subtasks", () => { TestTaskConfigClone(); return Task.CompletedTask; }),
    ("Unconfigured catalog tasks survive reload and do not start a channel", () => { TestCatalogTaskPlanning(); return Task.CompletedTask; }),
    ("Script preparation failure cannot start a process", TestScriptPreparationBoundary),
    ("Legacy MAS tasks fail once locally and the queue continues", TestLegacyMasRunnerCompatibility),
    ("Client modes preserve legacy routing and recognize direct_gpu", () => { TestClientModes(); return Task.CompletedTask; }),
    ("Script MCP catalog, direct transfer, import, save and undo", YomoriMcpServer.CheckAsync),
    ("MCP browse scope, summaries and stale cursors", McpBrowseChecks.Run),
    ("MCP settings and full-access config editing", McpConfigurationChecks.Run),
    ("MCP channel agent direct check and deploy", YomoriMcpServer.CheckChannelAgentAsync),
    ("MCP real config handlers save directly and roll back failures", YomoriMcpServer.CheckConfigurationAsync),
    ("MCP calendar library stays separate from legacy tasks and hides secrets", YomoriMcpServer.CheckOrchestrationAsync),
    ("Calendar V2 backup restore preserves mode, claims and ciphertext", () =>
    {
        OrchestrationBackupChecks.Run();
        return Task.CompletedTask;
    }),
    ("Catalog projects resolve installed versions from supported release layouts", ScriptVersionChecks.Run),
    ("Catalog binds configured entry files of all supported formats", TestCatalogEntryFormats),
    ("Single script installers are distinguished from portable packages", TestSingleScriptInstaller),
    ("Update cleanup preserves unreadable markers and retries in-use packages", TestUpdatePackageCleanup),
    ("Startup cleanup retries only the original installer and preserves later registrations", TestUpdateCleanupRetry),
    ("Batch launch preserves spaced arguments and identifies its detached worker", TestBatchLaunchRelay),
    ("Process waits distinguish unavailable handles from a real exit code", TestProcessWaitEvidence),
    ("Script adaptation signing, schema, snapshot and display-only rules", ScriptAdaptationChecks.Run),
    ("Task editing and config save coordination preserves apply, rollback and rejection order", () =>
    {
        TaskEditingChecks.Run();
        return Task.CompletedTask;
    }),
    ("Moving tasks preserves ordering and undo across channels", () =>
    {
        TaskMoveChecks.Run();
        return Task.CompletedTask;
    }),
    ("Channel removal preserves cancelled queues and rejects stale decisions", () => { ChannelRemovalChecks.Run(); return Task.CompletedTask; }),
    ("MCP start resolves detached selections and admits only idle single-channel appends", () => { McpTaskStartChecks.Run(); return Task.CompletedTask; }),
    ("One run owner registers before publication and retires only accepted sessions", RunSessionOwnerChecks.Run),
    ("Run feedback isolates archive and bounded display", RunLogFeedbackChecks.Run),
    ("Calendar import commits once and settings expose credential presence only", PageCommandChecks.Run),
    ("Script workspace retains failed downloads and rejects stale cleanup", WorkspaceChecks.Run),
    ("Surface leases isolate remounts, frame evidence and retired GPU cleanup", SurfaceMountChecks.Run),
    ("OneDragon binds and updates the installed launcher family and runs source checkouts", OneDragonInstallationChecks.Run),
    ("GPU log panel preserves order, archive and explicit early end", TestTaskLogPanel),
    ("Projection and failed asynchronous analysis preserve archives and diagnostic evidence", TestLogProjectionFailures),
    ("MaaFW repairs, field fallback and adapter exceptions retain correlated diagnostics", TestMaafwProjectionDiagnostics),
    ("GPU model archives, published input parity and display boundaries", TaskLogModelChecks.Run),
    ("GPU log model shutdown preserves startup ordering without loading an unused session", TestTaskLogModelShutdown),
    ("Log label resources report partial failures and preserve readable labels", TestLogLabelResourceFailures),
    ("Unreadable runtime history is preserved and the session can be saved after repair", TestStatsHistoryRecovery),
    ("MaaFramework screenshot excerpts preserve readable task context", TestTaskLogScreenshotContext),
    ("Script-exit cleanup takes precedence over preset monitor keywords", TestScriptExitCleanupMonitor),
    ("OK presets monitor the task's own script window", TestOkWindowMonitor),
    ("Failed monitor observation resets the continuous absence window", TestMonitorObservationFailure),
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

static Task TestRdpProbeReadFailures()
{
    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    using var fixture = new RunnerFixture();
    const string id = "7a55e86b292d";
    const string raw = "synthetic-private-probe-input";
    var iniPath = Path.Combine(fixture.Path, "rdpwrap.ini");
    var errors = new List<string>();
    FailureLog.Configure(fixture.Path, fixture.Path);
    try
    {
        var versions = new[] { "10.0.26100.9549" };
        var missing = RdpReadOnlyDetector.ReadAndAnalyzeIni(iniPath, versions, errors, id);
        Assert(missing.Detail.StartsWith("未找到", StringComparison.Ordinal) && errors.Count == 0,
            "absent optional INI should be distinguishable from failed I/O");
        File.WriteAllText(iniPath, raw);
        using (File.Open(iniPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var locked = RdpReadOnlyDetector.ReadAndAnalyzeIni(iniPath, versions, errors, id);
            Assert(locked.Detail.Contains("读取失败", StringComparison.Ordinal) && errors.Count == 1,
                "locked INI should retain the read failure");
        }
        File.WriteAllText(iniPath, "  ");
        Assert(RdpReadOnlyDetector.ReadAndAnalyzeIni(iniPath, versions, errors, id).Detail.Contains("内容为空", StringComparison.Ordinal),
            "empty INI should be reported independently");

        var absentDll = RdpReadOnlyDetector.ReadTermsrvVersion(Path.Combine(fixture.Path, "missing-termsrv.dll"), errors, id);
        Assert(absentDll.Primary.Length == 0 && absentDll.Candidates.Count == 0,
            "an unreadable version produces an empty, safe result");
        var knownMissing = RdpSystemIntegrity.Evaluate(new RdpSystemSignals { TermServiceKeyExists = true, ServiceEntryExists = true });
        var unreadable = RdpSystemIntegrity.Evaluate(new RdpSystemSignals
        {
            TermServiceKeyExists = true, ServiceEntryExists = true, ReadErrors = new[] { "DLL read failed" },
        });
        Assert(knownMissing.IsStripped && unreadable.HasUnreadableSignal && !unreadable.IsStripped &&
            unreadable.Reasons.SequenceEqual(new[] { "DLL read failed" }), "uncertain component access cannot prove system stripping");
        var diagnostic = RdpUnlockDiagnostics.FormatDetail(new RdpUnlockSnapshot { DiagnosticId = id, Tcp3389QuerySucceeded = false });
        Assert(diagnostic.Contains("TCP 3389：查询失败", StringComparison.Ordinal) && diagnostic.Contains(id, StringComparison.Ordinal),
            "diagnostic detail must not report a failed TCP observation as absence");

        var journal = string.Join('\n', Directory.EnumerateFiles(Path.Combine(fixture.Path, "failures"), "*.log").SelectMany(File.ReadAllLines));
        foreach (var operation in new[] { "read-ini", "ini-empty", "read-termsrv-version" })
            Assert(journal.Split('\n').Any(line => line.Contains($"rdp-probe.{operation} ", StringComparison.Ordinal) &&
                line.Contains($" {id} ", StringComparison.Ordinal)), $"Missing correlated evidence for {operation}.");
        Assert(!journal.Contains(raw, StringComparison.Ordinal) && !journal.Contains(fixture.Path, StringComparison.OrdinalIgnoreCase),
            "structured diagnostics omit paths and INI contents");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static Task TestRdpLedgerRecovery()
{
    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    using var fixture = new RunnerFixture();
    var root = Path.Combine(fixture.Path, "transactions");
    const string goodId = "20261214-030000-818bd7fd";
    const string badId = "20261214-040000-2ce61f0a";
    const string syntheticValue = "synthetic-transaction-registry-content";
    var manifest = new RdpTransactionManifest
    {
        Id = goodId,
        Kind = RdpTransactionKind.Unlock,
        Status = RdpTransactionStatus.Running,
        StartedAt = DateTimeOffset.UtcNow,
        Registry = new List<RdpRegistryDelta> { new() { Note = syntheticValue } },
    };
    FailureLog.Configure(fixture.Path);
    try
    {
        var missing = RdpTransactionStore.ReadCatalog(root);
        Assert(missing.Items.Count == 0 && missing.Failed == 0, "An absent optional ledger root should read as empty.");
        RdpTransactionStore.SaveManifest(root, manifest);
        var badDir = Directory.CreateDirectory(Path.Combine(root, badId)).FullName;
        File.WriteAllText(Path.Combine(badDir, "manifest.json"), "{" + syntheticValue);
        var partial = RdpTransactionStore.ReadCatalog(root);
        Assert(partial.Failed == 1 && partial.FirstBaseline?.Id == goodId && partial.Items.Count == 1,
            "The available baseline should survive a damaged neighboring transaction.");

        var goodDir = Path.Combine(root, goodId);
        var path = Path.Combine(goodDir, "manifest.json");
        var previous = File.ReadAllText(path);
        manifest.ToolProcesses.Add(new RdpToolProcessRecord { Pid = 1234, StartTimeUtcTicks = 200 });
        manifest.Status = RdpTransactionStatus.Completed;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var rejected = false;
            try { RdpTransactionStore.SaveManifest(root, manifest); }
            catch (IOException) { rejected = true; }
            Assert(rejected && File.ReadAllText(path) == previous && !Directory.EnumerateFiles(goodDir, "*.tmp").Any(),
                "Failed publication must preserve the old manifest and clean its temporary file.");
        }
        RdpTransactionStore.SaveManifest(root, manifest);
        Assert(RdpTransactionStore.ReadCatalog(root).Items.Single().Status == RdpTransactionStatus.Completed,
            "Retry after unlock must publish the completed manifest.");
        var restored = System.Text.Json.JsonSerializer.Deserialize<RdpTransactionManifest>(File.ReadAllText(path));
        Assert(restored?.ToolProcesses.Single() is { Pid: 1234, StartTimeUtcTicks: 200, Role: RdpToolProcessRecord.RoleBlocking },
            "the saved ledger preserves the PID, start time and blocking role used after restart");

        var journal = string.Join('\n', Directory.EnumerateFiles(Path.Combine(fixture.Path, "failures"), "*.log").SelectMany(File.ReadLines));
        Assert(journal.Contains("rdp-transaction.read-manifest", StringComparison.Ordinal) && journal.Contains("2ce61f0a", StringComparison.Ordinal),
            "Damaged manifest must identify its transaction.");
        Assert(journal.Contains("rdp-transaction.publish-manifest", StringComparison.Ordinal) && journal.Contains("818bd7fd", StringComparison.Ordinal),
            "Publication failures must retain the transaction number.");
        Assert(journal.Contains(partial.Correlation, StringComparison.Ordinal) && !journal.Contains(syntheticValue, StringComparison.Ordinal),
            "The partial scan must be traceable without exposing registry content.");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static Task TestExternalLogCleanupFailures()
{
    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    using var fixture = new RunnerFixture();
    var root = Directory.CreateDirectory(Path.Combine(fixture.Path, "archives")).FullName;
    const string tag = "synthetic-private-channel";
    var channel = Directory.CreateDirectory(Path.Combine(root, tag)).FullName;
    var kept = WriteArchive("2026-01-03", 3);
    var locked = WriteArchive("2026-01-02", 2);
    var removable = WriteArchive("2026-01-01", 1);
    var lockedSidecar = removable + ".analysis.json";
    var indexed = removable + ".errors-638000000000000000.ndjson";
    var unrelated = Path.Combine(channel, "unrelated.log.analysis.json");
    File.WriteAllText(lockedSidecar, "{}");
    File.WriteAllText(indexed, "{}");
    File.WriteAllText(unrelated, "{}");
    var wrongType = Path.Combine(fixture.Path, "invalid-archive-root");
    File.WriteAllText(wrongType, "not a directory");
    var readable = new ExternalLogRoot { Path = root };
    var invalid = new ExternalLogRoot { Path = wrongType, IsAgent = true, DiagnosticName = "agent" };
    const string attempt = "3d7939a59168";
    FailureLog.Configure(fixture.Path);
    try
    {
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (File.Open(lockedSidecar, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var partial = ExternalLogStore.CleanArchives(new[] { readable, invalid }, 1, null, attempt);
            Assert(partial.HasFailures && partial.Deleted == 1 && partial.FreedBytes == 6 && partial.ScanFailures == 1 &&
                   partial.ArchiveFailures == 1 && partial.SidecarFailures == 1, "Cleanup did not preserve the three distinct failure counts.");
            Assert(File.Exists(kept) && File.Exists(locked) && !File.Exists(removable) && File.Exists(lockedSidecar) &&
                   !File.Exists(indexed) && File.Exists(unrelated), "Cleanup removed or retained the wrong files.");
            Assert(partial.Summary().Contains(attempt, StringComparison.Ordinal), "The partial result lost its diagnostic number.");
        }

        var retry = ExternalLogStore.CleanArchives(new[] { readable }, 1, null, "f0f5a552e771");
        Assert(!retry.HasFailures && retry.Deleted == 1 && retry.FreedBytes == 6 && File.Exists(kept) &&
               !File.Exists(locked) && !File.Exists(lockedSidecar) && File.Exists(unrelated),
            "Retry must clean the formerly locked old archive and known orphan without removing the latest or an unrelated file.");

        var journal = string.Join('\n', Directory.EnumerateFiles(Path.Combine(fixture.Path, "failures"), "*.log").SelectMany(File.ReadLines));
        foreach (var stage in new[] { "external-log-store.agent-root-not-directory", "external-log-store.local-delete-archive",
                     "task-log-findings.delete-sidecar", "external-log-store.cleanup-incomplete" })
            Assert(journal.Split('\n').Any(row => row.Contains($"[failure-v1] {stage} ", StringComparison.Ordinal) &&
                row.Contains($" {attempt} ", StringComparison.Ordinal)), $"Missing correlated event {stage}.");
        Assert(!journal.Contains(tag, StringComparison.Ordinal), "Structured diagnostics leaked a channel name or path.");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;

    string WriteArchive(string day, int order)
    {
        var path = Path.Combine(channel, $"{tag}-{day}.log");
        File.WriteAllText(path, "line");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, order, 0, 0, 0, DateTimeKind.Utc));
        return path;
    }
}

static Task TestWorkspaceTiles()
{
    foreach (var (w, h) in new[] { (1120d, 720d), (800d, 1280d), (3440d, 1440d), (673.5, 423.25), (64d, 32d) })
    {
        var bottom = h;
        for (int i = 0; i < Yomori.WorkspaceLayout.Limit; i++)
        {
            var tile = Yomori.WorkspaceLayout.Place(w, h, i);
            if (i == 0) Assert(tile == new Yomori.WorkspaceLayout(0, 0, w, h), "primary covers the canvas");
            else
            {
                Assert(tile.Left > w / 2 && tile.Top >= 0 && tile.Left + tile.Width <= w && tile.Top + tile.Height < bottom,
                    "thumbnails must be inside the right edge and stack bottom-up without overlap");
                bottom = tile.Top;
            }
            foreach (var ratio in new[] { 16d / 9, 4d / 3, 9d / 16, 32d / 9 })
            {
                var frame = Yomori.WorkspaceLayout.Fit(tile.Width, tile.Height, ratio);
                Assert(frame.Left >= -0.001 && frame.Top >= -0.001 && Math.Abs(frame.Width / frame.Height - ratio) < 0.0001,
                    "the texture must fit without stretching or cropping");
            }
        }
    }
    return Task.CompletedTask;
}

static async Task TestGuiReplayErrorCapture()
{
    using var fixture = new RunnerFixture();
    var emergency = Directory.CreateDirectory(Path.Combine(fixture.Path, "gui-emergency")).FullName;
    File.WriteAllText(Path.Combine(fixture.Path, "failures"), "occupies primary log directory");
    FailureLog.Configure(fixture.Path, emergency);
    const string parserId = "3e0a0c043f96";
    const string permissionId = "719e25f6c588";
    const string marker = "synthetic-private-replay-text";
    // Both Windows PowerShell cold starts compete with the native build in Actions.
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    try
    {
        var parser = ObserveAsync(parserId, "if (1 + ) { } # " + marker);
        var permission = ObserveAsync(permissionId,
            $"[Console]::Error.WriteLine('[Yomori-GuiReplay] entered {permissionId}'); [Console]::Error.WriteLine(('X' * 70000)); " +
            $"Write-Error '{marker}' -Category PermissionDenied -ErrorAction Stop");
        await Task.WhenAll(parser, permission);
        var rows = Directory.EnumerateFiles(emergency, "failures-*.log").SelectMany(File.ReadLines).ToArray();
        bool Has(string stage, string id) => rows.Any(row => row.Contains($"[failure-v1] {stage} ", StringComparison.Ordinal) &&
            row.Contains($" {id} ", StringComparison.Ordinal));
        Assert(Has("gui-replay.stderr-parser", parserId) && Has("gui-replay.stderr-expected-expression", parserId),
            "Startup parser errors must retain a fixed category and known parser identifier.");
        Assert(Has("gui-replay.stderr-permission", permissionId) && !Has("gui-replay.stderr-permission", parserId),
            "Concurrent runs must keep their own PowerShell error categories even after a large line.");
        Assert(Has("gui-replay.script-entered", permissionId) && !Has("gui-replay.script-entered", parserId),
            "The entry marker must belong to the run that actually reached the script.");
        Assert(Has("gui-replay.stderr-bytes", parserId) && Has("gui-replay.stderr-bytes", permissionId),
            "Both error streams must be drained and counted.");
        Assert(rows.All(row => !row.Contains(marker, StringComparison.Ordinal) && !row.Contains(new string('X', 128), StringComparison.Ordinal)),
            "Raw error output must never enter the diagnostic journal.");
    }
    finally { FailureLog.Configure(null); }

    async Task ObserveAsync(string id, string source)
    {
        var script = Path.Combine(fixture.Path, id + ".ps1");
        File.WriteAllText(script, source, Encoding.UTF8);
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-OutputFormat", "Text", "-File", script })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start test PowerShell.");
        var errors = new GuiReplayErrorCapture(process, id);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            Assert(process.ExitCode != 0, "Each test command must produce a failure exit code.");
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            finally { await errors.FinishAsync(); }
        }
    }
}

static async Task TestAgentFrameReadCancellation()
{
    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var accept = listener.AcceptTcpClientAsync(budget.Token);
    using var sender = new TcpClient();
    await sender.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, budget.Token);
    using var receiver = await accept;
    var reader = new AgentFrameReader(receiver.GetStream());
    using var staleHandshake = new CancellationTokenSource();
    var pending = reader.ReadFrameAsync(staleHandshake.Token).AsTask();
    Assert(!pending.IsCompleted, "A socket with no data should be waiting for a frame.");
    staleHandshake.Cancel();
    try
    {
        await pending.WaitAsync(budget.Token);
        throw new Exception("A cancelled read unexpectedly received a frame.");
    }
    catch (OperationCanceledException ex) when (ex.CancellationToken == staleHandshake.Token) { }

    const string id = "43578a748324";
    var frames = AgentProtocol.Serialize(new HelloOkFrame { ServerVersion = "3.0.0" }) + "\n" +
        AgentProtocol.Serialize(new AckFrame { Id = id, Ok = true }) + "\n";
    await sender.GetStream().WriteAsync(Encoding.UTF8.GetBytes(frames).AsMemory(), budget.Token);
    Assert(await reader.ReadFrameAsync(budget.Token) is HelloOkFrame { ServerVersion: "3.0.0" }, "The first frame should be received after cancellation.");
    Assert(await reader.ReadFrameAsync(budget.Token) is AckFrame { Ok: true } ack && ack.Id == id,
        "The same reader should deliver any buffered frame following the handshake.");
}

static Task TestChannelPollFailure()
{
    const string id = "43677984ef26";
    var issued = DateTimeOffset.UtcNow;
    var gateway = new PollFailureGateway();
    var session = new RdpChannelSession(new RdpChannel(), gateway);
    session.Begin(id, 1, issued);
    var failures = new List<string>();
    void Report(string stage, Exception error) => failures.Add(stage);

    Assert(session.ObserveStatusGap(null, issued.AddSeconds(29), 30) is null, "Startup grace avoids premature missing-status warnings.");
    var missing = session.ObserveStatusGap(null, issued.AddSeconds(30), 30);
    Assert(missing is { Operation: "dispatch.status-missing", ElapsedMs: 30000 }, "No first status is diagnosed after grace.");
    Assert(session.ObserveStatusGap(null, issued.AddSeconds(31), 30) is null, "A lasting outage is logged once.");
    Assert(session.ObserveStatusGap(new RdpStatus { CommandId = "old", UpdatedAt = issued.ToString("O") }, issued.AddSeconds(32), 30) is null,
        "An old command cannot recover the current observation.");

    var status = new RdpStatus { CommandId = id, Phase = "done", UpdatedAt = issued.AddSeconds(33).ToString("O") };
    gateway.StatusError = true;
    var unavailable = session.ReadPollSnapshot(id, 0, Report);
    Assert(unavailable.Status is null && unavailable.LogsRead && unavailable.Offset == 1 && unavailable.Logs.Count == 1,
        "A failed status read cannot suppress available live logs.");
    Assert(failures.SequenceEqual(new[] { "dispatch.read-status" }), "Status failure has its own stage.");

    gateway.StatusError = false;
    gateway.Status = status;
    failures.Clear();
    var final = session.ReadPollSnapshot(id, 0, Report);
    Assert(final.Status == status && final.LogsRead && final.Offset == 1 && final.Logs.Count == 1,
        "A failed terminal log drain retains the status and the last successfully fetched batch.");
    Assert(failures.SequenceEqual(new[] { "dispatch.read-live-logs" }), "Live drain failure has its own stage.");
    Assert(session.ObserveStatusGap(final.Status, issued.AddSeconds(33), 30) is { Recovered: true, ElapsedMs: 33000 },
        "The correct command's real status recovers the observation and reports the elapsed time.");

    var peer = new RdpChannelSession(new RdpChannel(), new PollFailureGateway());
    peer.Begin("a3858bc004ed", 1, issued);
    Assert(peer.ObserveStatusGap(new RdpStatus { CommandId = peer.CommandId!, UpdatedAt = "invalid" }, issued.AddSeconds(32), 30)
        is { Operation: "dispatch.status-invalid-timestamp", ElapsedMs: 32000 },
        "Another channel independently diagnoses its malformed timestamp.");

    session.MarkStopping(emergency: false, issued.AddSeconds(33));
    Assert(session.Tick(status, issued.AddSeconds(33), 30).CompletionSignaled, "Recovered status can settle the command.");
    using var fixture = new RunnerFixture();
    FailureLog.Configure(fixture.Path, fixture.Path);
    try
    {
        session.MarkCompletionReported();
        session.MarkCompletionReported();
        Assert(session.CompletionReported && !session.HasCommand && !session.StopRequested && gateway.ReleaseCalls == 1,
            "A failing cleanup cannot leave a command current or cause repeated cleanup.");
        var journal = Directory.GetFiles(Path.Combine(fixture.Path, "failures"), "*.log").SelectMany(path => File.ReadAllLines(path));
        Assert(journal.Count(row => row.Contains("dispatch.release-command-log-analysis", StringComparison.Ordinal) && row.Contains(id, StringComparison.Ordinal)) == 1,
            "Cleanup failure is recorded once with the original command ID.");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static Task TestCoreAssemblyBoundary()
{
    var core = typeof(DispatchAttempt).Assembly;
    Assert(core.GetName().Name == "Yomori.Core" && core != Assembly.GetExecutingAssembly(),
        "Dispatch rules must be consumed through the core project reference.");
    Assert(typeof(DispatchAttemptState).Assembly == core && typeof(DispatchCompletion).Assembly == core &&
        typeof(RunPlanSnapshot).Assembly == core && typeof(RunCommandRequest).Assembly == core &&
        typeof(RunFact).Assembly == core && typeof(RunOutcome).Assembly == core &&
        typeof(ConfigEditResult).Assembly == core &&
        typeof(TaskToggleApplyResult).Assembly == core && typeof(ConfigEditFailureStage).Assembly == core &&
        typeof(TaskToggleFailureReason).Assembly == core,
        "The runner must not compile its own copy of the dispatch state or edit results.");
    Assert(typeof(RunBatch).Assembly != core && typeof(RunCoordinator).Assembly != core &&
        typeof(RunCoordinatorObserver).Assembly != core && typeof(CalendarEntryRules).Assembly != core &&
        typeof(ConfigSaveCoordinator).Assembly != core && typeof(TaskEditHistory).Assembly != core,
        "Live sessions, mutable tasks and persistence belong to the host.");
    return Task.CompletedTask;
}

static Task TestRunBatchCompletion()
{
    const string commandId = "e2a0b3ef741c";
    const string sensitive = "fixture-private-channel-binding-error";
    using var fixture = new RunnerFixture();
    var gateway = new PollFailureGateway();
    var batch = new RunBatch();
    var channel = new RdpChannel { Id = "a0b1c2d3", User = "fixture" };
    var remote = new RdpChannelSession(channel, gateway);
    var failedStartup = new RdpChannelSession(new RdpChannel { Id = "a0b1c2d4" }, new PollFailureGateway());
    var local = new RdpChannelSession(null, new PollFailureGateway());
    var retired = new RdpChannelSession(channel, new PollFailureGateway());
    FailureLog.Configure(fixture.Path, fixture.Path);
    try
    {
        Assert(batch.Register(remote) && batch.Register(failedStartup) && batch.Register(local) && !batch.Register(remote),
            "Each registered session counts once.");
        Assert(remote.InstanceId.Length == 32 && retired.InstanceId.Length == 32 &&
            remote.InstanceId != retired.InstanceId,
            "Separate session objects have separate instance identities even for one channel.");
        var failed = new RunPartResult("启动失败组", true, true, "任务配置准备失败", ["任务配置准备失败"]);
        Assert(batch.TryComplete(failedStartup, failed) && !batch.TryComplete(failedStartup, failed),
            "A failure without a dispatched command still settles its own slot once.");
        Assert(!batch.TryComplete(retired, failed) && batch.PendingCount == 2 && !batch.TryFinalize(),
            "A previous session with the same channel ID cannot consume a live slot.");

        var queued = batch.DescribeAttempt(remote);
        Assert(queued.Delivery == DispatchDeliveryEvidence.Registered &&
            queued.Execution == DispatchExecutionResult.NotStarted && !queued.Settled,
            "A registered RunBatch session remains undelivered until a command is tracked.");

        remote.Events.CollectionChanged += (_, _) => throw new IOException(sensitive);
        remote.ExternalLogs.CollectionChanged += (_, _) => throw new IOException(sensitive);
        var now = DateTimeOffset.Now;
        remote.Begin(commandId, 1, now);
        Assert(remote.CommandId == commandId && remote.Events.Count == 0 && remote.ExternalLogs.Count == 0,
            "An observer exception while clearing the panel cannot break command tracking.");

        var tracked = batch.DescribeAttempt(remote);
        Assert(tracked.Identity.BatchId == batch.Id && tracked.Identity.ChannelId == remote.ChannelId &&
            tracked.Identity.SessionId == remote.InstanceId && tracked.Identity.CommandId == commandId &&
            tracked.Delivery == DispatchDeliveryEvidence.Unknown &&
            tracked.Execution == DispatchExecutionResult.NotStarted && !tracked.Settled,
            "Tracking a command without an ACK cannot prove delivery.");

        var observedProgress = batch.Observe(remote,
            new DispatchAttemptFact(DispatchFactKind.Progress, tracked.Identity, EventSequence: 1));
        Assert(!observedProgress.Ignored && observedProgress.State.Execution == DispatchExecutionResult.Running &&
            observedProgress.State.Delivery == DispatchDeliveryEvidence.Unknown &&
            batch.ObservedAttempt(remote)?.Execution == DispatchExecutionResult.Running,
            "RunBatch records a production progress observation without changing the session itself.");

        var progress = DispatchAttempt.Decide(tracked,
            new DispatchAttemptFact(DispatchFactKind.Progress, tracked.Identity, EventSequence: 1));
        Assert(!progress.Ignored && progress.State.HasExecutionEvidence &&
            progress.State.Execution == DispatchExecutionResult.Running &&
            progress.Actions.SequenceEqual([DispatchNextAction.AwaitCompletion]),
            "Progress creates execution evidence without requiring an ACK to be replayed.");
        Assert(!tracked.HasExecutionEvidence && tracked.Execution == DispatchExecutionResult.NotStarted &&
            !tracked.Settled && tracked == batch.DescribeAttempt(remote),
            "Observing progress leaves both the previous snapshot and the live session unchanged.");

        var stale = DispatchAttempt.Decide(progress.State,
            new DispatchAttemptFact(DispatchFactKind.Completed,
                tracked.Identity with { CommandId = "old-command" }, EventSequence: 2,
                Result: DispatchExecutionResult.Succeeded));
        Assert(stale.IgnoreReason == DispatchIgnoreReason.StaleCommand &&
            ReferenceEquals(stale.State, progress.State) && stale.Actions.Count == 0,
            "An old command callback is ignored without changing the current attempt.");

        var replaced = DispatchAttempt.Decide(progress.State,
            new DispatchAttemptFact(DispatchFactKind.Completed,
                tracked.Identity with { SessionId = retired.InstanceId }, EventSequence: 2,
                Result: DispatchExecutionResult.Succeeded));
        Assert(replaced.IgnoreReason == DispatchIgnoreReason.ReplacedSession &&
            ReferenceEquals(replaced.State, progress.State) && replaced.Actions.Count == 0,
            "A callback from a replaced session has no action or state effect.");

        var unowned = DispatchAttempt.Decide(progress.State,
            new DispatchAttemptFact(DispatchFactKind.TaskEvent, null, EventSequence: 2));
        Assert(unowned.IgnoreReason == DispatchIgnoreReason.UnownedEvent &&
            ReferenceEquals(unowned.State, progress.State) && unowned.Actions.Count == 0,
            "An event without ownership cannot settle a live attempt.");

        var terminalDecision = DispatchAttempt.Decide(progress.State,
            new DispatchAttemptFact(DispatchFactKind.Completed, tracked.Identity, EventSequence: 2,
                Result: DispatchExecutionResult.Succeeded));
        Assert(!terminalDecision.Ignored && terminalDecision.State.Settled &&
            terminalDecision.State.Execution == DispatchExecutionResult.Succeeded &&
            terminalDecision.Actions.SequenceEqual([DispatchNextAction.Settle]),
            "A matching completion becomes a single settlement candidate.");

        var duplicateTerminal = DispatchAttempt.Decide(terminalDecision.State,
            new DispatchAttemptFact(DispatchFactKind.Completed, tracked.Identity, EventSequence: 3,
                Result: DispatchExecutionResult.Failed));
        Assert(duplicateTerminal.IgnoreReason == DispatchIgnoreReason.DuplicateTerminal &&
            ReferenceEquals(duplicateTerminal.State, terminalDecision.State) && duplicateTerminal.Actions.Count == 0,
            "A repeated terminal fact cannot overwrite the first terminal result.");

        var rejectedAfterProgress = DispatchAttempt.Decide(progress.State,
            new DispatchAttemptFact(DispatchFactKind.Rejected, tracked.Identity, EventSequence: 2));
        Assert(rejectedAfterProgress.IgnoreReason == DispatchIgnoreReason.ConflictingExecutionEvidence &&
            ReferenceEquals(rejectedAfterProgress.State, progress.State),
            "A late rejection cannot erase already observed execution evidence.");

        var terminal = remote.Tick(new RdpStatus
        {
            CommandId = commandId,
            Phase = "idle",
            UpdatedAt = now.ToString("O"),
            Events = [null!, new RdpTaskEvent { Seq = 1, Kind = RdpEventKinds.Finished }],
        }, now, 30);
        Assert(terminal.CompletionSignaled && terminal.NewEvents.Count == 1,
            "A malformed row and a throwing UI subscriber do not hide a valid terminal event in an idle heartbeat.");
        var succeeded = new RunPartResult("远程执行", true, false, "代理确认完成");
        Assert(batch.TryComplete(remote, succeeded) && !batch.TryComplete(remote, succeeded) && gateway.ReleaseCalls == 1 && !remote.HasCommand,
            "One terminal result removes the command and runs cleanup once even when cleanup throws.");
        var settled = batch.DescribeAttempt(remote);
        Assert(settled.Settled && settled.Execution == DispatchExecutionResult.Unknown,
            "The RunBatch completion gate is reflected as a settled attempt without inventing a result.");

        Assert(batch.TryComplete(local, new RunPartResult("本地执行", false, false, "已手动停止", Stopped: true)),
            "A stopped local run consumes its own slot.");
        Assert(batch.TryFinalize() && !batch.TryFinalize() && !batch.Register(retired), "The completed batch can finalize only once.");
        Assert(batch.Results.Count == 3 && RunSummary.ComposeHeadline(batch.Results).Contains("成功 1、异常 1、停止 1", StringComparison.Ordinal),
            "The batch summary preserves success, failed startup and stopped outcomes separately.");

        var journal = Directory.EnumerateFiles(Path.Combine(fixture.Path, "failures"), "*.log")
            .SelectMany(File.ReadLines).ToArray();
        foreach (var stage in new[] { "clear-previous-events", "clear-previous-live-logs", "publish-channel-event",
            "invalid-channel-events", "release-command-log-analysis" })
            Assert(journal.Any(line => line.Contains($" dispatch.{stage} ") && line.Contains($" {commandId} ")),
                $"{stage} records the command ID.");
        Assert(journal.All(line => !line.Contains(sensitive, StringComparison.Ordinal)), "Failure messages remain out of structured logs.");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static Task TestDispatchCompletion()
{
    string?[] phases = [null, "", "idle", "running", "stopping", "done", "stopped", "error",
        "DONE", "Stopped", "ERROR", " stopped ", "error ", "unknown"];
    bool[] flags = [false, true];
    foreach (var phase in phases)
    foreach (var awaiting in flags)
    foreach (var finished in flags)
    foreach (var abnormal in flags)
    foreach (var stopRequested in flags)
    {
        var tick = new RdpChannelTick
        {
            Status = phase is null ? null : new RdpStatus { Phase = phase },
            AwaitingAgent = awaiting,
            SawFinished = finished,
            FinishedAbnormal = abnormal,
        };
        var expectedSignal = !awaiting && (finished || phase is "done" or "stopped" or "error");
        var expectedAbnormal = !awaiting && (abnormal || phase == "error");
        var inputs = $"phase={phase ?? "<null>"}, awaiting={awaiting}, finished={finished}, abnormal={abnormal}, stop={stopRequested}";
        Assert(DispatchCompletion.CompletionSignaled(awaiting, finished, phase) == expectedSignal &&
            tick.CompletionSignaled == expectedSignal, $"Completion signal changed for {inputs}.");
        Assert(DispatchCompletion.Abnormal(awaiting, abnormal, phase) == expectedAbnormal &&
            tick.Abnormal == expectedAbnormal, $"Abnormal flag changed for {inputs}.");

        var stopped = stopRequested || phase == "stopped";
        var failed = expectedAbnormal && !stopped;
        var result = DispatchCompletion.Classify(stopRequested, phase, tick.Abnormal);
        Assert((result == DispatchExecutionResult.Stopped) == stopped &&
            (result == DispatchExecutionResult.Failed) == failed &&
            (result == DispatchExecutionResult.Succeeded) == (!stopped && !failed),
            $"Channel result changed for {inputs}.");
    }
    return Task.CompletedTask;
}

static Task TestDispatchAttemptFactMatrix()
{
    var identity = new DispatchAttemptIdentity("batch-1", "channel-1", "session-1", "command-1");

    var snapshot = new RunBatchAttemptSnapshot(identity.BatchId, identity.ChannelId, identity.SessionId,
        identity.CommandId, "stopping", StopRequested: true, CompletionReported: false);
    var stopping = DispatchAttemptAdapter.FromRunBatch(snapshot);
    Assert(stopping.Delivery == DispatchDeliveryEvidence.Unknown && stopping.HasExecutionEvidence &&
        stopping.Execution == DispatchExecutionResult.Running && !stopping.Settled && !stopping.StopAcknowledged,
        "A stopping phase is progress. The snapshot contains neither command nor stop acknowledgements.");
    var reported = DispatchAttemptAdapter.FromRunBatch(snapshot with { Phase = "idle", CompletionReported = true });
    Assert(reported.Settled && reported.Delivery == DispatchDeliveryEvidence.Unknown &&
        reported.Execution == DispatchExecutionResult.Unknown && !reported.HasExecutionEvidence,
        "A host completion flag alone proves neither execution nor command acceptance.");

    var registered = DispatchAttempt.Decide(null,
        new DispatchAttemptFact(DispatchFactKind.Registered, identity));
    Assert(!registered.Ignored && registered.State.Delivery == DispatchDeliveryEvidence.Registered &&
        registered.State.Execution == DispatchExecutionResult.NotStarted && !registered.State.Settled &&
        registered.Actions.SequenceEqual([DispatchNextAction.Observe]),
        "Registration only records queue ownership and does not claim delivery.");

    var unbound = identity with { CommandId = " " };
    var queued = DispatchAttempt.Decide(null, new DispatchAttemptFact(DispatchFactKind.Registered, unbound));
    foreach (var kind in new[] { DispatchFactKind.Acknowledged, DispatchFactKind.Rejected,
        DispatchFactKind.TaskEvent, DispatchFactKind.Progress, DispatchFactKind.StopAcknowledged,
        DispatchFactKind.Completed, DispatchFactKind.StopObserved })
    {
        var missing = DispatchAttempt.Decide(queued.State, new DispatchAttemptFact(kind, unbound, 1));
        Assert(missing.IgnoreReason == DispatchIgnoreReason.UnownedEvent && missing.Actions.Count == 0 &&
            ReferenceEquals(missing.State, queued.State), $"{kind} needs a nonblank command ID.");
    }
    var stopBeforeWrite = DispatchAttempt.Decide(queued.State, new DispatchAttemptFact(DispatchFactKind.StopRequested, unbound));
    Assert(stopBeforeWrite.State.StopRequested && !stopBeforeWrite.State.StopAcknowledged && !stopBeforeWrite.State.Settled,
        "The controller can request a stop before the command is bound.");

    var preparationFailed = DispatchAttempt.Decide(null,
        new DispatchAttemptFact(DispatchFactKind.PreparationFailed, identity, FailureStage: "preflight"));
    Assert(preparationFailed.State.Delivery == DispatchDeliveryEvidence.None &&
        preparationFailed.State.Execution == DispatchExecutionResult.Failed &&
        preparationFailed.State.Settled && preparationFailed.State.FailureStage == "preflight" &&
        preparationFailed.Actions.SequenceEqual([DispatchNextAction.Settle]),
        "A failure before writing is settled as not sent.");

    var writeStarted = DispatchAttempt.Decide(registered.State,
        new DispatchAttemptFact(DispatchFactKind.WriteStarted, identity));
    var repeatedStart = DispatchAttempt.Decide(writeStarted.State,
        new DispatchAttemptFact(DispatchFactKind.WriteStarted, identity));
    Assert(repeatedStart.IgnoreReason == DispatchIgnoreReason.DuplicateEvent &&
        ReferenceEquals(repeatedStart.State, writeStarted.State) && repeatedStart.Actions.Count == 0,
        "A duplicate write start cannot schedule another action.");
    var uncertainWrite = DispatchAttempt.Decide(writeStarted.State,
        new DispatchAttemptFact(DispatchFactKind.WriteFailed, identity, MayHaveBeenWritten: true,
            FailureStage: "bridge-write"));
    Assert(writeStarted.State.Delivery == DispatchDeliveryEvidence.MayHaveBeenWritten &&
        uncertainWrite.State.Delivery == DispatchDeliveryEvidence.Unknown &&
        !uncertainWrite.State.Settled &&
        uncertainWrite.Actions.SequenceEqual([DispatchNextAction.ObserveTimeout]),
        "A write failure after the possible-write boundary remains delivery-unknown and is not resent.");

    var registeredTimeout = DispatchAttempt.Decide(registered.State,
        new DispatchAttemptFact(DispatchFactKind.TimedOut, identity, FailureStage: "pre-write-timeout"));
    Assert(registeredTimeout.State.Delivery == DispatchDeliveryEvidence.Registered &&
        registeredTimeout.State.Execution == DispatchExecutionResult.NotStarted &&
        !registeredTimeout.State.Settled,
        "A timeout before the possible-write boundary does not imply that a command was sent.");

    var latePreparation = DispatchAttempt.Decide(uncertainWrite.State,
        new DispatchAttemptFact(DispatchFactKind.PreparationFailed, identity, FailureStage: "late-preflight"));
    Assert(latePreparation.IgnoreReason == DispatchIgnoreReason.ConflictingDeliveryEvidence &&
        ReferenceEquals(latePreparation.State, uncertainWrite.State) && latePreparation.Actions.Count == 0,
        "A late preparation failure cannot rewrite an uncertain delivery.");

    var repeatedWriteFailure = DispatchAttempt.Decide(uncertainWrite.State,
        new DispatchAttemptFact(DispatchFactKind.WriteFailed, identity, FailureStage: "repeated-write"));
    Assert(repeatedWriteFailure.State.Delivery == DispatchDeliveryEvidence.Unknown &&
        !repeatedWriteFailure.State.Settled &&
        repeatedWriteFailure.Actions.SequenceEqual([DispatchNextAction.ObserveTimeout]),
        "A repeated write failure keeps an already unknown delivery unresolved.");

    var acknowledged = DispatchAttempt.Decide(registered.State,
        new DispatchAttemptFact(DispatchFactKind.Acknowledged, identity));
    Assert(acknowledged.State.Delivery == DispatchDeliveryEvidence.Accepted &&
        acknowledged.State.Execution == DispatchExecutionResult.NotStarted &&
        acknowledged.Actions.SequenceEqual([DispatchNextAction.AwaitProgress]),
        "A matching positive ACK proves receipt but not execution.");

    var lateWriteFailure = DispatchAttempt.Decide(acknowledged.State,
        new DispatchAttemptFact(DispatchFactKind.WriteFailed, identity, FailureStage: "late-write"));
    Assert(lateWriteFailure.IgnoreReason == DispatchIgnoreReason.ConflictingDeliveryEvidence &&
        ReferenceEquals(lateWriteFailure.State, acknowledged.State),
        "A late write failure cannot downgrade an acknowledged delivery.");

    var rejected = DispatchAttempt.Decide(registered.State,
        new DispatchAttemptFact(DispatchFactKind.Rejected, identity, FailureStage: "busy"));
    Assert(rejected.State.Delivery == DispatchDeliveryEvidence.Rejected &&
        rejected.State.Execution == DispatchExecutionResult.Failed && rejected.State.Settled,
        "A matching negative ACK settles a not-started attempt.");

    var progress = DispatchAttempt.Decide(acknowledged.State,
        new DispatchAttemptFact(DispatchFactKind.Progress, identity, EventSequence: 7));
    Assert(progress.State.HasExecutionEvidence && progress.State.Execution == DispatchExecutionResult.Running &&
        progress.State.Delivery == DispatchDeliveryEvidence.Accepted && progress.State.LastEventSequence == 7 &&
        !progress.State.Settled, "Progress preserves the positive ACK and records the event cursor.");

    var noAck = DispatchAttempt.Decide(writeStarted.State,
        new DispatchAttemptFact(DispatchFactKind.Progress, identity, EventSequence: 7));
    Assert(noAck.State.HasExecutionEvidence && noAck.State.Execution == DispatchExecutionResult.Running &&
        noAck.State.Delivery == DispatchDeliveryEvidence.Unknown && !noAck.State.Settled,
        "Progress without a positive ACK never claims acknowledged delivery.");
    var lateAck = DispatchAttempt.Decide(noAck.State, new DispatchAttemptFact(DispatchFactKind.Acknowledged, identity));
    Assert(lateAck.State == progress.State && lateAck.Actions.SequenceEqual([DispatchNextAction.AwaitCompletion]),
        "An ACK arriving after progress preserves the running state and event cursor.");

    foreach (var state in new[] { acknowledged.State, progress.State, noAck.State })
    foreach (var kind in new[] { DispatchFactKind.WriteStarted, DispatchFactKind.WriteFailed,
        DispatchFactKind.TimedOut, DispatchFactKind.Rejected, DispatchFactKind.PreparationFailed })
    {
        var late = DispatchAttempt.Decide(state, new DispatchAttemptFact(kind, identity, EventSequence: 8,
            Result: DispatchExecutionResult.Failed, MayHaveBeenWritten: true, FailureStage: "stale"));
        Assert(late.Ignored && ReferenceEquals(late.State, state) && late.Actions.Count == 0,
            $"Late {kind} cannot erase {state.Delivery}/{state.Execution} or consume the next sequence.");
    }

    foreach (var result in Enum.GetValues<DispatchExecutionResult>())
    {
        var task = new DispatchAttemptFact(DispatchFactKind.TaskEvent, identity, EventSequence: 8,
            Result: result, FailureStage: "task-only");
        var taskDone = DispatchAttempt.Decide(noAck.State, task);
        Assert(!taskDone.Ignored && !taskDone.State.Settled && taskDone.State.Execution == DispatchExecutionResult.Running &&
            taskDone.State.LastEventSequence == 8 && taskDone.State.Delivery == DispatchDeliveryEvidence.Unknown &&
            taskDone.State.FailureStage is null && taskDone.Actions.SequenceEqual([DispatchNextAction.AwaitCompletion]),
            $"A task result of {result} neither settles the channel nor supplies an ACK.");
        var duplicate = DispatchAttempt.Decide(taskDone.State, task);
        Assert(duplicate.IgnoreReason == DispatchIgnoreReason.DuplicateEvent &&
            ReferenceEquals(duplicate.State, taskDone.State) && duplicate.Actions.Count == 0,
            "A duplicate task event cannot advance the cursor or request another action.");
        var completed = DispatchAttempt.Decide(taskDone.State,
            new DispatchAttemptFact(DispatchFactKind.Completed, identity, EventSequence: 8,
                Result: DispatchExecutionResult.Succeeded));
        Assert(completed.State.Settled && completed.State.Execution == DispatchExecutionResult.Succeeded &&
            completed.Actions.SequenceEqual([DispatchNextAction.Settle]),
            "The completion snapshot may refer to the last consumed event in the same poll.");
    }

    var unknownCompletion = DispatchAttempt.Decide(progress.State,
        new DispatchAttemptFact(DispatchFactKind.Completed, identity, EventSequence: 8));
    Assert(unknownCompletion.State.Settled && unknownCompletion.State.Execution == DispatchExecutionResult.Unknown &&
        unknownCompletion.Actions.SequenceEqual([DispatchNextAction.Settle]),
        "A terminal snapshot with insufficient result evidence settles as unknown, never as success.");

    var oldSequence = DispatchAttempt.Decide(progress.State,
        new DispatchAttemptFact(DispatchFactKind.Progress, identity, EventSequence: 7));
    Assert(oldSequence.IgnoreReason == DispatchIgnoreReason.DuplicateEvent &&
        ReferenceEquals(oldSequence.State, progress.State) && oldSequence.Actions.Count == 0,
        "An already-consumed sequence has no side effect.");

    foreach (var kind in new[] { DispatchFactKind.Progress, DispatchFactKind.TaskEvent,
        DispatchFactKind.Completed, DispatchFactKind.StopObserved })
    {
        var lateSequence = DispatchAttempt.Decide(progress.State, new DispatchAttemptFact(kind, identity, EventSequence: 6));
        Assert(lateSequence.IgnoreReason == DispatchIgnoreReason.OutOfOrderEvent &&
            ReferenceEquals(lateSequence.State, progress.State) && lateSequence.Actions.Count == 0,
            $"An older {kind} cannot move the attempt backwards or settle it.");
    }

    var foreignBatch = DispatchAttempt.Decide(progress.State,
        new DispatchAttemptFact(DispatchFactKind.Completed,
            identity with { BatchId = "batch-2" }, EventSequence: 8,
            Result: DispatchExecutionResult.Succeeded));
    var foreignChannel = DispatchAttempt.Decide(progress.State,
        new DispatchAttemptFact(DispatchFactKind.Completed,
            identity with { ChannelId = "channel-2" }, EventSequence: 8,
            Result: DispatchExecutionResult.Succeeded));
    Assert(foreignBatch.IgnoreReason == DispatchIgnoreReason.UnownedEvent &&
        foreignChannel.IgnoreReason == DispatchIgnoreReason.UnownedEvent &&
        ReferenceEquals(foreignBatch.State, progress.State) &&
        ReferenceEquals(foreignChannel.State, progress.State),
        "A fact from another batch or channel cannot settle this attempt.");

    var timeout = DispatchAttempt.Decide(uncertainWrite.State,
        new DispatchAttemptFact(DispatchFactKind.TimedOut, identity, Result: DispatchExecutionResult.Failed,
            FailureStage: "ack-timeout"));
    Assert(timeout.State.Delivery == DispatchDeliveryEvidence.Unknown &&
        timeout.State.Execution == DispatchExecutionResult.Unknown && !timeout.State.Settled &&
        timeout.Actions.SequenceEqual([DispatchNextAction.ObserveTimeout]),
        "A timeout without a terminal execution fact remains observable and unresolved.");
    var staleStart = DispatchAttempt.Decide(timeout.State, new DispatchAttemptFact(DispatchFactKind.WriteStarted, identity));
    Assert(staleStart.Ignored && ReferenceEquals(staleStart.State, timeout.State) && staleStart.Actions.Count == 0,
        "A late write start cannot reset an unresolved timeout.");

    var stopRequested = DispatchAttempt.Decide(progress.State,
        new DispatchAttemptFact(DispatchFactKind.StopRequested, identity, EventSequence: 9));
    foreach (var kind in new[] { DispatchFactKind.StopAcknowledged, DispatchFactKind.StopObserved })
    {
        var stale = DispatchAttempt.Decide(stopRequested.State, new DispatchAttemptFact(kind,
            identity with { CommandId = "previous" }, EventSequence: 10));
        var retired = DispatchAttempt.Decide(stopRequested.State, new DispatchAttemptFact(kind,
            identity with { SessionId = "previous" }, EventSequence: 10));
        Assert(stale.IgnoreReason == DispatchIgnoreReason.StaleCommand && retired.IgnoreReason == DispatchIgnoreReason.ReplacedSession &&
            ReferenceEquals(stale.State, stopRequested.State) && ReferenceEquals(retired.State, stopRequested.State) &&
            stale.Actions.Count == 0 && retired.Actions.Count == 0, $"Only the pending command's session can supply {kind}.");
    }
    var stopAck = DispatchAttempt.Decide(stopRequested.State,
        new DispatchAttemptFact(DispatchFactKind.StopAcknowledged, identity));
    Assert(stopRequested.State.StopRequested && !stopRequested.State.StopAcknowledged && !stopRequested.State.Settled &&
        stopAck.State.StopAcknowledged && stopAck.State.StopRequested && !stopAck.State.Settled &&
        stopAck.State.Execution == DispatchExecutionResult.Running && stopAck.State.LastEventSequence == 9 &&
        stopAck.Actions.SequenceEqual([DispatchNextAction.AwaitCompletion]),
        "A stop ACK confirms the request while execution and settlement are still pending.");
    var stopOnly = DispatchAttempt.Decide(registered.State, new DispatchAttemptFact(DispatchFactKind.StopAcknowledged, identity));
    Assert(stopOnly.State.StopAcknowledged && !stopOnly.State.HasExecutionEvidence && !stopOnly.State.Settled &&
        stopOnly.State.Delivery == registered.State.Delivery, "A stop ACK cannot stand in for the dispatch ACK or progress.");
    var stopped = DispatchAttempt.Decide(stopAck.State,
        new DispatchAttemptFact(DispatchFactKind.StopObserved, identity, EventSequence: 10));
    Assert(stopped.State.StopRequested && stopped.State.StopAcknowledged &&
        stopped.State.Execution == DispatchExecutionResult.Stopped && stopped.State.Settled &&
        stopped.Actions.SequenceEqual([DispatchNextAction.Settle]), "Only the observed stop settles this command.");
    foreach (var kind in Enum.GetValues<DispatchFactKind>())
    {
        var afterStop = DispatchAttempt.Decide(stopped.State, new DispatchAttemptFact(kind, identity, EventSequence: 11));
        Assert(afterStop.IgnoreReason == DispatchIgnoreReason.DuplicateTerminal &&
            ReferenceEquals(afterStop.State, stopped.State) && afterStop.Actions.Count == 0,
            $"Late {kind} cannot replace the stopped result.");
    }

    return Task.CompletedTask;
}

static Task TestCatalogEntryFormats()
{
    using var fixture = new RunnerFixture();
    var project = new LaunchProject { Id = "fixture", Entries = new() { "gui.exe", "launch.cmd", "run.bat", "main.py" } };
    var directory = Directory.CreateDirectory(Path.Combine(fixture.Path, "package", "release")).FullName;
    var entries = new[] { "gui.exe", "launch.CMD", "run.bat", "main.py" };
    foreach (var entry in entries.Append("helper.py"))
        File.WriteAllText(Path.Combine(directory, entry), string.Empty);

    var direct = ScriptPackageService.FindEntries(project, directory, includeSubdirectories: false);
    var nested = ScriptPackageService.FindEntries(project, fixture.Path, includeSubdirectories: true);
    var expected = entries.Select(entry => Path.Combine(directory, entry));
    Assert(direct.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase), "The package root returns all four configured files.");
    Assert(nested.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase), "A parent directory finds only the configured files.");

    var rootEntry = Path.Combine(fixture.Path, "launch.cmd");
    File.WriteAllText(rootEntry, string.Empty);
    Assert(ScriptPackageService.FindEntries(project, fixture.Path, includeSubdirectories: true).SequenceEqual(new[] { rootEntry }),
        "A configured entry at the selected root takes precedence over nested packages.");
    return Task.CompletedTask;
}

static Task TestBatchLaunchRelay()
{
    using var fixture = new RunnerFixture();
    var directory = Directory.CreateDirectory(Path.Combine(fixture.Path, "portable package")).FullName;
    var workerFile = Path.Combine(directory, "worker.exe");
    File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), workerFile);
    var batchFile = Path.Combine(directory, "launch worker.cmd");
    File.WriteAllText(batchFile, """
        @echo off
        if not "%~1"=="-i" exit /b 71
        if not "%~2"=="daily run" exit /b 72
        start "" /b "%~dp0worker.exe" -n 5 127.0.0.1 >nul
        exit /b 0
        """);

    using var otherWorker = ProcessLauncher.Start(workerFile, "-n 5 127.0.0.1", directory);
    var (file, arguments) = CommandLine.BuildTaskCommand(batchFile, true, "-i \"daily run\"");
    Assert(NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var session), "Read the test process session.");
    var launchTime = DateTime.UtcNow.ToFileTimeUtc();
    using var launcher = ProcessLauncher.Start(file, arguments, directory);
    Assert(launcher.Wait(5000) && launcher.Poll() == 0, "The batch file received the arguments and exited successfully.");
    using var worker = ProcessLauncher.FindStartedChild(launcher.Pid, workerFile, launchTime, session);
    Assert(worker is not null && worker.Pid != otherWorker.Pid, "Match the detached child after its launcher exits.");
    Assert(ProcessLauncher.FindStartedChild(launcher.Pid, Path.Combine(fixture.Path, "worker.exe"), launchTime, session) is null,
        "Reject the same image name from another package path.");
    Assert(worker!.Wait(10000) && worker.Poll() == 0, "The held worker handle reports the eventual exit code.");
    Assert(otherWorker.Wait(5000), "The unrelated worker exits on its own.");
    return Task.CompletedTask;
}

static Task TestSingleScriptInstaller()
{
    using var fixture = new RunnerFixture();
    var project = new LaunchProject
    {
        Entries = ["program.exe"],
        Download = new LaunchDownload { AssetPatterns = ["sample-setup*.exe"] },
    };
    var wrapper = Directory.CreateDirectory(Path.Combine(fixture.Path, "脚本 安装包")).FullName;
    var installer = Path.Combine(wrapper, "sample-setup.exe");
    var portable = Path.Combine(wrapper, "program.exe");
    var image = Path.Combine(Environment.SystemDirectory, "cmd.exe");
    Assert(ScriptPackageService.FindSingleInstaller(project, fixture.Path) is null, "An empty archive has no installer");
    File.Copy(image, installer);
    Equal(installer, ScriptPackageService.FindSingleInstaller(project, fixture.Path),
        "The single registered installer is found inside a wrapper directory");
    File.Copy(image, portable);
    Assert(ScriptPackageService.FindSingleInstaller(project, fixture.Path) is null,
        "An archive with multiple files follows normal extraction");
    File.Delete(installer);
    Assert(ScriptPackageService.FindSingleInstaller(project, fixture.Path) is null,
        "A single portable executable remains a runnable entry");
    File.Move(portable, installer);
    File.WriteAllText(installer, "MZ");
    Assert(ScriptPackageService.FindSingleInstaller(project, fixture.Path) is null,
        "A truncated executable does not qualify as an installer");
    return Task.CompletedTask;
}

static Task TestScriptExitCleanupMonitor()
{
    var task = new TaskConfig
    {
        WaitMode = WaitModes.DirectProcess,
        ProcessKeywords = new() { "StarRail" },
        WindowKeywords = new() { "星穹铁道" },
    };

    Assert(task.CloseGameOnScriptExit, "New tasks default to script-exit cleanup.");
    var missing = System.Text.Json.JsonSerializer.Deserialize<TaskConfig>("{}");
    Assert(missing?.CloseGameOnScriptExit == true, "Tasks without a saved choice use the current default.");
    var savedOff = System.Text.Json.JsonSerializer.Deserialize<TaskConfig>("""{"close_game_on_script_exit":false}""");
    Assert(savedOff?.CloseGameOnScriptExit == false, "An explicit opt-out remains disabled.");
    Assert(ScriptRunner.BuildMonitorSpec(task).Kind == MonitorKinds.Direct, "Cleanup must wait for the script handle.");
    task.CloseGameOnScriptExit = false;
    Assert(ScriptRunner.BuildMonitorSpec(task).Kind == MonitorKinds.Window, "The window monitor retains priority without cleanup.");
    task.WindowKeywords = new();
    Assert(ScriptRunner.BuildMonitorSpec(task).Kind == MonitorKinds.Process, "The process monitor retains priority without cleanup.");
    return Task.CompletedTask;
}

static Task TestMonitorObservationFailure()
{
    double? since = null;
    Assert(!ScriptRunner.ConfirmedMonitorAbsence(ref since, false, true, 1), "first observation starts the wait");
    Assert(!ScriptRunner.ConfirmedMonitorAbsence(ref since, false, false, 16) && since is null,
        "a failed query must clear the previous absence window");
    Assert(!ScriptRunner.ConfirmedMonitorAbsence(ref since, false, true, 17), "a new wait starts after recovery");
    Assert(ScriptRunner.ConfirmedMonitorAbsence(ref since, false, true, 32), "15 seconds of observed absence should complete");
    Assert(!ScriptRunner.ConfirmedMonitorAbsence(ref since, true, true, 33) && since is null,
        "a match resets the absence window again");

    // Pure monitor transition checks: no files, script, OS process or UI calls.
    var progress = new Yomori.Services.Scripting.ScriptMonitorPolicy.Progress();
    Assert(progress.Observe(true, false, false, false, 1, 0).FirstPresent,
        "A present match remains enough to appear even when other probes were incomplete.");
    Assert(!progress.Observe(true, true, false, false, 2, 0).FirstPresent,
        "Repeated presence must not notify twice.");
    Assert(progress.Observe(false, true, false, false, 3, 0).AbsenceStarted,
        "Known absence starts the grace window.");
    Assert(!progress.Observe(false, false, false, false, 18, 0).AbsenceConfirmed,
        "An unknown sample at the deadline cannot confirm absence.");
    Assert(progress.Observe(false, true, false, false, 19, 0).AbsenceStarted,
        "The next reliable absence starts over.");
    Assert(!progress.Observe(false, true, false, false, 33.999, 0).AbsenceConfirmed,
        "A fractional second before the 15-second boundary is insufficient.");
    Assert(progress.Observe(false, true, false, false, 34, 0).AbsenceConfirmed,
        "A fresh 15-second absence confirms completion.");
    Assert(!progress.Observe(true, true, false, false, 35, 0).FirstPresent &&
           progress.Observe(false, true, false, false, 36, 0).AbsenceStarted,
        "Renewed presence resets absence, not the first-appearance notification.");

    var standard = new Yomori.Services.Scripting.ScriptMonitorPolicy.Progress();
    var first = standard.Observe(false, false, true, false, 180, 180);
    Assert(first.FirstLauncherExit && first.AppearanceDeadline,
        "Standard monitor's elapsed-from-start deadline and first exit can share a poll.");
    var repeat = standard.Observe(false, true, true, false, 181, 180);
    Assert(!repeat.FirstLauncherExit && repeat.AppearanceDeadline,
        "First exit is reported once.");

    var ok = new Yomori.Services.Scripting.ScriptMonitorPolicy.Progress();
    Assert(ok.Observe(false, true, true, true, 100, 0).FirstLauncherExit,
        "OK's appearance clock starts at first launcher exit.");
    Assert(!ok.Observe(false, true, true, true, 279.999, 0).AppearanceDeadline,
        "OK uses elapsed-after-exit, not total task elapsed.");
    Assert(!ok.Observe(false, true, true, true, 280, 280).AppearanceDeadline,
        "At equal OK task timeout the existing timeout path wins.");
    Assert(ok.Observe(false, false, true, true, 280, 281).AppearanceDeadline,
        "Before the task timeout, the appearance deadline remains independent of query completeness.");
    return Task.CompletedTask;
}

static Task TestOkWindowMonitor()
{
    var resolution = new LaunchResolution
    {
        Frontend = new LaunchFrontend
        {
            Id = "oks",
            Commands = [new LaunchCommand { Id = "task1-exit", Args = "-t 1 -e", Monitor = new LaunchMonitor() }],
        },
    };
    var choice = LaunchPresetResolver.BuildChoices(resolution, null, out _).Single();
    var task = new TaskConfig();
    LaunchPresetResolver.Apply(choice, task, true, null, 1);
    Equal(WaitModes.WindowTitle, task.WaitMode, "Cached direct-exit presets should use the window mode");
    Assert(task.UsesOkWindowMonitor && !task.UsesScriptExitCleanup, "The launcher exiting does not finish the task");
    Assert(task.ProcessKeywords.Count == 0 && task.WindowKeywords.Count == 0 && task.WaitProcessName.Length == 0,
        "The short OK keyword is not added to the process cleanup lists");
    var restored = JsonSerializer.Deserialize<TaskConfig>(JsonSerializer.Serialize(task.Clone()))!;
    Equal("window_process_keyword", ScriptRunner.BuildMonitorSpec(restored).Source, "The scope survives export and dispatch");
    restored.WaitMode = WaitModes.DirectProcess;
    Assert(!restored.UsesOkWindowMonitor && restored.UsesScriptExitCleanup, "Explicit direct mode still takes effect");
    restored.CleanupTouched = true;
    LaunchPresetResolver.Apply(choice, restored, true, null, 1);
    Equal(WaitModes.DirectProcess, restored.WaitMode, "Reapplying a preset preserves manually adjusted completion settings");

    const string script = @"C:\Scripts\ok-ww\ok-ww.exe";
    Assert(ProcessHelper.IsOkWindowProcess(script, @"c:\scripts\ok-ww\OK-WW.exe"), "The bound exe is allowed");
    Assert(ProcessHelper.IsOkWindowProcess(script, @"C:\Scripts\ok-ww\ok.exe"), "The OK worker in the bound directory is allowed");
    Assert(ProcessHelper.IsOkWindowProcess(script, @"C:\Scripts\ok-ww\data\apps\ok-ww\python\pythonw.exe"), "The packaged worker is allowed");
    Assert(ProcessHelper.IsOkWindowProcess(@"C:\Scripts\ok-ap\ok-ap.cmd", @"C:\Scripts\ok-ap\data\apps\ok-ap\python\pythonw.exe"),
        "The portable CMD entry matches its packaged worker");
    Assert(!ProcessHelper.IsOkWindowProcess(script, @"C:\Scripts\old\ok-ww.exe"), "A different installation cannot own the window");
    Assert(!ProcessHelper.IsOkWindowProcess(script, @"C:\Scripts\ok-ww\data\apps\ok-gi\python\pythonw.exe"), "Another OK project cannot own the window");
    Assert(!ProcessHelper.IsOkWindowProcess(script, @"C:\Scripts\ok-ww\updater.exe"), "The updater image cannot own the window");
    return Task.CompletedTask;
}

static async Task TestTaskLogPanel()
{
    var inference = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var panel = new TaskLogPanel((_, _, _) => inference.Task);
    var queue = new TaskLogQueue<int>();
    var progress = new ExternalLogLine { Text = "已结算 24 次", NodeText = "original" };
    var diagnostic = new ExternalLogLine { Text = "ScreenDCScreencap.cpp: 截图失败" };
    var rows = new List<(int Id, ExternalLogLine Line)>();
    var pending = panel.Prepare(progress, "测试");
    queue.Add(1, progress, pending);
    queue.Add(2, diagnostic, panel.Prepare(diagnostic, "测试"));
    queue.Drain((id, line) => rows.Add((id,line)));
    if (rows.Count != 0) throw new InvalidOperationException("Log rows overtook pending inference");
    inference.SetResult(2);
    await pending;
    queue.Drain((id, line) => rows.Add((id,line)));
    if (rows.Count != 2 || rows[0].Id != 1 || rows[0].Line.ArchiveText != "original" ||
        rows[1].Id != 2 || rows[1].Line.Text.Length != 0 || rows[1].Line.ArchiveText != diagnostic.Text)
        throw new InvalidOperationException("Ordered panel and archive diverged");

    var start = new ExternalLogLine { Kind = ExternalLogKind.TaskStart, Text = "▶ 任务开始：清体力" };
    var stop = new ExternalLogLine { Text = "开拓力不足，结束本副本项" };
    var done = new ExternalLogLine { Kind = ExternalLogKind.TaskDone, Text = "✔ 完成" };
    await panel.Prepare(start, null);
    await panel.Prepare(stop, null);
    var result = await panel.Prepare(done, null);
    if (result.Kind != ExternalLogKind.Notice || !result.Text.Contains("提前结束") || !result.Text.Contains("开拓力不足"))
        throw new InvalidOperationException("Task stop was converted into a completion");

    var failures = new TaskLogPanel((_, _, _) => Task.FromResult<int?>(4));
    var error = await failures.Prepare(new ExternalLogLine
    {
        Text = "[20:58:51] 无法领取本轮奖励，已提交重领请求", Level = ExternalLogLevel.Info,
    }, "奖励领取");
    Assert(error.AnalysisErrors.Count == 1 && error.AnalysisErrors[0].SourceTime == "20:58:51",
        "An analyzed in-run task error keeps its own timestamp even at INFO level");
    var technical = new ExternalLogLine
    {
        Text = "✗ ScreenDCScreencap.cpp: GetWindowRect failed", Level = ExternalLogLevel.Error,
        Kind = ExternalLogKind.TaskFail,
    };
    Assert((await failures.Prepare(technical, "奖励领取")).AnalysisErrors.Count == 0,
        "An adapter's technical error flag is not analysis evidence");
    var warning = new TaskLogPanel((_, _, _) => Task.FromResult<int?>(5));
    Assert((await warning.Prepare(new ExternalLogLine { Text = "暂未连上，正在重试" }, null)).AnalysisErrors.Count == 0,
        "Warning classification does not emit a finding");
    var fallback = new TaskLogPanel((_, _, _) => Task.FromResult<int?>(null));
    if (!ReferenceEquals(progress, await fallback.Prepare(progress, "测试")))
        throw new InvalidOperationException("Unavailable inference lost the original row");

    var ok = new TaskLogPanel((_, _, _) => Task.FromResult<int?>(4));
    const string okFile = "ok-script.log";
    static ExternalLogLine OkLine(string body) => new() { Text = "2026-01-01 20:58:51,120 " + body };
    var queued = OkLine("INFO ok.core.start_controller TaskExecutor:queued onetime_task 每日补给");
    var closed = OkLine("INFO MainThread MainWindow:Window closed exit_event.is not set False");
    Assert((await ok.Prepare(queued, null, okFile)).Text.Length == 0 &&
           (await ok.Prepare(closed, null, okFile)).AnalysisErrors.Count == 0,
        "OK-script startup and window diagnostics cannot become task events");
    var picked = await ok.Prepare(OkLine("INFO TaskExecutor TaskExecutor:get queued onetime_task 每日补给"), null, okFile);
    Assert(picked.Kind == ExternalLogKind.TaskStart && picked.Text == "▶ 任务开始：每日补给",
        "OK-script pickup marks the real task start");
    var step = await ok.Prepare(OkLine("INFO TaskExecutor DailyTask:开始任务: 领取物资"), null, okFile);
    Assert(step.Kind == ExternalLogKind.Notice && step.Text == "开始执行领取物资",
        "An OK-script step does not replace the current task");
    var click = OkLine("INFO TaskExecutor SupplyTask:left_click submit (100, 200)");
    Assert((await ok.Prepare(click, null, okFile)).Text.Length == 0,
        "An OK-script UI click is omitted from the panel");
    var fail = await ok.Prepare(OkLine("ERROR TaskExecutor TaskExecutor:每日补给 exception stopped Traceback"), null, okFile);
    Assert(fail.Text == "✘ 任务失败：每日补给" && fail.AnalysisErrors.Count == 1,
        "The executor's explicit terminal error retains task scope without the traceback");
    Assert((await ok.Prepare(OkLine("ERROR TaskExecutor TaskExecutor:每日补给 exception stopped Traceback"), null, okFile)).Text.Length == 0,
        "A repeated terminal error cannot close a second task");
}

static async Task TestLogProjectionFailures()
{
    using var fixture = new RunnerFixture();
    const string correlation = "75164b2eb2c8";
    const string privateText = "synthetic-private-log-body";
    FailureLog.Configure(fixture.Path);
    try
    {
        var adapter = new FailingLogAdapter(privateText);
        var pipeline = new ExternalLogPipeline(ExternalLogViews.Panel, null, adapter, correlation: correlation);
        var original = new ExternalLogLine { Text = privateText, Raw = privateText, Level = ExternalLogLevel.Error };
        var rows = new List<ExternalLogLine>();
        pipeline.Append(original, original.Raw, null, rows);
        Assert(rows.Count == 1 && ReferenceEquals(rows[0], original), "Adapter failure lost or changed the original line.");
        pipeline.Append(original, original.Raw, null, rows);
        Assert(rows.Count == 2 && rows[1].Text == "projected", "A valid subsequent line should use the adapter normally.");
        Assert(pipeline.Tick().Count == 0, "A failed heartbeat must allow later polling.");
        Assert(pipeline.Tick().Count == 0 && adapter.EmptyTickCount == ExternalLogPipeline.MaxOutputLinesPerPoll,
            "An adapter that keeps returning empty projections must stop at the per-poll limit.");
        adapter.Stall = false;
        pipeline.Tick();

        var queue = new TaskLogQueue<int>();
        var late = new TaskCompletionSource<ExternalLogLine>();
        var emitted = new List<int>();
        queue.Add(1, original, late.Task, correlation);
        queue.Add(2, original, Task.FromException<ExternalLogLine>(new IOException(privateText)), correlation);
        queue.Drain((id, _) => emitted.Add(id));
        Assert(emitted.Count == 0, "Faulted work must not overtake an earlier pending row.");
        queue.Drain((id, line) =>
        {
            Assert(ReferenceEquals(line, original), "Failed or released inference should retain the original row.");
            emitted.Add(id);
        }, final: true);
        Assert(emitted.SequenceEqual(new[] { 1, 2 }), "Terminal drain changed order or dropped a row.");
        late.SetException(new InvalidDataException(privateText));
        var cleared = new TaskCompletionSource<ExternalLogLine>();
        queue.Add(3, original, cleared.Task, correlation);
        queue.Clear();
        cleared.SetException(new InvalidDataException(privateText));

        var records = Directory.CreateDirectory(Path.Combine(fixture.Path, "ExecutionRecords")).FullName;
        File.WriteAllText(Path.Combine(records, "20261214.json"), "{" + privateText);
        var source = Path.Combine(fixture.Path, "better-genshin-impact20261214.log");
        var panel = new TaskLogPanel(_ => Task.FromResult<int?>(null), correlation);
        await panel.Prepare(new ExternalLogLine
        {
            Text = "开始执行 JS 脚本：测试", SourceTime = "01:02:03", Kind = ExternalLogKind.TaskStart,
        }, null, source);
        var terminal = await panel.Prepare(new ExternalLogLine
        {
            Text = "脚本执行结束：测试（5 秒）", SourceTime = "01:02:08", Kind = ExternalLogKind.TaskDone,
        }, null, source);
        Assert(terminal.Kind == ExternalLogKind.Notice && terminal.AnalysisErrors.Count == 0,
            "Damaged BetterGI records must leave the end unconfirmed.");

        var log = Directory.EnumerateFiles(Path.Combine(fixture.Path, "failures"), "*.log").Single();
        var journal = File.ReadAllText(log);
        foreach (var operation in new[] { "external-log-pipeline.append", "external-log-pipeline.append-recovered",
                     "external-log-pipeline.tick", "external-log-pipeline.tick-empty-limit", "task-log-queue.analysis-failed",
                     "task-log-queue.final-pending-analysis", "task-log-panel.better-record-read" })
            Assert(journal.Split('\n').Any(line => line.Contains($"[failure-v1] {operation} ", StringComparison.Ordinal) &&
                line.Contains(correlation, StringComparison.Ordinal)), $"Missing correlated event {operation}.");
        Assert(SpinWait.SpinUntil(() => File.ReadLines(log).Count(line =>
            line.Contains("[failure-v1] task-log-queue.released-analysis-failed ", StringComparison.Ordinal) &&
            line.Contains(correlation, StringComparison.Ordinal)) == 2, TimeSpan.FromSeconds(2)),
            "Both terminal drain and reset must observe later faults.");
        Assert(!File.ReadAllText(log).Contains(privateText, StringComparison.Ordinal), "Raw log or result content leaked into diagnostics.");
    }
    finally { FailureLog.Configure(null); }
}

static async Task TestTaskLogModelShutdown()
{
    var idle = new TaskLogModel.IdleState();
    var timeout = TaskLogModel.IdleState.DelayMs;
    Assert(idle.Remaining(100) < 0, "An unused model must not create an idle timer.");
    idle.Enter();
    idle.Enter();
    Assert(!idle.Leave(100) && idle.Remaining(timeout + 200) < 0, "A busy worker must not expire.");
    Assert(idle.Leave(200) && idle.Remaining(timeout + 199) == 1, "Idle time begins at the last operation.");
    idle.Enter();
    Assert(idle.Remaining(timeout + 200) < 0, "An old callback cannot close a newly active model.");
    Assert(idle.Leave(400) && idle.Remaining(timeout + 200) == 200, "An old callback must honor the new deadline.");
    Assert(idle.Remaining(timeout + 400) == 0, "Expiry requires a complete idle window.");
    var previousStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var unused = new TaskLogModel.Session(previousStop.Task);
    Assert(ReferenceEquals(previousStop.Task, unused.StopAsync()), "Stopping an unused session should not enqueue startup.");

    var starting = new TaskLogModel.Session(previousStop.Task);
    var ready = starting.CheckReadyAsync(CancellationToken.None);
    var stopped = starting.StopAsync();
    Assert(!stopped.IsCompleted, "A new session must still wait for its predecessor to stop.");
    previousStop.SetResult();
    await stopped.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!await ready, "A canceled startup must not start the runtime after the predecessor exits.");
    Assert(!await starting.CheckReadyAsync(CancellationToken.None), "A stopped session must not start again.");
}

static Task TestMaafwProjectionDiagnostics()
{
    using var fixture = new RunnerFixture();
    const string genericId = "77376543abcd";
    const string adapterId = "77376543abce";
    const string secret = "synthetic-private-maafw-detail";
    FailureLog.Configure(fixture.Path);
    try
    {
        var trailingDamage = MaafwDetails.Parse("[details={\"entry\":\"Recovered\"} damaged]", out var readResult, out var parseError);
        Assert(readResult == MaafwDetails.ReadResult.Repaired && parseError is not null && trailingDamage.Entry == "Recovered",
            "unexpected trailing bytes must be reported while preserving the recovered task");
        var projector = new ExternalLogPipeline(ExternalLogViews.Panel, true, null, correlation: genericId);
        var adapter = new ExternalLogPipeline(ExternalLogViews.Panel, null, new MaaEndLogAdapter(), correlation: adapterId);
        foreach (var pipeline in new[] { projector, adapter })
        {
            var rows = new List<ExternalLogLine>();
            void Append(string details)
            {
                var raw = "[2026-10-29 13:17:13.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
                    "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Tasker.Task.Starting] [details=" + details;
                pipeline.Append(ExternalLogFilter.Parse(raw, null, false), raw, null, rows);
            }

            Append("{\"entry\":\"Healthy\"}] [handle=true]");
            Append($"{{\"entry\":\"{secret}-repair\"");
            Append($"{{\"entry\":\"{secret}-repair-again\"");
            Append($"{{\"entry\":\"{secret}-regex\",\"other\":broken}}]");
            Append($"{{\"other\":{secret}}}]");
            Append("{\"entry\":\"ValidAgain\"}]");
            Append("{\"entry\":\"\\uD800\"}]");
            Append("{\"entry\":\"AfterInvalidString\"}]");
            Assert(rows.Any(row => row.Kind == ExternalLogKind.TaskStart && row.Text.Contains(secret + "-repair", StringComparison.Ordinal)),
                "repair must retain the same task projection");
            Assert(rows.Any(row => row.Kind == ExternalLogKind.TaskStart && row.Text.Contains(secret + "-regex", StringComparison.Ordinal)),
                "field fallback must continue to project the recovered task");
            Assert(rows.Any(row => row.Text.Contains("\\uD800", StringComparison.Ordinal)),
                "an exception reading a malformed event string must leave the raw row available");
            Assert(rows.Any(row => row.Kind == ExternalLogKind.TaskStart && row.Text.Contains("AfterInvalidString", StringComparison.Ordinal)),
                "an invalid event must not prevent projection of later healthy events");
            pipeline.EndDiagnostics();
        }

        var journal = Directory.GetFiles(Path.Combine(fixture.Path, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        foreach (var (operation, id) in new[] { ("external-log-projector", genericId), ("external-log-adapter.maaend", adapterId) })
        {
            var details = operation == "external-log-projector" ? operation + ".details" : operation + "-details";
            var project = operation == "external-log-projector" ? operation + ".project" : operation + "-project";
            foreach (var code in new[] { 1, 2, 3 })
                Assert(journal.Any(row => row.Contains($"[failure-v1] {details} ", StringComparison.Ordinal) &&
                    row.Contains($" {id} {code} warning", StringComparison.Ordinal)), $"Missing parse result {code} for {operation}.");
            Assert(journal.Count(row => row.Contains($"[failure-v1] {details} ", StringComparison.Ordinal) &&
                row.Contains($" {id} 1 warning", StringComparison.Ordinal)) == 1, "consecutive repairs should share one first report");
            Assert(journal.Any(row => row.Contains($"[failure-v1] {details}-ended ", StringComparison.Ordinal) &&
                row.Contains($" {id} 1 warning count=2", StringComparison.Ordinal)), "changing the fallback preserves the former repair count");
            Assert(journal.Any(row => row.Contains($"[failure-v1] {details}-recovered ", StringComparison.Ordinal) &&
                row.Contains($" {id} 3 info", StringComparison.Ordinal)), "a valid details object closes the failed interval");
            Assert(journal.Any(row => row.Contains($"[failure-v1] {project} ", StringComparison.Ordinal) &&
                row.Contains($" {id} ", StringComparison.Ordinal)), "each path records the original projection exception");
        }
        Assert(!journal.Any(row => row.Contains(secret, StringComparison.Ordinal)), "event details must stay out of diagnostics");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static Task TestLogLabelResourceFailures()
{
    using var fixture = new RunnerFixture();
    var project = Directory.CreateDirectory(Path.Combine(fixture.Path, "synthetic-private-project")).FullName;
    var tasks = Directory.CreateDirectory(Path.Combine(project, "tasks")).FullName;
    var pipeline = Directory.CreateDirectory(Path.Combine(project, "resource", "pipeline")).FullName;
    File.WriteAllText(Path.Combine(project, "interface.json"), """{"import":["tasks/synthetic-private-missing.json"]}""");
    File.WriteAllText(Path.Combine(tasks, "broken.json"), "{\"task\":[\"synthetic-private-incomplete");
    File.WriteAllText(Path.Combine(tasks, "valid.json"), """
        { "task": [ { "entry": "VisitEntry", "label": "访问好友", }, ], } // accepted comment
        """);
    File.WriteAllText(Path.Combine(pipeline, "invalid.json"), "[]");

    FailureLog.Configure(fixture.Path, fixture.Path);
    try
    {
        var labels = LogLabelStore.Get(project);
        Assert(labels.Resolve("VisitEntry") == "访问好友", "A bad import and bad task file do not discard valid labels.");
        Assert(ReferenceEquals(labels, LogLabelStore.Get(project)), "An unchanged project uses the existing label cache.");

        var rows = Directory.GetFiles(Path.Combine(fixture.Path, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        var events = rows.Where(row => row.Contains("[failure-v1] log-label.", StringComparison.Ordinal)).ToArray();
        Assert(events.Length == 3, "Expected a missing import, one invalid task file and one invalid pipeline file.");
        foreach (var stage in new[] { "read-import", "invalid-task", "invalid-pipeline" })
        {
            Assert(events.Any(row => row.Contains($"[failure-v1] log-label.{stage} ", StringComparison.Ordinal)), $"Missing label event {stage}.");
        }
        Assert(events.Select(row => row.Split(' ')[6]).Distinct().Count() == 1, "Resource failures share the same load ID.");
        Assert(!rows.Any(row => row.Contains("synthetic-private-", StringComparison.Ordinal)), "Resource paths and JSON fragments stay out of diagnostics.");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static Task TestUpdatePackageCleanup()
{
    using var fixture = new RunnerFixture();
    var directory = Directory.CreateDirectory(Path.Combine(fixture.Path, "updates")).FullName;
    var installer = Path.Combine(directory, "synthetic-private-setup.exe");
    var outside = Path.Combine(fixture.Path, "outside-setup.exe");
    var marker = Path.Combine(directory, UpdatePackageCleanup.MarkerFileName);
    File.WriteAllText(installer, "setup fixture");
    File.WriteAllText(outside, "outside the update directory");

    FailureLog.Configure(fixture.LogDir, fixture.LogDir);
    try
    {
        const string installId = "26106ac9fe61";
        File.WriteAllText(marker, "{bad marker");
        Assert(UpdatePackageCleanup.RunPendingCleanup(directory) == (0, 0), "A damaged marker is not interpreted as cleanup instructions.");
        UpdatePackageCleanup.MarkPendingDeletion(directory, installer);
        Assert(File.ReadAllText(marker) == "{bad marker", "A later install attempt preserves the unreadable marker.");

        File.WriteAllText(marker, System.Text.Json.JsonSerializer.Serialize(new { Paths = new[] { installer, outside } }));
        UpdatePackageCleanup.MarkPendingDeletion(directory, installer, installId);
        var encodedMarker = File.ReadAllText(marker);
        Assert(encodedMarker.Contains(installId, StringComparison.Ordinal), "the install diagnosis ID is persisted alongside the legacy path list");
        using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            UpdatePackageCleanup.MarkPendingDeletion(directory, installer, "e2466a606f89");
            Assert(File.ReadAllText(marker) == encodedMarker, "a failed marker replacement preserves the previous diagnosis ID");
            Assert(!Directory.EnumerateFiles(directory, "*.tmp").Any(), "failed marker publication removes its temporary file");
        }
        using (File.Open(installer, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert(UpdatePackageCleanup.RunPendingCleanup(directory) == (0, 1), "A package held open without delete sharing remains pending.");
            Assert(File.Exists(installer) && File.Exists(outside), "Cleanup preserves the locked package and does not follow an external path.");
            Assert(File.ReadAllText(marker).Contains(installId, StringComparison.Ordinal), "a pending cleanup retry keeps its install diagnosis ID");
        }
        Assert(UpdatePackageCleanup.RunPendingCleanup(directory) == (1, 0), "Cleanup retries the package once released.");
        Assert(!File.Exists(installer) && !File.Exists(marker) && File.Exists(outside), "Only the intended package and consumed marker were deleted.");

        var journal = string.Join('\n', Directory.GetFiles(Path.Combine(fixture.LogDir, "failures"), "failures-*.log").SelectMany(File.ReadAllLines));
        foreach (var stage in new[] { "read-marker", "write-marker", "delete-package", "invalid-entries" })
            Assert(journal.Contains($"[failure-v1] update.cleanup-{stage} ", StringComparison.Ordinal), $"Missing cleanup event {stage}.");
        Assert(journal.Split('\n').Any(line => line.Contains("update.cleanup-delete-package ") && line.Contains($" {installId} ")),
            "the failed retry can be traced back to installation");
        Assert(journal.Split('\n').Any(line => line.Contains("update.cleanup-package-processed ") && line.Contains($" {installId} ")),
            "the later successful retry uses the same install ID");
        Assert(journal.Contains("update.cleanup-marker.publish-json"), "blocked marker replacement keeps its original failure stage");
        Assert(!journal.Contains("synthetic-private-setup", StringComparison.Ordinal), "Cleanup diagnostics omit local package paths.");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static async Task TestUpdateCleanupRetry()
{
    using var fixture = new RunnerFixture();
    var directory = Directory.CreateDirectory(Path.Combine(fixture.Path, "update packages")).FullName;
    var installer = Path.Combine(directory, "current-setup.exe");
    var other = Path.Combine(directory, "other-setup.exe");
    var marker = Path.Combine(directory, UpdatePackageCleanup.MarkerFileName);
    const string transientId = "672d31a879f0", deniedId = "f93ad5182c71", newerId = "54c7c2347f02";
    FailureLog.Configure(fixture.LogDir, fixture.LogDir);
    try
    {
        File.WriteAllText(installer, "current");
        File.WriteAllText(other, "previous");
        UpdatePackageCleanup.MarkPendingDeletion(directory, other);
        UpdatePackageCleanup.MarkPendingDeletion(directory, installer, transientId);
        using (var held = File.Open(installer, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = await UpdatePackageCleanup.RunPendingCleanupAsync(directory, wait =>
            {
                Assert(wait == TimeSpan.FromSeconds(1) && !File.Exists(other), "Clean available files before waiting.");
                held.Dispose();
                return Task.CompletedTask;
            });
            Assert(result == (2, 0) && !File.Exists(installer) && !File.Exists(marker),
                "The same startup consumes both packages exactly once after the installer exits.");
        }

        File.WriteAllText(installer, "denied");
        UpdatePackageCleanup.MarkPendingDeletion(directory, installer, deniedId);
        File.SetAttributes(installer, FileAttributes.ReadOnly);
        try
        {
            var waits = new List<double>();
            var result = await UpdatePackageCleanup.RunPendingCleanupAsync(directory, wait =>
            {
                waits.Add(wait.TotalSeconds);
                return Task.CompletedTask;
            });
            Assert(result == (0, 1) && waits.SequenceEqual(new[] { 1d, 2d, 4d }) && File.Exists(installer)
                && File.ReadAllText(marker).Contains(deniedId), "Access denied must stop retrying and retain the original ID.");
        }
        finally { File.SetAttributes(installer, FileAttributes.Normal); }

        using (var held = File.Open(installer, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = await UpdatePackageCleanup.RunPendingCleanupAsync(directory, async _ =>
            {
                held.Dispose();
                await Task.Run(() =>
                {
                    UpdatePackageCleanup.MarkPendingDeletion(directory, installer, newerId);
                    File.WriteAllText(other, "new");
                    UpdatePackageCleanup.MarkPendingDeletion(directory, other);
                }).WaitAsync(TimeSpan.FromSeconds(5));
            });
            Assert(result == (0, 2) && File.Exists(installer) && File.Exists(other) && File.ReadAllText(marker).Contains(newerId),
                "Delayed cleanup must not take over newly registered paths or a later installation of the same path.");
        }

        using (var held = File.Open(installer, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = await UpdatePackageCleanup.RunPendingCleanupAsync(directory, _ =>
            {
                held.Dispose();
                File.WriteAllText(installer, "replacement");
                File.SetLastWriteTimeUtc(installer, DateTime.UtcNow.AddMinutes(-5));
                return Task.CompletedTask;
            });
            Assert(result == (1, 0) && !File.Exists(marker) && UpdatePackageCleanup.RunPendingCleanup(directory) == (0, 0)
                && File.ReadAllText(installer) == "replacement", "Retire the old marker without deleting the replacement on either startup.");
        }

        var lines = Directory.GetFiles(Path.Combine(fixture.LogDir, "failures"), "failures-*.log").SelectMany(File.ReadAllLines).ToArray();
        Assert(lines.Any(line => line.Contains("update.cleanup-retry-scheduled ") && line.Contains($" {transientId} "))
            && !lines.Any(line => line.Contains("update.cleanup-delete-package ") && line.Contains($" {transientId} ")),
            "A transient sharing failure is diagnostic, not a final cleanup warning.");
        Assert(lines.Count(line => line.Contains("update.cleanup-delete-package ") && line.Contains($" {deniedId} ")) == 1,
            "Only the exhausted attempt reports access denied.");
    }
    finally { FailureLog.Configure(null); }
}

static Task TestStatsHistoryRecovery()
{
    using var fixture = new RunnerFixture();
    var stats = new RuntimeStatsManager(fixture.StatsDir);
    const string refresh = "27aeb423f77b";
    const string save = "cfcf830f9e0f";
    const string damaged = "{\"synthetic-private-task\":";
    File.WriteAllText(stats.HistoryPath, damaged);
    stats.AddRecord("existing", 7, "完成", "等待完成");

    FailureLog.Configure(fixture.LogDir, fixture.LogDir);
    try
    {
        Assert(stats.LoadHistory(refresh).Count == 0, "The statistics view can fall back when the history is unreadable.");
        try
        {
            stats.SaveSession(save);
            throw new InvalidOperationException("Saving accepted unreadable history as an empty history.");
        }
        catch (System.Text.Json.JsonException) { }
        Assert(File.ReadAllText(stats.HistoryPath) == damaged, "The original history must remain available for recovery.");
        Assert(File.Exists(Path.Combine(stats.StatsDir, $"session_{stats.SessionId}.json")), "The current run remains in the timeline archive.");

        const string overflow = """{"existing":{"Count":2147483647,"TotalSeconds":20}}""";
        File.WriteAllText(stats.HistoryPath, overflow);
        try
        {
            stats.SaveSession(save);
            throw new InvalidOperationException("Saving accepted overflow in the runtime history.");
        }
        catch (OverflowException) { }
        Assert(File.ReadAllText(stats.HistoryPath) == overflow, "An overflowing merge must preserve the original history.");

        File.WriteAllText(stats.HistoryPath, """{"existing":{"Count":2,"TotalSeconds":20}}""");
        if (OperatingSystem.IsWindows())
        {
            var sessionCsv = Path.Combine(stats.StatsDir, $"session_{stats.SessionId}.csv");
            using (File.Open(sessionCsv, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try
                {
                    stats.SaveSession(save);
                    throw new InvalidOperationException("Saving accepted a locked session CSV.");
                }
                catch (IOException) { }
            }
            Assert(stats.LoadHistory(refresh)["existing"].Count == 2, "A failed CSV write must precede the history merge.");

            File.WriteAllText(stats.SummaryPath, "prior summary");
            using (File.Open(stats.SummaryPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try
                {
                    stats.SaveSession(save);
                    throw new InvalidOperationException("Saving accepted a locked statistics summary.");
                }
                catch (IOException) { }
            }
            Assert(File.ReadAllText(stats.SummaryPath) == "prior summary", "The locked summary retains its contents.");
        }
        else stats.SaveSession(save);
        var history = stats.LoadHistory();
        Assert(history["existing"] is { Count: 3, TotalSeconds: 27 }, "The repaired history includes the current run once.");

        var rows = Directory.GetFiles(Path.Combine(fixture.LogDir, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        Assert(rows.Any(row => row.Contains("[failure-v1] runtime-stats.read-history ") && row.Contains($" {refresh} ")),
            "The failed view read retains its refresh identifier.");
        Assert(rows.Any(row => row.Contains("[failure-v1] runtime-stats.read-history-for-update ") && row.Contains($" {save} ")),
            "The aborted history read retains its script run identifier.");
        Assert(rows.Any(row => row.Contains("[failure-v1] runtime-stats.merge-history ") && row.Contains($" {save} ") &&
            row.Contains("hresult=0x80131516 count=1")), "The overflowing merge records its phase and record count.");
        if (OperatingSystem.IsWindows())
            foreach (var stage in new[] { "write-session-csv", "write-summary" })
                Assert(rows.Any(row => row.Contains($"[failure-v1] runtime-stats.{stage} ") && row.Contains($" {save} ") &&
                    row.Contains("hresult=0x80070020 count=1")), $"The locked statistics file logs {stage} and the original sharing error.");
        Assert(!rows.Any(row => row.Contains("synthetic-private-task", StringComparison.Ordinal)), "History contents are excluded from diagnostics.");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static async Task TestTaskLogScreenshotContext()
{
    const string node = "[2026-12-10 15:54:49.279][INF][Px1][Tx2][EventDispatcher.hpp] " +
        "!!!OnEventNotify!!! [msg=Node.PipelineNode.Starting] [details=";
    // The archive can end mid-JSON or carry a focus keyed to another callback.
    var focus = node + "{\"focus\":{\"Node.Recognition.Succeeded\":\"$task.trade.sold_out\"},\"name\":\"TradeSelect\u2026";
    var labels = LogLabelMap.Build("{}", null,
        new[] { "{\"task.trade.sold_out\":\"<span>当前货品已售罄，继续尝试下一货品</span>\"}" },
        new[] { "{\"TradeSelect\":{\"desc\":\"按优先级选择下一件货品\"}}" });
    Assert(TaskLogPanel.DescribeMaafwScreenshotLine(focus, labels) == "当前货品已售罄，继续尝试下一货品",
        "A readable focus was lost from an archived excerpt without a task start");
    Assert(TaskLogPanel.DescribeMaafwScreenshotLine(node + "{\"name\":\"TradeSelect\",\"focus\":null}]", labels) ==
        "▸ 按优先级选择下一件货品", "A known step without focus was lost");
    Assert(TaskLogPanel.DescribeMaafwScreenshotLine(node + "{\"name\":\"UnmappedNode\"}]", labels) is null,
        "An internal node identifier leaked into the screenshot excerpt");

    const string error = "[2026-12-10 15:54:43.502][ERR][Px1][Tx2][ActionHelper.cpp] " +
        "failed to get target rect for wait_freezes [noti_ctx.name=TradeSelect]";
    Assert(TaskLogPanel.DescribeMaafwScreenshotLine(error, labels) == "⚠ 等待界面稳定时，未能定位目标区域",
        "The screenshot trigger was lost or misrepresented as a task failure");
    Assert(TaskLogPanel.DescribeMaafwScreenshotLine(error.Replace("[ERR]", "[DBG]"), labels) is null,
        "A debug line should not be displayed as an error");

    var panel = new TaskLogPanel((_, _, _) => Task.FromResult<int?>(0));
    var notice = new ExternalLogLine
    {
        Kind = ExternalLogKind.Notice, Compact = true, Raw = focus,
        Text = "<span>当前货品已售罄，继续尝试下一货品</span>",
    };
    var output = await panel.Prepare(notice, "MaaEnd");
    Assert(output.Text == "当前货品已售罄，继续尝试下一货品", "The GPU model vetoed the project's task message");
}

/// <summary>
/// 客户端模式的归一化与路由：
///  · 三种旧值原样保留（mstsc / embedded / mstscax），不能被新值挤掉；
///  · 纹理模式必须归到 mstscax 家族（连接/宿主/锁定共用），但呈现判断只认它自己；
///  · direct_gpu 使用嵌入式渲染表面，并保留独立的模式值。
///  · 配置往返（含落盘 JSON）保留 mstscax_capture 和 direct_gpu。
/// </summary>
static void TestClientModes()
{
    AssertMode(ClientModes.Normalize("mstsc") == ClientModes.Mstsc, "mstsc 应原样保留");
    AssertMode(ClientModes.Normalize("embedded") == ClientModes.Embedded, "embedded 应原样保留");
    AssertMode(ClientModes.Normalize("mstscax") == ClientModes.Mstscax, "mstscax 应原样保留");
    AssertMode(ClientModes.Normalize("mstscax_capture") == ClientModes.MstscaxCapture, "纹理模式值应被识别");
    AssertMode(ClientModes.Normalize(" MSTSCAX-CAPTURE ") == ClientModes.MstscaxCapture, "兼容写法应收敛");
    AssertMode(ClientModes.Normalize("") == ClientModes.Mstsc, "空值仍回退 mstsc");
    AssertMode(ClientModes.Normalize("bogus") == ClientModes.Mstsc, "非法值仍回退 mstsc");

    AssertMode(ClientModes.UsesMstscax(ClientModes.Mstscax), "mstscax 属于 ActiveX 家族");
    AssertMode(ClientModes.UsesMstscax(ClientModes.MstscaxCapture), "纹理模式属于 ActiveX 家族");
    AssertMode(!ClientModes.UsesMstscax(ClientModes.Mstsc), "mstsc 不属于 ActiveX 家族");
    AssertMode(!ClientModes.UsesMstscax(ClientModes.Embedded), "embedded 不属于 ActiveX 家族");

    AssertMode(ClientModes.IsCaptureTexture(ClientModes.MstscaxCapture), "只有纹理模式是捕获呈现");
    AssertMode(!ClientModes.IsCaptureTexture(ClientModes.Mstscax), "原生 mstscax 不是捕获呈现");

    AssertMode(ClientModes.Normalize("direct_gpu") == ClientModes.DirectGpu, "direct_gpu 应原样保留");
    AssertMode(ClientModes.IsDirectGpu(ClientModes.DirectGpu), "direct_gpu 应启用 GPU 共享纹理呈现");
    AssertMode(!ClientModes.IsDirectGpu(ClientModes.Embedded), "embedded 不应启用 GPU 共享纹理呈现");
    AssertMode(ClientModes.UsesEmbeddedSurface(ClientModes.DirectGpu), "direct_gpu 应使用嵌入式渲染表面");
    AssertMode(!ClientModes.UsesMstscax(ClientModes.DirectGpu), "direct_gpu 不属于 ActiveX 家族");

    string[] expectedModes =
    [
        ClientModes.Mstsc,
        ClientModes.Embedded,
        ClientModes.Mstscax,
        ClientModes.MstscaxCapture,
        ClientModes.DirectGpu,
    ];
    AssertMode(ClientModes.Items.Count == expectedModes.Length,
        $"下拉项应为 {expectedModes.Length} 个，实际 {ClientModes.Items.Count}");
    AssertMode(ClientModes.Items.Select(item => item.Key).ToHashSet().SetEquals(expectedModes),
        "下拉项应包含全部客户端模式，且 key 不应重复");

    foreach (var mode in new[] { ClientModes.MstscaxCapture, ClientModes.DirectGpu })
    {
        var config = new RdpConfig { ClientMode = mode };
        config.Sanitize();
        AssertMode(config.ClientMode == mode, $"Sanitize 不应改写 {mode}");

        var json = System.Text.Json.JsonSerializer.Serialize(config);
        var back = System.Text.Json.JsonSerializer.Deserialize<RdpConfig>(json);
        AssertMode(back is not null && back.ClientMode == mode, $"配置往返不应丢失 {mode}");
    }
}

static void TestTaskConfigClone()
{
    var source = new TaskConfig { Name = "source" };
    source.Subtasks.Add(new SubtaskConfig { Name = "child" });

    var sourceNotifications = 0;
    source.PropertyChanged += (_, _) => sourceNotifications++;

    var clone = source.Clone();
    Equal(0, sourceNotifications, "clone does not notify listeners attached to the source");
    Assert(!ReferenceEquals(source.Subtasks, clone.Subtasks), "clone owns an independent subtask list");
    Assert(!ReferenceEquals(source.Subtasks[0], clone.Subtasks[0]), "clone owns an independent subtask object");

    clone.Name = "clone";
    clone.Subtasks[0].Name = "clone child";
    Equal(0, sourceNotifications, "editing the clone does not notify source listeners");
    Equal("child", source.Subtasks[0].Name, "editing the cloned subtask leaves source data unchanged");

    source.Name = "updated source";
    Assert(sourceNotifications > 0, "source listeners remain attached to the source");
}

static void AssertMode(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void TestCatalogTaskPlanning()
{
    var pending = new TaskConfig { Name = "BetterGI", ScriptProjectId = "bgi", Order = 1, ChannelId = "remote" };
    var json = System.Text.Json.JsonSerializer.Serialize(pending);
    var task = System.Text.Json.JsonSerializer.Deserialize<TaskConfig>(json)!;
    Equal("bgi", task.ScriptProjectId!, "selected project persists without a path");
    Equal("待配置", task.BadgeText, "pending task is labeled in the queue");
    var legacy = System.Text.Json.JsonSerializer.Deserialize<TaskConfig>("{}");
    Assert(legacy is { IsPendingScriptSetup: false }, "legacy tasks retain their previous behavior");

    var channel = new RdpChannel { Id = "remote", User = "tester", Enabled = true };
    var finish = TaskConfig.CreateFinish(channel.Id, 2);
    var tasks = new[] { task, finish };
    var pendingPlan = RdpChannelPlanner.Plan(tasks, new[] { channel }, rdpEnabled: true);
    Equal(0, pendingPlan.ToLaunch.Count, "a pending task and finish alone do not start the channel");
    Assert(pendingPlan.Skipped.Single().Tasks.SequenceEqual(tasks), "pending task and finish appear in the skip report");
    Equal(2, pendingPlan.EnabledTaskCount, "skipped finish still counts as enabled");
    Equal(0, RdpChannelPlanner.Plan(tasks, null, rdpEnabled: false).LocalTasks.Count,
        "pending and finish alone do not run in local mode");

    task.ScriptPath = @"C:\Scripts\BetterGI.exe";
    var readyPlan = RdpChannelPlanner.Plan(tasks, new[] { channel }, rdpEnabled: true);
    Assert(readyPlan.ToLaunch.Single().Tasks.SequenceEqual(tasks), "binding the entry restores queue order and finish");

    var legacyFinish = new TaskConfig
    {
        Name = "旧收尾",
        Enabled = false,
        TaskKind = TaskKinds.Finish,
        MasPlugin = "legacy-plugin",
        ChannelId = channel.Id,
    };
    var legacyFinishPlan = RdpChannelPlanner.Plan(new[] { legacyFinish }, new[] { channel }, rdpEnabled: true);
    Assert(legacyFinishPlan.ToLaunch.Single().Tasks.SequenceEqual(new[] { legacyFinish }),
        "unsanitized disabled finish legacy task still reaches the preflight plan");
    Assert(RdpChannelPlanner.Plan(new[] { legacyFinish }, null, rdpEnabled: false)
            .LocalTasks.SequenceEqual(new[] { legacyFinish }),
        "unsanitized disabled finish legacy task still reaches local execution");
}

static async Task TestScriptPreparationBoundary()
{
    using var fixture = new RunnerFixture();
    var task = new TaskConfig { Enabled = true, TaskKind = TaskKinds.Script, Order = 1,
        Name = "prepare-only", ScriptPath = Path.Combine(fixture.Path, "missing.cmd") };
    var prepared = 0;
    var launched = 0;
    var completed = 0;
    var runner = new ScriptRunner(new[] { task }, false, 0, new FileLogger(fixture.LogDir),
        new RuntimeStatsManager(fixture.StatsDir), false)
    {
        PrepareScript = (_, _, _) =>
        {
            Interlocked.Increment(ref prepared);
            return new(Yomori.Services.Scripting.ScriptLaunchService.PreparationStatus.ScriptNotFound);
        },
        StartScript = (_, _, _, _) =>
        {
            Interlocked.Increment(ref launched);
            throw new InvalidOperationException("unexpected process launch");
        },
    };
    runner.TaskCompleted += (_, _) => Interlocked.Increment(ref completed);
    await runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
    Assert(prepared == 1 && launched == 0 && completed == 1, "preparation failure must settle once without launching");
}

static async Task TestLegacyMasRunnerCompatibility()
{
    using var fixture = new RunnerFixture();
    var enabledLegacy = new TaskConfig
    {
        Name = "旧插件脚本",
        Enabled = true,
        MasPlugin = "legacy-plugin",
        MasCommunityHash = "legacy-community-hash",
        MasProfileJson = "legacy-ciphertext",
        ScriptPath = Path.Combine(fixture.Path, "legacy.cmd"),
        Order = 1,
    };
    var disabledFinishLegacy = new TaskConfig
    {
        Name = "停用态收尾旧插件",
        Enabled = false,
        TaskKind = TaskKinds.Finish,
        MasPlugin = "legacy-plugin-finish",
        MasProfileJson = "legacy-ciphertext-finish",
        Order = 2,
    };
    var ordinaryWait = new TaskConfig
    {
        Name = "普通等待",
        Enabled = true,
        TaskKind = TaskKinds.Wait,
        WaitSeconds = 0,
        Order = 3,
    };
    var runner = fixture.CreateRunner(new[] { enabledLegacy, disabledFinishLegacy, ordinaryWait });
    var completed = new List<TaskCompletedInfo>();
    var finishedCount = 0;
    runner.TaskCompleted += (_, info) =>
    {
        lock (completed) completed.Add(info);
    };
    runner.Finished += (_, _) => Interlocked.Increment(ref finishedCount);

    await runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));

    Assert(finishedCount == 1, "runner settles the batch once");
    Assert(runner.CompletionReason == ScriptRunner.EndReason.Failed, "Legacy task errors are not user stops");
    List<TaskCompletedInfo> snapshot;
    lock (completed) snapshot = completed.ToList();
    Equal(3, snapshot.Count, "runner reports each effective task once");
    var firstLegacy = snapshot.Where(info => info.Name == enabledLegacy.Name).ToList();
    Equal(1, firstLegacy.Count, "enabled legacy task completes once");
    Assert(firstLegacy[0].IsAbnormal &&
           firstLegacy[0].Status == TaskCompatibilityGuard.ReasonFor(enabledLegacy),
        "enabled legacy task fails with the shared compatibility reason");
    var finishLegacy = snapshot.Where(info => info.Name == disabledFinishLegacy.Name).ToList();
    Equal(1, finishLegacy.Count, "disabled finish legacy task is not silently skipped");
    Assert(finishLegacy[0].IsAbnormal &&
           finishLegacy[0].Status == TaskCompatibilityGuard.ReasonFor(disabledFinishLegacy),
        "disabled finish legacy task fails with the shared compatibility reason");
    var wait = snapshot.Where(info => info.Name == ordinaryWait.Name).ToList();
    Equal(1, wait.Count, "ordinary task completes once");
    Assert(!wait[0].IsAbnormal, "ordinary task continues after legacy task failures");
    Assert(enabledLegacy.MasPlugin == "legacy-plugin" && enabledLegacy.MasProfileJson == "legacy-ciphertext" &&
           disabledFinishLegacy.MasPlugin == "legacy-plugin-finish" &&
           disabledFinishLegacy.MasProfileJson == "legacy-ciphertext-finish" &&
           !disabledFinishLegacy.Enabled && disabledFinishLegacy.TaskKind == TaskKinds.Finish,
        "runner compatibility rejection leaves legacy task fields and enabled state untouched");
}

static async Task TestRunAsyncIsIdempotent()
{
    using var fixture = new RunnerFixture();
    var runner = fixture.CreateRunner(Array.Empty<TaskConfig>());
    var first = runner.RunAsync();
    var second = runner.RunAsync();
    Assert(ReferenceEquals(first, second), "concurrent RunAsync calls return the same Task instance");
    await first.WaitAsync(TimeSpan.FromSeconds(5));
}

static async Task TestLegacyConcurrentGroupSequential()
{
    using var fixture = new RunnerFixture();
    var tasks = Enumerable.Range(0, 2).Select(index => new TaskConfig
    {
        Name = $"legacy-group-{index}",
        Order = index + 1,
        ScriptPath = Path.Combine(fixture.Path, $"missing-{index}.cmd"),
        ConcurrentGroup = "legacy-group",
        ConcurrentPolicy = ConcurrentPolicies.WaitFirst,
    }).ToArray();
    var completed = 0;
    var runner = fixture.CreateRunner(tasks);
    runner.TaskCompleted += (_, _) => Interlocked.Increment(ref completed);

    await runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
    Equal(2, completed, "legacy concurrent_group is ignored: every task still finishes sequentially");
}

static async Task TestTaskCompletedExceptionReleasesSlots()
{
    using var fixture = new RunnerFixture();
    var tasks = MakeInvalidConcurrentTasks(fixture.Path, 17, "throwing-events");
    var runner = fixture.CreateRunner(tasks);
    runner.TaskCompleted += (_, _) => throw new InvalidOperationException("test event failure");

    await runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));

    // A second full batch proves worker finally blocks returned every acquired slot.
    var followUp = fixture.CreateRunner(MakeInvalidConcurrentTasks(fixture.Path, 17, "after-throw"));
    await followUp.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
}

static async Task TestDelayedEnterCancellation()
{
    using var fixture = new RunnerFixture();
    var runner = fixture.CreateRunner(Array.Empty<TaskConfig>());
    var method = typeof(ScriptRunner).GetMethod("SchedulePressEnterAsync", BindingFlags.Instance | BindingFlags.NonPublic);
    Assert(method is not null, "delayed Enter scheduler exists");

    var started = Stopwatch.StartNew();
    var scheduled = (Task?)method!.Invoke(runner, new object[] { 30, "cancelled-enter", new ScriptRunner.TaskCleanup() });
    Assert(scheduled is not null, "delayed Enter returns an awaitable task");
    Assert(!scheduled!.IsCompleted, "delayed Enter remains pending before its delay expires");
    Assert(started.Elapsed < TimeSpan.FromSeconds(1), "scheduling delayed Enter returns promptly");

    runner.RequestStop();
    await scheduled.WaitAsync(TimeSpan.FromSeconds(2));
}

static async Task TestTaskSlotCapAndStopReturn()
{
    using var fixture = new RunnerFixture();
    var runner = fixture.CreateRunner(Array.Empty<TaskConfig>());
    var slotsField = typeof(ScriptRunner).GetField("s_taskThreadSlots", BindingFlags.Static | BindingFlags.NonPublic);
    var waitMethod = typeof(ScriptRunner).GetMethod("WaitForTaskThreadSlot", BindingFlags.Instance | BindingFlags.NonPublic);
    Assert(slotsField is not null && waitMethod is not null, "runner exposes its real slot wait path for this memory check");
    var slots = (SemaphoreSlim)slotsField!.GetValue(null)!;

    for (var i = 0; i < AppConfig.MaxActiveTaskThreads; i++)
    {
        var acquired = (bool)waitMethod!.Invoke(runner, null)!;
        Assert(acquired, $"slot {i + 1} can be acquired");
    }
    Equal(0, slots.CurrentCount, "cap16 means no seventeenth slot is available");

    var waiter = Task.Run(() => (bool)waitMethod!.Invoke(runner, null)!);
    await Task.Delay(150);
    Assert(!waiter.IsCompleted, "the seventeenth slot waits instead of exceeding cap16");

    runner.RequestStop();
    slots.Release();
    var returned = await waiter.WaitAsync(TimeSpan.FromSeconds(2));
    Assert(!returned, "a slot acquired after stop is immediately returned and rejected");
    Equal(1, slots.CurrentCount, "stop path returned the slot it had just acquired");

    slots.Release(AppConfig.MaxActiveTaskThreads - 1);
    Equal(AppConfig.MaxActiveTaskThreads, slots.CurrentCount, "all manually held slots are restored for fixture cleanup");
}

static TaskConfig[] MakeInvalidConcurrentTasks(string root, int count, string group)
{
    return Enumerable.Range(0, count).Select(index => new TaskConfig
    {
        Name = $"{group}-{index}",
        Order = index + 1,
        ScriptPath = Path.Combine(root, $"missing-{group}-{index}.cmd"),
        ConcurrentGroup = group,
        ConcurrentPolicy = ConcurrentPolicies.WaitAll,
    }).ToArray();
}

static async Task TestSubtaskTiming(int parentSeconds, bool duringParentWait)
{
    using var fixture = new RunnerFixture();
    var child = Path.Combine(fixture.Path, "child.cmd");
    var marker = Path.Combine(fixture.Path, "ran.txt");
    File.WriteAllText(child, "@echo off\r\necho ran>ran.txt\r\n");
    var parent = new TaskConfig { Name = "parent", TaskKind = TaskKinds.Wait, WaitSeconds = parentSeconds };
    parent.Subtasks.Add(new SubtaskConfig { Name = "child", Kind = SubtaskConfig.ScriptKind, ScriptPath = child, DelaySeconds = 1 });
    var runner = fixture.CreateRunner(new[] { parent });
    const int waiting = 1, waitEnded = 2;
    var waitPhase = 0;
    var phaseAtChildStart = 0;
    const string childStart = "[子任务] parent / child 开始（父任务已运行 ";
    const string elapsedSuffix = " 秒）。";
    var started = new Stopwatch();
    TimeSpan? childAt = null;
    var reportedSeconds = 0d;
    var childFinished = false;
    var completions = 0;
    var completedAfterJoin = false;
    runner.TaskStarted += (_, _) => started.Start();
    runner.Logged += (_, line) =>
    {
        var offset = line.IndexOf(childStart, StringComparison.Ordinal);
        if (line.Contains($"[等待] 等待 {parentSeconds} 秒。", StringComparison.Ordinal))
            Volatile.Write(ref waitPhase, waiting);
        else if (line.Contains(parentSeconds == 0 ? "[等待] 时长为 0，不等待。" : "[等待] 等待结束，用时 ", StringComparison.Ordinal))
            Volatile.Write(ref waitPhase, waitEnded);
        else if (offset >= 0 && line.EndsWith(elapsedSuffix, StringComparison.Ordinal))
        {
            phaseAtChildStart = Volatile.Read(ref waitPhase);
            childAt = started.Elapsed;
            // TaskStarted 早于任务槽和进程快照，日志中的 F1 秒数才来自调度子任务的计时器。
            double.TryParse(line[(offset + childStart.Length)..^elapsedSuffix.Length], out reportedSeconds);
        }
        else if (line.Contains("[子任务] parent / child 已完成。", StringComparison.Ordinal))
            Volatile.Write(ref childFinished, true);
    };
    runner.TaskCompleted += (_, info) =>
    {
        Interlocked.Increment(ref completions);
        completedAfterJoin = info.Name == parent.DisplayName && !info.IsAbnormal &&
            Volatile.Read(ref waitPhase) == waitEnded && Volatile.Read(ref childFinished) && ScriptRunner.LiveTaskWorkers == 0;
    };
    await runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
    Assert(File.Exists(marker), "child script created its marker before the run returned");
    Assert(childAt >= TimeSpan.FromSeconds(0.95), "child respected its delay from parent start");
    Assert(reportedSeconds >= 1.0, "the parent clock reached the one-second child deadline");
    Equal(duringParentWait ? waiting : waitEnded, phaseAtChildStart, "child starts in the expected parent wait phase");
    Equal(1, completions, "parent completed exactly once");
    Assert(completedAfterJoin, "parent completed successfully after both the wait and the child worker finished");
}

static async Task TestSubtaskCancellation()
{
    using var fixture = new RunnerFixture();
    var parent = new TaskConfig
    {
        Name = "Cancellation parent", TaskKind = TaskKinds.Wait, WaitSeconds = 0, CloseGameOnScriptExit = false,
    };
    var child = new SubtaskConfig
    {
        Name = "Delayed child", Kind = SubtaskConfig.ScriptKind, DelaySeconds = 30,
        ScriptPath = Path.Combine(fixture.Path, "cancel child.cmd"),
    };
    parent.Subtasks.Add(child);

    // RequestStop 会按整轮配置清理，连等待任务的名称也可能成为模糊匹配的进程名。
    Assert(parent.IsWaitTask && !parent.CloseGameOnScriptExit && string.IsNullOrWhiteSpace(parent.ScriptPath) &&
        string.IsNullOrWhiteSpace(parent.LauncherProcess) && string.IsNullOrWhiteSpace(parent.WaitProcessName) &&
        string.IsNullOrWhiteSpace(parent.MainProcess) && string.IsNullOrWhiteSpace(parent.GameProcess) &&
        parent.ProcessKeywords.Count == 0, "the wait task must not target any process");
    Assert(parent.WindowKeywords.Count == 0 && string.IsNullOrWhiteSpace(parent.WindowProcessKeyword),
        "the wait task must not target any window");
    Assert(!ProcessHelper.LooksLikeImageName(parent.Name) && !ProcessHelper.LooksLikeImageName(parent.DisplayName) &&
        !string.IsNullOrWhiteSpace(child.Name) && !ProcessHelper.LooksLikeImageName(child.Name),
        "cancellation labels must not double as process names");
    Assert(child.Kind == SubtaskConfig.ScriptKind && string.IsNullOrWhiteSpace(child.Args) &&
        Path.GetExtension(child.ScriptPath).Equals(".cmd", StringComparison.OrdinalIgnoreCase) &&
        !ProcessHelper.LooksLikeImageName(Path.GetFileName(child.ScriptPath)) &&
        !ProcessHelper.LooksLikeImageName(Path.GetFileNameWithoutExtension(child.ScriptPath)),
        "the delayed script must be a batch file without an image-like name");
    var buildPlan = typeof(ScriptRunner).GetMethod("BuildCleanupPlan", BindingFlags.Static | BindingFlags.NonPublic);
    Assert(buildPlan?.Invoke(null, new object?[] { parent, null }) is List<(string, List<string>)> { Count: 0 },
        "the runner must derive an empty stop cleanup plan before this test can run");

    File.WriteAllText(child.ScriptPath, "@echo off\r\necho ran>cancel-ran.txt\r\n");
    var cancellationLog = $"[子任务] {parent.DisplayName} / {child.Name} 已取消。";
    const string id = "bf93426061b7";
    var runner = fixture.CreateRunner(new[] { parent }, id);
    var waitEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var childYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    // 0 秒日志仅证明 Task.Run 已登记。此用例只派发一个子任务，首次让出执行权的地方是 30 秒延迟。
    // 标记随 Task.Run 流到子线程，等它退出该执行上下文，排除父线程自身的上下文切换。
    var dispatchThread = new AsyncLocal<int>(change =>
    {
        if (change.ThreadContextChanged && change.CurrentValue == 0 && change.PreviousValue != 0 &&
            change.PreviousValue != Environment.CurrentManagedThreadId)
            childYielded.TrySetResult();
    });
    var childCancelled = false;
    var completions = 0;
    var completedAfterJoin = false;
    runner.TaskStarted += (_, _) => dispatchThread.Value = Environment.CurrentManagedThreadId;
    runner.Logged += (_, line) =>
    {
        if (line.Contains("[等待] 时长为 0，不等待。", StringComparison.Ordinal))
        {
            dispatchThread.Value = 0;
            waitEnded.TrySetResult();
        }
        else if (line.Contains(cancellationLog, StringComparison.Ordinal))
            Volatile.Write(ref childCancelled, true);
    };
    runner.TaskCompleted += (_, info) =>
    {
        Interlocked.Increment(ref completions);
        completedAfterJoin = info.Name == parent.DisplayName && Volatile.Read(ref childCancelled) && ScriptRunner.LiveTaskWorkers == 0;
    };
    FailureLog.Configure(fixture.LogDir, fixture.LogDir);
    try
    {
        var run = runner.RunAsync();
        try
        {
            await Task.WhenAll(waitEnded.Task, childYielded.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert(!run.IsCompleted, "run remains active during a pending subtask");
            Equal(0, Volatile.Read(ref completions), "parent completion is pending while the child is delayed");
        }
        finally
        {
            runner.RequestStop();
            await run.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Equal(1, completions, "stopped parent completed exactly once");
        Assert(completedAfterJoin, "parent completed after the child acknowledged cancellation and joined");
        Assert(runner.WasStopped && !File.Exists(Path.Combine(fixture.Path, "cancel-ran.txt")), "stopping skipped the pending action");
        var rows = Directory.EnumerateFiles(Path.Combine(fixture.LogDir, "failures"), "failures-*.log").SelectMany(File.ReadAllLines);
        Assert(rows.Any(row => row.Contains(" script-runner.subtask-delay-cancelled ") && row.Contains($" {id} ") &&
            row.Contains(" info ") && row.Contains(" count=1 ")), "a cancelled delayed subtask keeps its phase, run ID and order");
    }
    finally { FailureLog.Configure(null); }
}

static async Task TestSubtaskFailureLogs()
{
    using var fixture = new RunnerFixture();
    const string id = "c1cab42423d0";
    const string privateFile = "private-missing-subtask.cmd";
    var failing = Path.Combine(fixture.Path, "exit-child.cmd");
    var next = Path.Combine(fixture.Path, "next-child.cmd");
    File.WriteAllText(failing, "@echo off\r\nexit /b 17\r\n");
    File.WriteAllText(next, "@echo off\r\necho ran>next-ran.txt\r\nexit /b 0\r\n");
    var parent = new TaskConfig { TaskKind = TaskKinds.Wait, WaitSeconds = 0 };
    foreach (var path in new[] { Path.Combine(fixture.Path, privateFile), failing, next })
        parent.Subtasks.Add(new SubtaskConfig { Kind = SubtaskConfig.ScriptKind, ScriptPath = path, DelaySeconds = 0 });
    FailureLog.Configure(fixture.LogDir, fixture.LogDir);
    try
    {
        var runner = fixture.CreateRunner(new[] { parent }, id);
        await runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert(File.Exists(Path.Combine(fixture.Path, "next-ran.txt")), "the next subtask runs after both startup and command failures");
        var rows = Directory.EnumerateFiles(Path.Combine(fixture.LogDir, "failures"), "failures-*.log").SelectMany(File.ReadAllLines).ToArray();
        var own = rows.Where(row => row.Contains($" {id} ")).ToArray();
        Assert(own.Any(row => row.Contains(" script-runner.subtask-start ") && row.Contains("hresult=0x80070002") &&
            row.Contains(" count=1 ")), "the missing script preserves its original file error and sequence");
        var start = own.Single(row => row.Contains(" script-runner.subtask-started ") && row.Contains(" count=2"));
        var fields = start.Split(' ');
        var pid = fields[Array.IndexOf(fields, id) + 1];
        Assert(int.TryParse(pid, out var observed) && observed > 0 &&
            own.Any(row => row.Contains(" script-runner.subtask-exit ") && row.Contains($" {id} 17 error count={pid} ")),
            "the exit code can be matched to the child PID in its startup record");
        Assert(rows.All(row => !row.Contains(privateFile) && !row.Contains(fixture.Path)), "structured logs omit file names and paths");
    }
    finally { FailureLog.Configure(null); }
}

static Task TestRedMarks()
{
    const int width = 100, height = 70;
    var pixels = new byte[width * height * 4];
    for (var y = 0; y < height; y++)
    for (var x = 0; x < width; x++)
    {
        var ring = (x - 28) * (x - 28) + (y - 32) * (y - 32);
        var second = (x - 55) * (x - 55) + (y - 51) * (y - 51);
        if ((ring >= 64 && ring <= 121) || (second >= 36 && second <= 81) || (x >= 75 && x < 92 && y >= 3 && y < 18))
        {
            var index = (y * width + x) * 4;
            pixels[index + 2] = 235;
            pixels[index + 3] = 255;
        }
    }
    var marks = Yomori.Tools.GuiLocatorMath.FindRedMarks(pixels, width, height);
    Equal(2, marks.Count, "solid red rectangle does not become a candidate");
    Assert(Math.Abs(marks[0][0] * width - 28.5) < 0.1 && Math.Abs(marks[0][1] * height - 32.5) < 0.1,
        "first preview marker is centered on the red ring");
    Assert(Math.Abs(marks[1][0] * width - 55.5) < 0.1 && Math.Abs(marks[1][1] * height - 51.5) < 0.1,
        "second preview marker is centered on the second red ring");
    return Task.CompletedTask;
}

static Task TestSnapMarks()
{
    const int width = 100, height = 70;
    var pixels = new byte[width * height * 4];
    for (var y = 0; y < height; y++)
    for (var x = 0; x < width; x++)
    {
        var ring = (x - 28) * (x - 28) + (y - 32) * (y - 32);
        if (ring < 64 || ring > 121) continue;
        var index = (y * width + x) * 4;
        pixels[index + 2] = 235;
        pixels[index + 3] = 255;
    }
    var found = Yomori.Tools.GuiLocatorMath.FindRedMarks(pixels, width, height);
    Equal(1, found.Count, "synthetic ring is the only candidate");

    // 第一个点离红圈几像素（应吸附到圈心），第二个点在图另一头（应原样保留，绝不能被丢掉）。
    var points = new List<double[]> { new[] { 0.30, 0.43 }, new[] { 0.05, 0.90 } };
    var result = Yomori.Tools.GuiLocatorMath.SnapMarks(points, found, width, height,
        Yomori.Tools.GuiLocatorMath.SnapLimitPx(width, height), out var snapped);

    Equal(2, result.Count, "every clicked point survives snapping");
    Equal(1, snapped, "only the point near the ring snaps");
    Assert(Math.Abs(result[0][0] * width - 28.5) < 0.1 && Math.Abs(result[0][1] * height - 32.5) < 0.1,
        "snapped point moves to the ring center");
    Assert(Math.Abs(result[1][0] - 0.05) < 1e-9 && Math.Abs(result[1][1] - 0.90) < 1e-9,
        "far clicked point keeps its own position when no circle is nearby");
    Equal(24.0, Yomori.Tools.GuiLocatorMath.SnapLimitPx(100, 70), "snap radius has a 24px floor");
    Equal(90.0, Yomori.Tools.GuiLocatorMath.SnapLimitPx(1920, 1080), "snap radius scales with the image");
    return Task.CompletedTask;
}

static Task TestInstallMcp()
{
    using var fixture = new RunnerFixture();
    var path = Path.Combine(fixture.Path, "config.json");
    var manager = new ConfigManager(path);
    Assert(manager.TryInstallMcpDefaults(), "fresh consent");
    var config = new ConfigManager(path).Load();
    Assert(config.McpEnabled && config.McpPort == 23100, "deferred startup");
    Assert(!config.McpWindowVideoEnabled && config.McpWindowVideoFps == 30, "video opt-in defaults");
    var oldPath = Path.Combine(fixture.Path, "legacy-video.json");
    File.WriteAllText(oldPath, """{"mcp_enabled":true}""");
    var upgraded = new ConfigManager(oldPath).Load();
    Assert(upgraded.McpEnabled && !upgraded.McpWindowVideoEnabled && upgraded.McpWindowVideoFps == 30,
        "upgrade should not enable background capture");
    Assert(config.Rdp.Channels.Count == 0
        && config.Window.ChannelEventsWidth == 311, "preserve clean defaults");
    foreach (var enabled in new[] { true, false })
    {
        config.McpEnabled = enabled;
        config.McpPort = 23456;
        config.McpWindowVideoEnabled = enabled;
        config.McpWindowVideoFps = enabled ? 90 : -1;
        manager.Save(config);
        var before = File.ReadAllBytes(path);
        Assert(!manager.TryInstallMcpDefaults() && before.SequenceEqual(File.ReadAllBytes(path)), "no upgrade rewrite");
        var loaded = manager.Load();
        Assert(loaded.McpEnabled == enabled && loaded.McpPort == 23456, "restart");
        var clone = ConfigManager.SnapshotForSave(loaded);
        Assert(clone.McpWindowVideoEnabled == enabled && clone.McpWindowVideoFps == (enabled ? 60 : 1), "video save and clone");
    }
    File.WriteAllText(path, "{");
    Assert(!manager.TryInstallMcpDefaults() && File.ReadAllText(path) == "{", "leave corruption untouched");
    Assert(!manager.Load().McpEnabled, "recovery never grants control");
    File.Delete(path);
    Assert(!manager.TryInstallMcpDefaults(), "backup is not a fresh install");
    File.Delete(Path.ChangeExtension(path, ".broken.json"));
    File.WriteAllText(path + ".tmp", "unfinished");
    Assert(!manager.TryInstallMcpDefaults(), "pending save");
    File.Delete(path + ".tmp");
    var blocked = new ConfigManager(Path.Combine(path, "config.json"));
    File.WriteAllText(path, "blocked");
    Assert(!blocked.TryInstallMcpDefaults(), "unwritable directory");
    File.Delete(path);
    var wins = 0;
    Parallel.For(0, 8, _ => { if (manager.TryInstallMcpDefaults()) Interlocked.Increment(ref wins); });
    Assert(wins == 1 && manager.Load().McpEnabled && !Directory.EnumerateFiles(fixture.Path, "*.tmp").Any(), "one atomic winner");
    return Task.CompletedTask;
}

static Task TestProcessWaitEvidence()
{
    if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
    using var fixture = new RunnerFixture();
    FailureLog.Configure(fixture.LogDir, fixture.LogDir);
    try
    {
        // This handle can query a process but lacks SYNCHRONIZE and cannot wait on it.
        var currentPid = Environment.ProcessId;
        var restricted = NativeMethods.OpenProcess(0x1000, 0, (uint)currentPid);
        Assert(restricted != IntPtr.Zero, "can open a query-only handle to the test process");
        using (var monitor = new ElevatedProcessAdapter(restricted, currentPid))
        {
            Equal(null, monitor.Poll(), "an unsuccessful wait does not produce an exit code");
            Equal(null, monitor.Poll(), "the failed poll can be repeated safely");
            Assert(!monitor.Wait(1000), "an unsuccessful wait cannot confirm exit");
        }

        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit /b 259")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not start the exit-code fixture.");
        var waitable = NativeMethods.OpenProcess(0x00101000, 0, (uint)child.Id);
        Assert(waitable != IntPtr.Zero, "can open the fixture process while the launcher holds its handle");
        using (var monitor = new ElevatedProcessAdapter(waitable, child.Id))
        {
            Assert(monitor.Wait(5000), "the fixture reaches a signaled process handle");
            Equal(259, monitor.Poll(), "259 is preserved when the process really has exited");
        }

        var journal = Directory.GetFiles(Path.Combine(fixture.LogDir, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).ToArray();
        Assert(journal.Count(row => row.Contains("[failure-v1] process.monitor-wait ", StringComparison.Ordinal) &&
            row.Contains($" {currentPid} warning", StringComparison.Ordinal) && row.Contains("native=5", StringComparison.Ordinal)) == 1,
            "the first wait failure records the PID and Windows access-denied code");
        Assert(journal.Any(row => row.Contains("[failure-v1] process.monitor-wait-ended ", StringComparison.Ordinal) &&
            row.Contains("native=5 count=3", StringComparison.Ordinal)), "release records how many equivalent waits failed");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static Task TestDefaultConfig()
{
    using var fixture = new RunnerFixture();
    var path = Path.Combine(fixture.Path, "config.json");
    var manager = new ConfigManager(path);
    var config = manager.Load();
    Assert(!config.McpEnabled, "no consent by default");
    Assert(File.Exists(path), "first launch persists the preset");
    Equal(WindowBackdrops.Acrylic, config.Backdrop, "installed backdrop");
    Equal(0, config.BackdropOpacity, "installed backdrop opacity");
    Equal(UpdateChannels.Stable, config.UpdateChannel, "installed update channel");
    Equal(UpdateProxyModes.System, config.UpdateProxyMode, "installed proxy mode");
    Equal(string.Empty, config.UpdateProxyUrl, "custom proxy endpoint is unset");
    var defaultWindow = ((int?)null, (int?)null, 0, 0, 311);
    Equal(defaultWindow, (config.Window.X, config.Window.Y, config.Window.Width,
        config.Window.Height, config.Window.ChannelEventsWidth), "fresh config leaves window geometry unset");
    Assert(config.Rdp.AutoReturnToControllerSession, "return to the controller session by default");
    Assert(!config.Rdp.UuSessionFixEnabled, "UU session fix is off by default");
    Assert(!config.UseTaskLogModel && !config.UseTaskLogModelForErrors, "model features opt in on new installs");
    Assert(config.Rdp.Channels.Count == 0 && string.IsNullOrEmpty(config.Rdp.TargetUser)
        && string.IsNullOrEmpty(config.Rdp.BridgePath) && !config.Rdp.CredentialSaved
        && string.IsNullOrEmpty(config.Rdp.ExportPassword), "no channel accounts or credentials in the preset");
    Assert(!config.LocalExecutionEnabled, "local execution remains disabled like the source");
    Assert(!System.Text.Json.JsonSerializer.Serialize(config).Contains("\"tasks\":", StringComparison.OrdinalIgnoreCase), "new settings do not expose any executable queue");
    var reloaded = manager.Load();
    Equal(defaultWindow, (reloaded.Window.X, reloaded.Window.Y, reloaded.Window.Width,
        reloaded.Window.Height, reloaded.Window.ChannelEventsWidth), "window geometry stays unset after reload");
    Assert(reloaded.Rdp.Channels.Count == 0,
        "round-trip keeps the task list empty without creating a legacy channel");
    return Task.CompletedTask;
}

static Task TestExistingConfig()
{
    using var fixture = new RunnerFixture();
    var path = Path.Combine(fixture.Path, "config.json");
    const string saved = """
        {
          "backdrop": "mica",
          "update_channel": "stable",
          "local_execution_enabled": true,
          "window": { "x": 66, "y": 635, "width": 2567, "height": 1205 },
          "rdp": { "channels": [{ "id": "fixture", "user": "fixture-user", "agent_port": 23201 }] },
          "tasks": [{ "name": "existing test task", "channel_id": "fixture" }]
        }
        """;
    File.WriteAllText(path, saved);
    var manager = new ConfigManager(path);
    var config = manager.Load();
    Assert(!manager.TryInstallMcpDefaults(), "existing tasks block install consent");
    Assert(File.ReadAllText(path) == saved, "existing config is not rewritten");
    Equal(((int?)66, (int?)635, 2567, 1205),
        (config.Window.X, config.Window.Y, config.Window.Width, config.Window.Height), "existing window geometry is preserved");
    Assert(config.Backdrop == WindowBackdrops.Mica && config.UpdateChannel == UpdateChannels.Stable
        && config.LocalExecutionEnabled && config.UpdateProxyMode == UpdateProxyModes.System, "existing and legacy field defaults are preserved");
    Assert(config.Rdp.Channels.Single().User == "fixture-user"
        && ConfigManager.ProjectHistoricalQueue(LegacyQueueSource.Capture(path).ParseObject()).Tasks.Any(task => task.Name == "existing test task" && task.ChannelId == "fixture")
        && ConfigManager.ProjectHistoricalQueue(LegacyQueueSource.Capture(path).ParseObject()).Tasks.All(task => task.Name != "新任务12"), "existing account and task assignments are kept without seed tasks");
    Assert(!config.UseTaskLogModel && !config.UseTaskLogModelForErrors, "missing model options default off");
    File.WriteAllText(path, "{\"use_task_log_model\":true}");
    Assert(!manager.Load().UseTaskLogModel, "the pre-import version's enabled default is ignored");
    config.UseTaskLogModel = true;
    config.UseTaskLogModelForErrors = true;
    manager.Save(config);
    var reloaded = manager.Load();
    Assert(reloaded.UseTaskLogModel && reloaded.UseTaskLogModelForErrors, "new opt-ins survive restart");
    const string legacyWithComments = """
        {
          // Legacy fixtures can carry comments and trailing commas.
          "tasks": [{ "name": "legacy", "game_window_keywords": ["fixture-game"], "start_process": "fixture.exe", }],
        }
        """;
    File.WriteAllText(path, legacyWithComments);
    var legacy = ConfigManager.ProjectHistoricalQueue(LegacyQueueSource.Capture(path).ParseObject()).Tasks.Single(task => task.Name == "legacy");
    Assert(legacy.WindowKeywords.SequenceEqual(new[] { "fixture-game" }) && legacy.LauncherProcess == "fixture.exe",
        "legacy fields migrate even with comments and trailing commas");
    Equal(legacyWithComments, File.ReadAllText(path), "legacy migration does not rewrite the existing file");
    return Task.CompletedTask;
}

static Task TestTelemetryUploadChoice()
{
    using var fixture = new RunnerFixture();
    var path = Path.Combine(fixture.Path, "config.json");
    var manager = new ConfigManager(path);
    Assert(manager.LoadForStartup(initializationCompleted: false).TelemetryUploadChoice is null,
        "fresh config still awaits welcome-page confirmation");
    var reopened = manager.LoadForStartup(initializationCompleted: false);
    Assert(reopened.TelemetryUploadChoice is null && !reopened.TelemetryUploadEnabled, "unconfirmed choice survives restart without authorizing upload");

    const string configWithoutUploadChoice = "{}";
    File.WriteAllText(path, configWithoutUploadChoice);
    Assert(manager.LoadForStartup(initializationCompleted: false).TelemetryUploadChoice is null,
        "a config without upload fields and without completed onboarding still awaits confirmation");
    Assert(!manager.LoadExisting().TelemetryUploadEnabled, "read-only callers do not apply the startup default");
    var upgraded = manager.LoadForStartup(initializationCompleted: true);
    Assert(upgraded.TelemetryUploadChoice == true && upgraded.TelemetryUploadEnabled,
        "an initialized upgrade without upload fields defaults on");
    Assert(File.ReadAllText(path) == configWithoutUploadChoice, "loading the startup default leaves the config file untouched");
    upgraded.TelemetryUploadChoice = false;
    manager.Save(upgraded);
    Assert(manager.LoadForStartup(initializationCompleted: true).TelemetryUploadChoice == false,
        "turning the upgrade default off remains effective on restart");

    var savedChoices = new (string Json, bool? Choice)[]
    {
        ("""{"telemetry_enabled":true,"telemetry_script_logs":true,"telemetry_consented":true}""", true),
        ("""{"telemetry_enabled":true,"telemetry_script_logs":true,"telemetry_consented":false}""", false),
        ("""{"telemetry_enabled":true,"telemetry_script_logs":true}""", false),
        ("""{"TELEMETRY_CONSENTED":null}""", false),
        ("""{"telemetry_enabled":true,"telemetry_script_logs":false,"telemetry_consented":true}""", false),
        ("""{"telemetry_enabled":false,"telemetry_script_logs":true,"telemetry_consented":true}""", false),
        ("""{"telemetry_enabled":false,"telemetry_script_logs":false,"telemetry_consented":true}""", false),
        ("""{"telemetry_enabled":true,"telemetry_consented":true}""", false),
        ("""{"telemetry_enabled":true,"telemetry_script_logs":"true","telemetry_consented":true}""", false),
        ("""{"telemetry_upload_enabled":true,"telemetry_enabled":false}""", true),
        ("""{"TELEMETRY_UPLOAD_ENABLED":false,"telemetry_enabled":true,"telemetry_script_logs":true,"telemetry_consented":true}""", false),
        ("""{"telemetry_upload_enabled":null,"telemetry_enabled":true,"telemetry_script_logs":true,"telemetry_consented":true}""", null),
        ("""{"telemetry_upload_enabled":"yes","telemetry_enabled":true,"telemetry_script_logs":true,"telemetry_consented":true}""", false),
    };
    foreach (var (json, choice) in savedChoices)
    {
        File.WriteAllText(path, json);
        var config = manager.LoadForStartup(initializationCompleted: true);
        Assert(config.TelemetryUploadChoice == choice && config.TelemetryUploadEnabled == (choice == true), $"read {json}");
        manager.Save(config);
        Assert(manager.LoadForStartup(initializationCompleted: true).TelemetryUploadChoice == choice, $"reload normalized choice for {json}");
    }

    File.WriteAllText(path, "{ broken");
    var recovered = manager.LoadForStartup(initializationCompleted: true);
    Assert(recovered.TelemetryUploadChoice is null && !recovered.TelemetryUploadEnabled,
        "a config recovered after corruption does not receive the upgrade default");
    Assert(File.Exists(Path.ChangeExtension(path, ".broken.json")), "recovery backs up the invalid config");

    return Task.CompletedTask;
}

static Task TestConfigWriteRecovery()
{
    using var fixture = new RunnerFixture();
    var path = Path.Combine(fixture.Path, "config.json");
    var backup = Path.ChangeExtension(path, ".broken.json");
    var manager = new ConfigManager(path);
    const string invalid = "{\"synthetic-private-config\":";
    File.WriteAllText(path, invalid);
    Directory.CreateDirectory(backup);

    FailureLog.Configure(fixture.LogDir, fixture.LogDir);
    try
    {
        const string readId = "d001950a4730";
        var missingPath = Path.Combine(fixture.Path, "missing-config.json");
        try
        {
            _ = new ConfigManager(missingPath).LoadExisting(readId);
            throw new InvalidOperationException("Read-only configuration lookup created a file.");
        }
        catch (FileNotFoundException) { }
        Assert(!File.Exists(missingPath), "an absent configuration stays absent in a read-only lookup");

        try
        {
            _ = manager.LoadExisting(readId);
            throw new InvalidOperationException("Read-only configuration lookup recovered an invalid file.");
        }
        catch (System.Text.Json.JsonException) { }
        Equal(invalid, File.ReadAllText(path), "read-only config lookup preserves the damaged file");

        try
        {
            manager.Load();
            throw new InvalidOperationException("Invalid configuration was accepted without a backup.");
        }
        catch (IOException) { }
        Equal(invalid, File.ReadAllText(path), "failed backup leaves the invalid config for repair");
        Directory.Delete(backup);

        File.WriteAllText(backup, "previous backup");
        File.WriteAllText(path, invalid, System.Text.Encoding.Unicode);
        var exactBytes = File.ReadAllBytes(path);
        var config = manager.Load();
        Equal("previous backup", File.ReadAllText(backup), "recovery keeps an earlier broken configuration");
        var currentBackup = Directory.GetFiles(fixture.Path, "config.broken-*.json").Single();
        Equal(invalid, File.ReadAllText(currentBackup), "fallback is available only after saving the damaged original");
        Assert(File.ReadAllBytes(currentBackup).SequenceEqual(exactBytes), "recovery keeps the exact bytes including the original encoding marker");
        Assert(File.ReadAllBytes(path).SequenceEqual(exactBytes), "an invalid file may contain the only historical queue: load must not replace it");
        try
        {
            manager.Save(config);
            throw new InvalidOperationException("Unresolved corrupt source was overwritten.");
        }
        catch (System.Text.Json.JsonException) { }
        Assert(File.ReadAllBytes(path).SequenceEqual(exactBytes), "normal save cannot erase malformed historical source");

        var partialDir = Directory.CreateDirectory(Path.Combine(fixture.Path, "locked-invalid")).FullName;
        var partialPath = Path.Combine(partialDir, "config.json");
        File.WriteAllBytes(partialPath, exactBytes);
        using (File.Open(partialPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                var partial = new ConfigManager(partialPath);
                var defaults = partial.Load();
                partial.Save(defaults);
                throw new InvalidOperationException("A locked invalid configuration was unexpectedly replaced.");
            }
            catch (System.Text.Json.JsonException) { }
            Assert(File.ReadAllBytes(partialPath).SequenceEqual(exactBytes), "failed recovery leaves the original bytes in place");
            Assert(File.ReadAllBytes(Path.ChangeExtension(partialPath, ".broken.json")).SequenceEqual(exactBytes),
                "a finished backup survives a failed replacement");
            Assert(Directory.GetFiles(partialDir, "*.tmp").Length == 0, "failed recovery removes its temporary configuration");
        }

        // The fixture owner supplies a known valid replacement explicitly; the application
        // was not allowed to infer that the old file had no recoverable tasks.
        File.WriteAllText(path, "{}");
        var before = File.ReadAllText(path);
        const string correlation = "faca1234bead";
        var autoSave = new ConfigAutoSaver();
        config.Backdrop = WindowBackdrops.Mica;
        Assert(autoSave.MarkDirty(correlation) && autoSave.BeginApply(), "config edit starts an autosave");
        Assert(!autoSave.MarkDirty(), "a notification generated while saving does not enqueue a duplicate");
        Equal(correlation, autoSave.Correlation, "the autosave starts with the supplied diagnosis ID");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                manager.Save(config, correlation);
                throw new InvalidOperationException("A locked configuration was unexpectedly replaced.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            finally { autoSave.EndApply(succeeded: false); }
            Equal(before, File.ReadAllText(path), "a blocked atomic replacement preserves the old config");
            Assert(autoSave.HasPending, "the unsaved edit stays pending for a later flush");
        }

        Assert(autoSave.MarkDirty() && autoSave.Correlation == correlation, "additional edits keep the failed autosave diagnosis ID");
        Assert(autoSave.BeginApply(), "an explicit flush can retry the failed autosave");
        manager.Save(config, autoSave.Correlation);
        autoSave.EndApply(succeeded: true);
        Assert(autoSave.Correlation is null, "successful publication clears the pending save ID");
        Assert(!autoSave.HasPending && manager.Load().Backdrop == WindowBackdrops.Mica, "retry commits the edit");
        Assert(Directory.GetFiles(fixture.Path, "config.json.*.tmp").Length == 0, "attempt files are removed");

        var journal = string.Join('\n', Directory.GetFiles(Path.Combine(fixture.LogDir, "failures"), "failures-*.log").SelectMany(File.ReadAllLines));
        Assert(journal.Contains("[failure-v1] config.backup-invalid ", StringComparison.Ordinal), "blocked backup reports its original error");
        Assert(journal.Contains("[failure-v1] config.backup-name-in-use ", StringComparison.Ordinal), "backup filename collision is recorded");
        Assert(journal.Contains("[failure-v1] config.default-after-backup ", StringComparison.Ordinal), "successful fallback is recorded");
        Assert(journal.Split('\n').Any(line => line.Contains("[failure-v1] config.replace ", StringComparison.Ordinal) &&
            line.Contains($" {correlation} ", StringComparison.Ordinal)), "failed atomic replacement retains the save ID");
        Assert(journal.Split('\n').Count(line => line.Contains($" {readId} ", StringComparison.Ordinal) &&
            (line.Contains("[failure-v1] config.read ", StringComparison.Ordinal) ||
             line.Contains("[failure-v1] config.load-invalid ", StringComparison.Ordinal))) == 2,
            "read-only failures are correlated even when no recovery is attempted");
        Assert(!journal.Contains("synthetic-private-config", StringComparison.Ordinal), "configuration body stays out of diagnostics");
    }
    finally { FailureLog.Configure(null); }
    return Task.CompletedTask;
}

static Task TestWizardFailureReport()
{
    var missingListener = new RdpUnlockSnapshot
    {
        IsElevated = true,
        WrapperState = RdpWrapperState.Installed,
        ServiceState = RdpServiceState.Running,
        ListenerState = RdpListenerState.Absent,
        IniState = RdpSupportState.FullySupported,
        SupportState = RdpSupportState.RuntimeNotApplied,
        TermsrvVersion = "10.0.19041.6456",
        IniUpdated = "2026-11-16",
    };
    var verify = new RdpStepRecord { Key = "verify", Title = "内置检测", Outcome = RdpStepOutcome.Fail };
    var report = InitWizardFailureReport.FromUnlockResult(
        new RdpOperationResult { Final = missingListener, Steps = [verify] }, missingListener);
    Assert(report.Location == "启动远程桌面监听" && report.Recommendation.StartsWith("重启电脑"),
        "A missing listener with an installed component and matched INI should report one listener failure and recommend a reboot.");
    Assert(new[] { "RDP Wrapper　已安装", "TermService　正在运行", "RDP-Tcp　无监听", "INI　已覆盖当前版本",
            "10.0.19041.6456", "2026-11-16" }.All(report.KeyDetails.Contains),
        "The report must preserve the four key readings and version information.");

    var restartFailed = new RdpStepRecord { Key = "service", Title = "重启远程桌面服务", Outcome = RdpStepOutcome.Fail };
    var rolledBack = InitWizardFailureReport.FromUnlockResult(
        new RdpOperationResult { Final = missingListener, Steps = [restartFailed, verify] }, missingListener);
    Assert(rolledBack.Location == restartFailed.Title && rolledBack.Recommendation.Contains("运行日志"),
        "The failed restart must take precedence over listener readings after recovery.");

    var unreadableListener = new RdpUnlockSnapshot
    {
        IsElevated = true,
        WrapperState = RdpWrapperState.Installed,
        ServiceState = RdpServiceState.Running,
        ListenerState = RdpListenerState.Unknown,
        IniState = RdpSupportState.FullySupported,
    };
    var unknown = InitWizardFailureReport.FromUnlockResult(
        new RdpOperationResult { Final = unreadableListener, Steps = [verify] }, unreadableListener);
    Assert(unknown.Location == "检查远程桌面监听" && unknown.KeyDetails.Contains("RDP-Tcp　未知"),
        "An unreadable listener must remain unknown.");

    var blocked = InitWizardFailureReport.FromUnlockResult(
        new RdpOperationResult { Blocker = RdpOperationBlocker.PendingRecovery }, missingListener);
    Assert(blocked.Reason.Contains("尚未收尾") && blocked.KeyDetails.Length == 0,
        "A pending recovery should be reported without borrowing unrelated listener readings.");
    return Task.CompletedTask;
}

static Task TestWindowPlacement()
{
    var primary = new WindowPlacement.Bounds(0, 0, 1920, 1032);
    Equal(new WindowPlacement.Placement(300, 86, 1320, 860),
        WindowPlacement.Resolve(null, null, 0, 0, primary),
        "fresh window is centered above the taskbar");
    Equal(new WindowPlacement.Placement(0, 0, 1920, 1032),
        WindowPlacement.Resolve(66, 635, 2567, 1205, primary),
        "normal startup puts a full-work-area window at the work area origin");
    Equal(new WindowPlacement.Placement(66, 100, 1320, 860),
        WindowPlacement.Resolve(66, 100, 1320, 860, primary),
        "normal startup keeps a saved position that fits fully inside the work area");
    Equal(new WindowPlacement.Placement(0, 0, 960, 640),
        WindowPlacement.Resolve(0, 0, 400, 300, primary),
        "restore a tiny saved window to the normal minimum size");
    Equal(new WindowPlacement.Placement(0, 0, 1920, 1032),
        WindowPlacement.Resolve(1000, 300, 1920, 1032, primary),
        "normal startup returns an off-work-area full-size window to the origin");

    var secondary = new WindowPlacement.Bounds(-1880, 32, 1880, 1048);
    Equal(new WindowPlacement.Placement(-1600, 126, 1320, 860),
        WindowPlacement.Resolve(null, null, 0, 0, secondary),
        "centering includes the secondary screen origin and work area offset");
    Equal(new WindowPlacement.Placement(-1100, 300, 1100, 780),
        WindowPlacement.Resolve(-1100, 300, 1100, 780, secondary),
        "preserve a saved window that fits exactly at the work area edges");
    Equal(new WindowPlacement.Placement(-1490, 166, 1100, 780),
        WindowPlacement.Resolve(-1099, 300, 1100, 780, secondary),
        "recenter a saved window that crosses the right edge of the work area");

    var small = new WindowPlacement.Bounds(120, 80, 800, 600);
    Equal(new WindowPlacement.Placement(120, 80, 800, 600),
        WindowPlacement.Resolve(140, 100, 1920, 1080, small),
        "shrink an oversized window to the small work area");
    Equal(new WindowPlacement.Placement(120, 80, 800, 600),
        WindowPlacement.Resolve(300, 200, 700, 500, small),
        "return a saved window outside the small work area to its origin");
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

sealed class PollFailureGateway : IRdpChannelGateway
{
    public RdpStatus? Status { get; set; }
    public bool StatusError { get; set; }
    public int ReleaseCalls { get; private set; }
    public string LastError => string.Empty;
    public string CommandPath => string.Empty;
    public void EnsureDirectory() { }
    public bool WriteCommand(RdpCommand command) => true;
    public void ResetStatus(string commandId) { }
    public RdpStatus? TryReadStatus() => StatusError ? throw new IOException("status is temporarily unreadable") : Status;
    internal bool AcceptStop { get; set; } = true;
    internal Func<string, AckFrame?>? ReadAck { get; set; }
    public bool SupportsAck => ReadAck != null;
    public AckFrame? TryReadAck(string commandId) => ReadAck?.Invoke(commandId);
    public bool WriteStop(string commandId, bool emergency) => AcceptStop;
    internal List<(string Command, bool ScriptOnly)> Stops { get; } = [];
    public bool WriteStop(string commandId, bool emergency, bool stopScriptOnly)
    {
        Stops.Add((commandId, stopScriptOnly));
        return AcceptStop;
    }

    public void EndLogAnalysis(string commandId)
    {
        ReleaseCalls++;
        throw new IOException("cleanup failed");
    }

    public bool TryReadLiveLogs(string commandId, ref long byteOffset, out List<RdpLiveLog> logs)
    {
        if (byteOffset != 0)
        {
            byteOffset = 2;
            throw new IOException("reading the next log batch failed");
        }
        logs = new() { new RdpLiveLog { CommandId = commandId, Seq = 1, Message = "first batch" } };
        byteOffset = 1;
        return true;
    }
}

sealed class FailingLogAdapter(string privateText) : IExternalLogAdapter
{
    private bool _failedAppend;
    private bool _failedTick;
    public string Id => "synthetic";
    public bool Stall { get; set; } = true;
    public int EmptyTickCount { get; private set; }

    public ExternalLogProjection Project(string rawLine, long nowMs)
    {
        if (!_failedAppend)
        {
            _failedAppend = true;
            throw new IOException(privateText);
        }
        return ExternalLogProjection.CompactLine("projected", rawLine, ExternalLogKind.Notice, "");
    }

    public ExternalLogProjection? Tick(long nowMs)
    {
        if (!_failedTick)
        {
            _failedTick = true;
            throw new InvalidDataException(privateText);
        }
        if (!Stall) return null;
        EmptyTickCount++;
        return ExternalLogProjection.Drop;
    }

    public void Reset() { }
}

sealed class RunnerFixture : IDisposable
{
    public RunnerFixture()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Yomori.RunnerMemoryChecks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
        LogDir = System.IO.Path.Combine(Path, "logs");
        StatsDir = System.IO.Path.Combine(Path, "stats");
    }

    public string Path { get; }
    public string LogDir { get; }
    public string StatsDir { get; }

    public ScriptRunner CreateRunner(IEnumerable<TaskConfig> tasks, string? correlation = null) => new(
        tasks,
        shutdownAfterDone: false,
        shutdownDelaySeconds: 0,
        logger: new FileLogger(LogDir),
        stats: new RuntimeStatsManager(StatsDir),
        enableTimeoutScreenshot: false,
        correlation: correlation);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch { }
    }
}
