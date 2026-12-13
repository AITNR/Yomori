using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

if (args.Length is 2 or 3 && args[0] == "--adaptations")
{
    ScriptAdaptationChecks.ValidatePayload(args[1], args.Length == 3 ? args[2] : null);
    return 0;
}

if (args is ["--task-log-gpu-parity", var assetDirectory, var backend])
{
    TaskLogModelChecks.RunGpuParity(assetDirectory, backend);
    return 0;
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("RunAsync concurrent callers share one task", TestRunAsyncIsIdempotent),
    ("Legacy concurrent-group tasks finish sequentially", TestLegacyConcurrentGroupSequential),
    ("TaskCompleted event exceptions do not hang and release workers", TestTaskCompletedExceptionReleasesSlots),
    ("Delayed Enter is cancellable without a dedicated sleeper", TestDelayedEnterCancellation),
    ("Task slot cap and stop-time slot return", TestTaskSlotCapAndStopReturn),
    ("Subtask starts before a long parent finishes", () => TestSubtaskTiming(4, true)),
    ("Subtask still runs after a short parent finishes", () => TestSubtaskTiming(0, false)),
    ("Stop cancels a pending subtask", TestSubtaskCancellation),
    ("Screenshot import locates circles without treating solid red as marks", TestRedMarks),
    ("Detect-marks only snaps existing clicks and never drops them", TestSnapMarks),
    ("Installer MCP consent is create-only", TestInstallMcp),
    ("Fresh config uses the installed preset without channel data", TestDefaultConfig),
    ("Existing configs are not replaced by the installed preset", TestExistingConfig),
    ("First-run wizard fits inside the display work area", TestWizardWindowPlacement),
    ("First-run failures retain key RDP evidence and the actual failed step", TestWizardFailureReport),
    ("TaskConfig.Clone detaches listeners and deep copies subtasks", () => { TestTaskConfigClone(); return Task.CompletedTask; }),
    ("Unconfigured catalog tasks survive reload and do not start a channel", () => { TestCatalogTaskPlanning(); return Task.CompletedTask; }),
    ("Client modes preserve legacy routing and recognize direct_gpu", () => { TestClientModes(); return Task.CompletedTask; }),
    ("Script MCP catalog, transfer, confirmation, save and undo", YomoriMcpServer.CheckAsync),
    ("Catalog projects resolve installed versions from supported release layouts", ScriptVersionChecks.Run),
    ("Catalog binds configured entry files of all supported formats", TestCatalogEntryFormats),
    ("Single script installers are distinguished from portable packages", TestSingleScriptInstaller),
    ("Batch launch preserves spaced arguments and identifies its detached worker", TestBatchLaunchRelay),
    ("Script adaptation signing, schema, snapshot and display-only rules", ScriptAdaptationChecks.Run),
    ("OneDragon binds and updates the installed launcher family and runs source checkouts", OneDragonInstallationChecks.Run),
    ("GPU log panel preserves order, archive and explicit early end", TestTaskLogPanel),
    ("GPU model archives, published input parity and display boundaries", TaskLogModelChecks.Run),
    ("GPU log model shutdown preserves startup ordering without loading an unused session", TestTaskLogModelShutdown),
    ("MaaFramework screenshot excerpts preserve readable task context", TestTaskLogScreenshotContext),
    ("Script-exit cleanup takes precedence over preset monitor keywords", TestScriptExitCleanupMonitor),
    ("OK presets monitor the task's own script window", TestOkWindowMonitor),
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

static async Task TestTaskLogModelShutdown()
{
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
    var scheduled = (Task?)method!.Invoke(runner, new object[] { 30, "cancelled-enter" });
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

static async Task TestSubtaskTiming(int parentSeconds, bool whileParentRuns)
{
    using var fixture = new RunnerFixture();
    var child = Path.Combine(fixture.Path, "child.cmd");
    var marker = Path.Combine(fixture.Path, "ran.txt");
    File.WriteAllText(child, "@echo off\r\necho ran>ran.txt\r\n");
    var parent = new TaskConfig { Name = "parent", TaskKind = TaskKinds.Wait, WaitSeconds = parentSeconds };
    parent.Subtasks.Add(new SubtaskConfig { Name = "child", Kind = SubtaskConfig.ScriptKind, ScriptPath = child, DelaySeconds = 1 });
    var runner = fixture.CreateRunner(new[] { parent });
    var started = Stopwatch.StartNew();
    TimeSpan? childAt = null;
    bool? parentDoneAtChild = null;
    var parentDone = false;
    runner.TaskCompleted += (_, _) => Volatile.Write(ref parentDone, true);
    runner.Logged += (_, line) =>
    {
        if (!line.Contains("[子任务] parent / child 开始", StringComparison.Ordinal)) return;
        childAt = started.Elapsed;
        parentDoneAtChild = Volatile.Read(ref parentDone);
    };
    await runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
    Assert(File.Exists(marker), "child script created its marker before the run returned");
    Assert(childAt >= TimeSpan.FromSeconds(0.95), "child respected its delay");
    Equal(!whileParentRuns, parentDoneAtChild ?? throw new InvalidOperationException("child event missing"), "child deadline is relative to parent start");
}

static async Task TestSubtaskCancellation()
{
    using var fixture = new RunnerFixture();
    var child = Path.Combine(fixture.Path, "cancel-child.cmd");
    File.WriteAllText(child, "@echo off\r\necho ran>cancel-ran.txt\r\n");
    var parent = new TaskConfig { TaskKind = TaskKinds.Wait, WaitSeconds = 0 };
    parent.Subtasks.Add(new SubtaskConfig { Kind = SubtaskConfig.ScriptKind, ScriptPath = child, DelaySeconds = 30 });
    var runner = fixture.CreateRunner(new[] { parent });
    var parentDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    runner.TaskCompleted += (_, _) => parentDone.TrySetResult();
    var run = runner.RunAsync();
    await parentDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!run.IsCompleted, "run remains active during a pending subtask");
    runner.RequestStop();
    await run.WaitAsync(TimeSpan.FromSeconds(3));
    Assert(runner.WasStopped && !File.Exists(Path.Combine(fixture.Path, "cancel-ran.txt")), "stopping skipped the pending action");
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
    Assert(config.McpEnabled && config.McpAllowControl && config.McpPort == 23100, "deferred startup");
    Assert(!config.AutoStartTasks && config.Tasks.Count == 0 && config.Rdp.Channels.Count == 0
        && config.Window.ChannelEventsWidth == 311, "preserve clean defaults");
    foreach (var enabled in new[] { true, false })
    {
        config.McpEnabled = enabled;
        config.McpAllowControl = false;
        config.McpPort = 23456;
        manager.Save(config);
        var before = File.ReadAllBytes(path);
        Assert(!manager.TryInstallMcpDefaults() && before.SequenceEqual(File.ReadAllBytes(path)), "no upgrade rewrite");
        var loaded = manager.Load();
        Assert(loaded.McpEnabled == enabled && !loaded.McpAllowControl && loaded.McpPort == 23456, "restart");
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
    Assert(!config.LocalExecutionEnabled && !config.AutoStartTasks, "local execution remains disabled like the source");
    Assert(config.Tasks.Count == 0, "no local tasks are seeded into a fresh config");
    var reloaded = manager.Load();
    Equal(defaultWindow, (reloaded.Window.X, reloaded.Window.Y, reloaded.Window.Width,
        reloaded.Window.Height, reloaded.Window.ChannelEventsWidth), "window geometry stays unset after reload");
    Assert(reloaded.Tasks.Count == 0 && reloaded.Rdp.Channels.Count == 0,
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
        && config.Tasks.Any(task => task.Name == "existing test task" && task.ChannelId == "fixture")
        && config.Tasks.All(task => task.Name != "新任务12"), "existing account and task assignments are kept without seed tasks");
    Assert(!config.UseTaskLogModel && !config.UseTaskLogModelForErrors, "missing model options default off");
    File.WriteAllText(path, "{\"use_task_log_model\":true}");
    Assert(!manager.Load().UseTaskLogModel, "the pre-import version's enabled default is ignored");
    config.UseTaskLogModel = true;
    config.UseTaskLogModelForErrors = true;
    manager.Save(config);
    var reloaded = manager.Load();
    Assert(reloaded.UseTaskLogModel && reloaded.UseTaskLogModelForErrors, "new opt-ins survive restart");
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

static Task TestWizardWindowPlacement()
{
    var primary = new WindowPlacement.Bounds(0, 0, 1920, 1032);
    Equal(new WindowPlacement.Placement(300, 86, 1320, 860),
        WindowPlacement.Resolve(null, null, 0, 0, primary, requireFullyVisible: true),
        "fresh window is centered above the taskbar");
    Equal(new WindowPlacement.Placement(0, 0, 1920, 1032),
        WindowPlacement.Resolve(66, 635, 2567, 1205, primary, requireFullyVisible: true),
        "unfinished wizard recovers the window left below the screen by the old preset");
    Equal(new WindowPlacement.Placement(66, 635, 1920, 1032),
        WindowPlacement.Resolve(66, 635, 2567, 1205, primary),
        "normal startup retains a saved position with a visible title bar");

    var secondary = new WindowPlacement.Bounds(-1880, 32, 1880, 1048);
    Equal(new WindowPlacement.Placement(-1600, 126, 1320, 860),
        WindowPlacement.Resolve(null, null, 0, 0, secondary, requireFullyVisible: true),
        "centering includes the secondary screen origin and work area offset");
    Equal(new WindowPlacement.Placement(-1100, 300, 1100, 780),
        WindowPlacement.Resolve(-1100, 300, 1100, 780, secondary, requireFullyVisible: true),
        "preserve a saved window that fits exactly at the work area edges");
    Equal(new WindowPlacement.Placement(-1490, 166, 1100, 780),
        WindowPlacement.Resolve(-1099, 300, 1100, 780, secondary, requireFullyVisible: true),
        "recenter a saved window that crosses the right edge of the work area");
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

    public ScriptRunner CreateRunner(IEnumerable<TaskConfig> tasks) => new(
        tasks,
        shutdownAfterDone: false,
        shutdownDelaySeconds: 0,
        logger: new FileLogger(LogDir),
        stats: new RuntimeStatsManager(StatsDir),
        enableTimeoutScreenshot: false);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch { }
    }
}
