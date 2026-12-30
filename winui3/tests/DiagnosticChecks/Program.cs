using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Yomori.Services;
using Yomori.Watchdog;

if (args is ["--handled-route-child", var routeDirectory, var mode])
    return DiagnosticChecks.HandledRouteChild(routeDirectory, mode == "on");

if (args is ["--marker-child", var markerDirectory])
{
    DiagnosticRun.Start(markerDirectory);
    Console.WriteLine(DiagnosticRun.Current!.Snapshot.Id.ToString("N"));
    Console.Out.Flush();
    // The parent holds stdin open and terminates only the child it created.
    Console.ReadLine();
    DiagnosticRun.Finish();
    return 0;
}

var checks = new (string Name, Action Run)[]
{
    ("Console session query binds to Windows and handles an unattached console", DiagnosticChecks.ConsoleSessionQuery),
    ("Single-channel input probe: mapping, stop, timing and failed enqueue", InputProbeChecks.Run),
    ("Codex channel: isolated login, workspace, logout and revocation", CodexChannelChecks.Run),
    ("Skydive: local input evidence and cancellation", () => SkyTestChecks.RunAsync().GetAwaiter().GetResult()),
    ("Skydive: direct video-only signaling, cancellation and command receipts", () => SkydiveChecks.RunAsync().GetAwaiter().GetResult()),
    ("Local ZIP, PID correlation and privacy", DiagnosticChecks.Bundle),
    ("Command stages correlate across controller and agent", DiagnosticChecks.CommandTrace),
    ("Handled failures reach the journal and safe support timeline", DiagnosticChecks.HandledFailures),
    ("Failing or reentrant observers preserve the original journal and recover", DiagnosticChecks.ObserverIsolation),
    ("Telemetry diagnostics aggregate malformed rows and retain no payload", DiagnosticChecks.TelemetryFailures),
    ("Burst diagnostics sample hot failures without losing independent paths", DiagnosticChecks.BurstDiagnostics),
    ("Optional route capture is local, bounded and disabled by default", DiagnosticChecks.HandledRouteTrace),
    ("Group query and grant ledger distinguish missing, unreadable and partial results", DiagnosticChecks.LocalGroupEvidence),
    ("Temporarily unavailable failure logs replay with original correlation", DiagnosticChecks.FailureBufferRecovers),
    ("A blocked journal date does not block later records or business fallback", DiagnosticChecks.IndependentFailureReplay),
    ("A blocked stderr leaves both records available for recovery", DiagnosticChecks.BlockedStderrPreservesLogs),
    ("Unavailable dump sources leave the timeline and readable dumps exportable", DiagnosticChecks.PartialDumpExport),
    ("Diagnostic tails preserve whole records at both boundaries", DiagnosticChecks.DiagnosticTailBoundaries),
    ("Diagnostic export recovers older sources after unreadable recent files", DiagnosticChecks.UnreadableDiagnosticSources),
    ("Incomplete Windows query preserves complete events only", DiagnosticChecks.PartialWindowsEvents),
    ("A failed diagnostic ZIP publication preserves the previous file", DiagnosticChecks.BlockedDiagnosticPublish),
    ("Dialog visibility release isolates host callback failures", DiagnosticChecks.DialogVisibilityRecovery),
    ("UI dispatch logs failures, skips expired queued writes and preserves active work", DiagnosticChecks.UiDispatchEvidence),
    ("Single-session policy records incomplete writes and separate audit failures", DiagnosticChecks.SingleSessionPolicyEvidence),
    ("Full-screen keyboard delivery failures are logged and counted", DiagnosticChecks.KeyboardHookEvidence),
    ("Initialization marker distinguishes missing, invalid and blocked publication", DiagnosticChecks.WizardMarkerEvidence),
    ("Fatal signal is opt-in, one-shot and acknowledged", DiagnosticChecks.FatalSignal),
    ("Native crash diagnostics project transfer failures without raw data", DiagnosticChecks.NativeCrashDiagnostics),
    ("Primary exit marker preserves the previous record on a failed publish", DiagnosticChecks.PrimaryExitMarker),
    ("Watchdog observations distinguish recovery from target loss", DiagnosticChecks.HangObservations),
    ("Watchdog snapshots check process and thread boundaries", DiagnosticChecks.WatchdogSnapshot),
    ("Watchdog log replacement preserves blocked records and diagnostic privacy", DiagnosticChecks.WatchdogJournal),
    ("Agent cleanup reports blocked records and continues across channels", DiagnosticChecks.AgentBridgeRemoval),
    ("Test-build dump default follows prerelease version", DiagnosticChecks.BuildDefault),
    ("Managed/native crash, hang, disconnect and unknown exit", DiagnosticChecks.Classification),
    ("Windows native crash record preserves time, instruction address and access address", DiagnosticChecks.NativeCrashRecord),
    ("Diagnostic export keeps earlier evidence during a burst of recent failures", DiagnosticChecks.TimelineOverflow),
    ("Agent WGC diagnostics retain only supported failure details", DiagnosticChecks.DirectGpuEvidence),
    ("Run marker lifecycle, user/session isolation and corrupt markers", DiagnosticChecks.Marker),
    ("FileLogger atomic allocation, midnight rotation and bind-before-write", DiagnosticChecks.FileLoggerRotation),
    ("Concurrent rollover binds each reserved file once", DiagnosticChecks.FileLoggerConcurrentBinding),
    ("Run markers preserve the last instance and retry binding and exit after a lock", DiagnosticChecks.MarkerWriteRecovery),
    ("Forced termination preserves an unknown exit across restart", DiagnosticChecks.Termination),
    ("Local event timestamps around midnight", DiagnosticChecks.Midnight),
    ("Live Windows event query", DiagnosticChecks.LiveSystemQuery),
};
var passed = 0;
foreach (var (name, run) in checks)
{
    try { run(); passed++; Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { Console.Error.WriteLine($"FAIL {name}: {ex}"); }
}
Console.WriteLine($"{passed}/{checks.Length} checks passed");
return passed == checks.Length ? 0 : 1;

internal static class DiagnosticChecks
{
    internal static void ConsoleSessionQuery()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A read-only call through the production P/Invoke must resolve, even when no console is attached.
        _ = NativeMethods.WTSGetActiveConsoleSessionId();
        var known = new ControllerSessionReturnService().TryGetConsoleSessionId(out var sessionId);
        if (known && sessionId == NativeMethods.WtsNoActiveConsoleSession)
            throw new Exception("An unattached console cannot be a valid session.");
        if (!known && sessionId != 0)
            throw new Exception("An unavailable console must not return a target session.");

        var absent = ControllerSessionReturnService.WaitForConsoleAsync(
            () => NativeMethods.WtsNoActiveConsoleSession, 9, TimeSpan.Zero,
            CancellationToken.None, "console-test").GetAwaiter().GetResult();
        if (absent.Verified || absent.SessionId is not null)
            throw new Exception("An unattached console cannot verify a return.");
        if (Yomori.Models.ControllerSessionReturnPolicy.Decide(true, true, 9, false, 0)
            != Yomori.Models.ControllerSessionReturnOutcome.QueryFailed)
            throw new Exception("An unknown console must not authorize a return.");
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 2, 19, 0, 0, TimeSpan.Zero);
    private static readonly XNamespace Event = "http://schemas.microsoft.com/win/2004/08/events/event";
    private static readonly DiagnosticBundle.SystemEvidence NoEvents = new("测试：无记录", []);
    private const string Sensitive = "DoNotExport_credential_6331";

    internal static void UiDispatchEvidence()
    {
        InSandbox((logs, data) =>
        {
            const string id = "a103c5ee9f43";
            var budget = TimeSpan.FromSeconds(5);
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                var calls = 0;
                var rejected = new UiDispatch(() => false, _ => false);
                Equal(false, rejected.Post(() => calls++, "rejected-post", id));
                Exception? asyncRejected = null;
                try { rejected.RunAsync(() => calls++, "rejected-await", id, budget).GetAwaiter().GetResult(); }
                catch (InvalidOperationException error) { asyncRejected = error; }
                Equal(true, asyncRejected is not null);
                Equal(0, calls);

                var enqueueError = new IOException(Sensitive);
                var failingQueue = new UiDispatch(() => false, _ => throw enqueueError);
                Exception? syncEnqueueError = null;
                try { failingQueue.RunSync(() => calls++, "enqueue-failure", id, budget); }
                catch (IOException error) { syncEnqueueError = error; }
                Equal(true, ReferenceEquals(enqueueError, syncEnqueueError));

                Action? queued = null;
                var dispatch = new UiDispatch(() => false, action => { queued = action; return true; });
                var postedError = new InvalidOperationException(Sensitive);
                Equal(true, dispatch.Post(() => throw postedError, "posted-failure", id));
                Exception? observedPost = null;
                try { queued!(); }
                catch (InvalidOperationException error) { observedPost = error; }
                Equal(true, ReferenceEquals(postedError, observedPost));

                Equal(false, dispatch.RunSync(() => calls++, "late-sync", id, TimeSpan.Zero));
                queued!();
                Equal(0, calls);

                var slow = dispatch.RunAsync(() => calls++, "slow-await", id, TimeSpan.Zero);
                Equal(false, slow.IsCompleted);
                queued!();
                slow.WaitAsync(budget).GetAwaiter().GetResult();
                Equal(1, calls);

                var userTimeout = new TimeoutException(Sensitive);
                var observed = dispatch.RunAsync(() => throw userTimeout, "callback-timeout", id, budget);
                queued!();
                Exception? observedTimeout = null;
                try { observed.GetAwaiter().GetResult(); }
                catch (TimeoutException error) { observedTimeout = error; }
                Equal(true, ReferenceEquals(userTimeout, observedTimeout));

                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Task? callback = null;
                var running = new UiDispatch(() => false, action =>
                {
                    callback = Task.Run(action);
                    started.Task.WaitAsync(budget).GetAwaiter().GetResult();
                    return true;
                });
                try
                {
                    var done = running.RunSync(() =>
                    {
                        started.SetResult();
                        release.Task.WaitAsync(budget).GetAwaiter().GetResult();
                        throw new COMException(Sensitive, unchecked((int)0x8001010E));
                    }, "active-sync", id, TimeSpan.Zero);
                    Equal(false, done);
                }
                finally
                {
                    release.TrySetResult();
                    callback?.WaitAsync(budget).GetAwaiter().GetResult();
                }

                var journal = Directory.GetFiles(Path.Combine(logs, "failures"), "*.log").SelectMany(File.ReadAllLines).ToArray();
                foreach (var stage in new[] { "rejected-post.queue-rejected", "rejected-await.queue-rejected",
                    "enqueue-failure.enqueue", "late-sync.sync-queued-timeout", "active-sync.sync-running-timeout",
                    "slow-await.async-queued-slow", "callback-timeout.execute", "active-sync.execute", "posted-failure.execute" })
                    Has(journal.Single(line => line.Contains($" ui.{stage} ", StringComparison.Ordinal)), id);
                Has(journal.Single(line => line.Contains(" ui.active-sync.execute ", StringComparison.Ordinal)), "0x8001010E");
                Missing(string.Join('\n', journal), Sensitive);
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void WizardMarkerEvidence()
    {
        InSandbox((logs, data) =>
        {
            var marker = Path.Combine(data, "init-wizard.json");
            var state = new InitWizardState(marker);
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                Equal(true, state.IsPending());
                Equal(false, Directory.Exists(Path.Combine(logs, "failures")));
                File.WriteAllText(marker, "{" + Sensitive);
                Equal(true, state.IsPending());
                File.WriteAllText(marker, new string('x', 65 * 1024));
                Equal(true, state.IsPending());

                const string oldMarker = """{"version":2,"completed":true}""";
                File.WriteAllText(marker, oldMarker);
                Equal(true, state.IsPending());
                if (OperatingSystem.IsWindows())
                {
                    using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        Equal(false, state.MarkCompleted(Now));
                        Equal(oldMarker, File.ReadAllText(marker));
                    }
                }

                Equal(true, state.MarkCompleted(Now));
                Equal(false, state.IsPending());
                Equal(Now.ToString("O"), state.Read()?.FinishedAt);
                Equal(false, Directory.EnumerateFiles(data, "init-wizard.json.*.tmp").Any());

                var journal = string.Join('\n', Directory.GetFiles(Path.Combine(logs, "failures"), "*.log")
                    .SelectMany(File.ReadAllLines));
                foreach (var stage in new[] { "marker-json", "marker-too-large", "marker-version", "marker-completed" })
                    Has(journal.Split('\n').Single(line => line.Contains($"init-wizard.{stage} ", StringComparison.Ordinal)), state.DiagnosticId);
                if (OperatingSystem.IsWindows()) Has(journal.Split('\n').Single(line =>
                    line.Contains("init-wizard.marker-publish ", StringComparison.Ordinal)), state.DiagnosticId);
                Missing(journal, Sensitive);
                Missing(journal, marker);
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void SingleSessionPolicyEvidence()
    {
        InSandbox((logs, data) =>
        {
            const string readId = "eac366326c18";
            const string invalidId = "8e200241b144";
            const string writeId = "e5cdfd5331ff";
            const string auditId = "04cca886ccf4";
            var ledger = Path.Combine(data, "policy-ledger.ndjson");
            var local = 0;
            var policy = 0;
            var writes = 0;
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                var unreadable = RdpSingleSessionPolicy.EnableCore(
                    path => path == RdpSingleSessionPolicy.LocalKeyPath ? throw new IOException(Sensitive) : policy,
                    (_, _) => writes++, ledger, readId);
                Equal(false, unreadable.Ok);
                Equal(SingleSessionPolicyStatus.ReadFailed, unreadable.Before!.Status);
                Equal<int?>(0, unreadable.Before.PolicyValue);
                Equal(0, writes);

                var invalid = RdpSingleSessionPolicy.EnableCore(
                    path => path == RdpSingleSessionPolicy.LocalKeyPath ? local : 7,
                    (_, _) => writes++, ledger, invalidId);
                Equal(SingleSessionPolicyStatus.ReadFailed, invalid.Before!.Status);
                Equal(0, writes);

                var partial = RdpSingleSessionPolicy.EnableCore(
                    path => path == RdpSingleSessionPolicy.LocalKeyPath ? local : policy,
                    (path, value) =>
                    {
                        if (path == RdpSingleSessionPolicy.PolicyKeyPath) throw new UnauthorizedAccessException(Sensitive);
                        local = value;
                    }, ledger, writeId);
                Equal(false, partial.Ok);
                Equal<int?>(1, partial.After!.LocalValue);
                Equal<int?>(0, partial.After.PolicyValue);

                using (var entry = JsonDocument.Parse(File.ReadLines(ledger).Last()))
                {
                    Equal(writeId, entry.RootElement.GetProperty("correlation").GetString());
                    Equal(1, entry.RootElement.GetProperty("afterLocal").GetInt32());
                    Equal(0, entry.RootElement.GetProperty("afterPolicy").GetInt32());
                }

                var confirmed = RdpSingleSessionPolicy.EnableCore(
                    path => path == RdpSingleSessionPolicy.LocalKeyPath ? local : policy,
                    (_, value) => policy = value, data, auditId);
                Equal(true, confirmed.Ok);
                Equal(true, confirmed.TouchedPolicyKey);
                var journal = File.ReadAllLines(Directory.GetFiles(Path.Combine(logs, "failures"), "*.log").Single());
                Has(journal.Single(line => line.Contains("rdp-session-policy.read-local ", StringComparison.Ordinal)), readId);
                Has(journal.Single(line => line.Contains("rdp-session-policy.read-policy-invalid-value ", StringComparison.Ordinal)),
                    $"{invalidId} 7 warning");
                var rejected = journal.Single(line => line.Contains("rdp-session-policy.write-policy ", StringComparison.Ordinal));
                Has(rejected, writeId);
                Has(rejected, "count=1");
                Has(journal.Single(line => line.Contains("rdp-session-policy.audit-append ", StringComparison.Ordinal)), auditId);
                Missing(string.Join('\n', journal), Sensitive);
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void KeyboardHookEvidence()
    {
        InSandbox((logs, data) =>
        {
            const string id = "4fb8177a3c46";
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                using var hook = new LowLevelKeyboardHook((_, _, _, _) => false, _ => { }, id);
                for (var i = 0; i < 5; i++) hook.ReportExitDispatchRejected();
                hook.Remove();
                string[] entries = [];
                var available = SpinWait.SpinUntil(() =>
                {
                    using var stream = new FileStream(Directory.GetFiles(Path.Combine(logs, "failures"), "*.log").Single(),
                        FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var text = new StreamReader(stream);
                    entries = text.ReadToEnd().Split('\n');
                    return entries.Any(line => line.Contains("rdp-keyboard.enqueue-exit ", StringComparison.Ordinal));
                }, TimeSpan.FromSeconds(3));
                Equal(true, available);
                Has(entries.Single(line => line.Contains("rdp-keyboard.enqueue-exit ", StringComparison.Ordinal)), id);
                var ended = entries.Single(line => line.Contains("rdp-keyboard.callback-ended ", StringComparison.Ordinal));
                Has(ended, id);
                Has(ended, "count=5");
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void LocalGroupEvidence()
    {
        InSandbox((logs, data) =>
        {
            const string membershipId = "15318b473dce";
            var path = Path.Combine(data, "grants.jsonl");
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                var missing = RdpGrantStore.ReadLedger(path);
                Equal(0, missing.Records.Count);
                Equal(true, missing.Complete);

                File.WriteAllText(path, "{\"action\":\"intent\",\"op_id\":\"15318b473dce\"}\n"
                    + "{\"account_name\":\"" + Sensitive + "\"\nnull\n"
                    + "{\"action\":\"result\",\"op_id\":\"15318b473dce\"}\n");
                var partial = RdpGrantStore.ReadLedger(path);
                Equal(false, partial.Complete);
                Equal(2, partial.Records.Count);
                Equal("intent", partial.Records[0].Action);
                Equal("result", partial.Records[1].Action);

                var unreadable = RdpGrantStore.ReadLedger(data);
                Equal(false, unreadable.Complete);
                Equal(0, unreadable.Records.Count);

                if (OperatingSystem.IsWindows())
                {
                    var absentGroup = "yc_" + Guid.NewGuid().ToString("N")[..14];
                    var membership = LocalGroupMembershipService.IsMember(absentGroup, "S-1-5-32-544", membershipId);
                    Equal<bool?>(null, membership);
                }

                var journal = File.ReadAllText(Directory.GetFiles(Path.Combine(logs, "failures"), "*.log").Single());
                var malformed = journal.Split('\n').Single(line => line.Contains("local-group.ledger-invalid-rows", StringComparison.Ordinal));
                Has(malformed, partial.Correlation);
                Has(malformed, "count=2");
                var failed = journal.Split('\n').Single(line => line.Contains("local-group.ledger-read ", StringComparison.Ordinal));
                Has(failed, unreadable.Correlation);
                Missing(journal, missing.Correlation);
                Missing(journal, Sensitive);
                if (OperatingSystem.IsWindows()) Has(journal, $"{membershipId} 2220 error");
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void Bundle()
    {
        InSandbox((logs, data) =>
        {
            var old = Run(1234, Now.AddHours(-3), "2026-12-02.log");
            var current = Run(6789, Now.AddHours(-1), "2026-12-02(2).log");
            WriteMarker(logs, old);
            var at = Now.AddHours(-2);
            WriteAt(Path.Combine(logs, old.LogFile!),
                $"[{Clock(at)}] [通道：{Sensitive}] [内嵌] [embed] 已挂上画面 {Sensitive}\r\n"
                + $"[{Clock(at.AddSeconds(1))}] [embed] 已摘除画面\r\n"
                + $"[{Clock(at.AddSeconds(2))}] 未知消息 {Sensitive}\r\n", at.AddSeconds(2));
            WriteAt(Path.Combine(logs, current.LogFile!), $"[{Clock(Now.AddMinutes(-5))}] [内嵌] 连接建立：桌面 800×600\r\n", Now.AddMinutes(-5));
            WriteAt(Path.Combine(logs, "2026-12-02(9).log"), $"[{Clock(Now)}] [embed] Present 失败 {Sensitive}\r\n", Now);
            File.WriteAllText(Path.Combine(logs, "config.json"), Sensitive);
            File.WriteAllText(Path.Combine(logs, "external-20261202.log"), Sensitive);
            File.WriteAllText(Path.Combine(logs, "screen.png"), Sensitive);
            File.WriteAllText(Path.Combine(logs, "dump.dmp"), Sensitive);
            var dumpFolder = Directory.CreateDirectory(Path.Combine(data, "hangdumps")).FullName;
            // 必须走 WriteAt 钉住文件时间：导出按 LastWriteTimeUtc 过滤时间窗，
            // 用 File.WriteAllText 的话时间戳是真实当前时间，一旦跑测时刻晚于固定的 Now
            // （2026-12-02 19:00Z），这份转储就被当成「未来文件」跳过，用例跨天必红。
            WriteAt(Path.Combine(dumpFolder, "crash-test.dmp"), Sensitive, at);
            WriteAt(Path.Combine(dumpFolder, "crash-old.dmp"), "过期转储", Now.AddDays(-3));
            var slot = Directory.CreateDirectory(Path.Combine(data, "agent_b")).FullName;
            File.WriteAllText(Path.Combine(slot, "startup_error.log"), $"[01:02:03] {Sensitive}\r\n");
            var agent = Directory.CreateDirectory(Path.Combine(data, "logs")).FullName;
            var day = at.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            WriteAt(Path.Combine(agent, $"agent-{Sensitive}-{day}.log"), $"[{Clock(at)}] 代理启动：rust 3.0.4，账户 {Sensitive}\r\n"
                + $"[{Clock(at.AddMinutes(1))}] 会话结束：主控断开连接\r\n", at.AddMinutes(1));
            var sys = Xml(
                AppError("Yomori.exe", 1234, old.StartedUtc, at, "C0000005"),
                AppError("unrelated.exe", 42, old.StartedUtc, at, "C0000005"),
                Record(1001, "Windows Error Reporting", at, Data("EventName", "APPCRASH"), Data("P1", "Yomori.exe"), Data("StorePath", Sensitive)),
                Record(1026, ".NET Runtime", at, Data(null, $"Application: Yomori.exe\nException Info: System.AccessViolationException: {Sensitive}")));
            var events = DiagnosticBundle.ParseWindowsEvents(sys);
            Equal(3, events.Count);
            Equal(1234, events[0].Pid);
            Equal("ycn_rdp.dll", events[0].Module);
            Equal("0xC0000005", events[0].Code);
            Equal(null, events[1].Pid);
            Equal(null, events[2].Pid);
            var (summary, timeline) = Export(logs, data, current, new("测试查询成功", events));
            using (var zip = ZipFile.OpenRead(Path.Combine(logs, "test-diagnostic.zip")))
            {
                var entry = zip.GetEntry("dumps/crash-test.dmp") ?? throw new Exception("window dump was not exported");
                using var reader = new StreamReader(entry.Open());
                Has(reader.ReadToEnd(), Sensitive);
                if (zip.GetEntry("dumps/crash-old.dmp") is not null) throw new Exception("stale dump was exported");
            }
            Has(summary, "小型转储：时间窗内 1 份");
            Has(summary, "有关联的故障证据");
            Has(summary, "时间、账户及进程无法关联");
            Has(timeline, "RDP 画面挂载");
            Has(timeline, "RDP 画面摘除");
            Has(timeline, "RDP 画面连接建立");
            Has(timeline, "Windows 1000 / 上一次主控");
            Has(timeline, "Windows 1001 / 未绑定主控实例");
            Has(timeline, "Windows 1026 / 未绑定主控实例");
            Has(timeline, "System.AccessViolationException");
            Has(timeline, "代理 TCP 对端关闭");
            Has(timeline, "版本 3.0.4");
            Missing(summary + timeline, Sensitive);
            Missing(timeline, "D3D 呈现失败");
            Missing(timeline, "unrelated.exe");
        });
    }

    internal static void CommandTrace()
    {
        InSandbox((logs, data) =>
        {
            var at = Now.AddSeconds(-10);
            var run = Run(312, Now.AddHours(-1), "2026-12-02.log");
            const string id = "a103c5ee9f42";
            var day = at.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            WriteAt(Path.Combine(logs, run.LogFile!),
                $"[{at:O}] [diag-v1] master_send {id} 0 912 0 312\n"
                + $"[{at.AddMilliseconds(10):O}] [diag-v1] master_ack {id} 0 1 0 312\n"
                + $"[{at:O}] [diag-v1] master_sent {id} 0 912 1 999\n"
                + $"[{at:O}] [diag-v1] rdp_closed d1e255ff 0 1702 735 312\n", at);
            var agent = Directory.CreateDirectory(Path.Combine(data, "logs")).FullName;
            WriteAt(Path.Combine(agent, $"agent-{Sensitive}-{day}.log"),
                $"[{at.AddMilliseconds(5).ToLocalTime():O}] [diag-v1] agent_receive {id} 0 1 0 912\n"
                + $"[{at.AddMilliseconds(20):O}] [diag-v1] script_spawn {id} 1 456 0 912\n"
                + $"[{at.AddMilliseconds(90):O}] [diag-v1] script_exit {id} 1 -3 70 912\n"
                + $"[{at.AddMilliseconds(91):O}] [diag-v1] agent_shutdown_failed {id} 0 1115 0 912\n"
                + $"[{at.AddMilliseconds(92):O}] [diag-v1] agent_wts_logoff_failed {id} 7 5 0 912\n"
                + $"[{at.AddMilliseconds(93):O}] [diag-v1] agent_desktop_send_release {id} 1 5 6 912\n"
                + $"[{at.AddMilliseconds(94):O}] [diag-v1] agent_desktop_create_png_stream {id} 0 -2147024882 9 912\n"
                + $"[{at.AddMilliseconds(95):O}] [diag-v1] agent_desktop_send_release {id} 0 5 6 912 {Sensitive}\n"
                + $"[{at.AddMilliseconds(96):O}] [diag-v1] agent_gui_replay_exit {id} 998 1 137 912\n"
                + $"[{at.AddMilliseconds(97):O}] [diag-v1] agent_gui_ps_expected_expression {id} 998 1 15 912\n"
                + $"[{at.AddMilliseconds(98):O}] [diag-v1] agent_gui_script_entered {id} 999 0 15 912\n"
                + $"[{at.AddMilliseconds(99):O}] [diag-v1] agent_gui_stderr_other {id} 999 8 15 912 {Sensitive}\n"
                + $"[{at.AddMilliseconds(101):O}] [diag-v1] agent_shot_bitblt {id} 2 5 13 912\n"
                + $"[{at.AddMilliseconds(102):O}] [diag-v1] agent_shot_socket_write {id} 3 10054 0 912\n"
                + $"[{at.AddMilliseconds(103):O}] [diag-v1] agent_proc_snapshot_first {id} 456 5 0 912\n"
                + $"[{at.AddMilliseconds(104):O}] [diag-v1] agent_proc_tree_unverified {id} 456 0 0 912\n"
                + $"[{at.AddMilliseconds(105):O}] [diag-v1] agent_window_enum_ok {id} 0 5 0 912\n"
                + $"[{at.AddMilliseconds(106):O}] [diag-v1] agent_window_title_read {id} 456 5 0 912 {Sensitive}\n"
                + $"[{at.AddMilliseconds(107):O}] [diag-v1] monitor_cmd_cim_hresult {id} 2 -2146233088 0 912\n"
                + $"[{at.AddMilliseconds(108):O}] [diag-v1] monitor_cmd_cim_status {id} 2 5 0 912\n"
                + $"[{at.AddMilliseconds(109):O}] [diag-v1] monitor_cmd_stderr {id} 2 8293 0 912 {Sensitive}\n"
                + $"[{at.AddMilliseconds(110):O}] [diag-v1] agent_frame_write_failed {id} 0 10054 0 912\n"
                + $"[{at.AddMilliseconds(111):O}] [diag-v1] agent_runner_start_failed {id} 0 8 0 912\n"
                + $"[{at.AddMilliseconds(112):O}] [diag-v1] agent_frame_encode_failed {id} 0 0 0 912 {Sensitive}\n"
                + $"[{at.AddMilliseconds(113):O}] [diag-v1] agent_log_pump_start_failed {id} 0 8 0 912\n"
                + $"[{at.AddMilliseconds(114):O}] [diag-v1] agent_log_delivery_failed {id} 0 2 0 912\n"
                + $"[{at.AddMilliseconds(115):O}] [diag-v1] agent_tail_drain_limit {id} 6 64 0 912\n"
                + $"[{at.AddMilliseconds(115):O}] [diag-v1] agent_tail_check_anchor {id} 6 32 4 912\n"
                + $"[{at.AddMilliseconds(115):O}] [diag-v1] agent_tail_detect_encoding {id} 6 32 5 912\n"
                + $"[{at.AddMilliseconds(115):O}] [diag-v1] agent_stats_json_bad_value {id} 13 10 3 912\n"
                + $"[{at.AddMilliseconds(115):O}] [diag-v1] agent_stats_replace_history {id} 2 32 50 912\r\n"
                + $"[{at.AddMilliseconds(115):O}] [diag-v1] agent_stats_history_not_saved {id} 0 2 77 912\n"
                + $"[{at.AddMilliseconds(115):O}] [diag-v1] agent_stats_history_saved {id} 1 3 80 912\n"
                + $"[{at.AddMilliseconds(115):O}] agent-stats.delete-temporary: fixture path {Sensitive}\n"
                + $"[{at.AddMilliseconds(115):O}] [tail-failure-v1] FindFirstFileW {id} 6 first 123 1 0 912\r\n"
                + $"[{at.AddMilliseconds(115):O}] [tail-failure-v1] open-log-file {id} 6 first 32 2 0 912\r\n"
                + $"[{at.AddMilliseconds(116):O}] [tail-failure-v1] open-log-file {id} 6 cleared 32 5 67000 912\n"
                + $"[{at.AddMilliseconds(117):O}] [tail-failure-v1] FindFirstFileW {id} 6 ended 123 3 68000 912\n"
                + $"[{at.AddMilliseconds(117):O}] [tail-failure-v1] unknown-api {id} 6 first 5 1 0 912\n"
                + $"[{at.AddMilliseconds(117):O}] [tail-failure-v1] read-log-file {id} 6 first 5 1 0 912 {Sensitive}\n"
                + $"[{at.AddMilliseconds(116):O}] [diag-v1] agent_shot_process_poll {id} 456 6 0 912\n"
                + $"[{at.AddMilliseconds(117):O}] [diag-v1] agent_log_dropped {id} 0 1 0 912\n"
                + $"[{at.AddMilliseconds(118):O}] [diag-v1] agent_command_window_release_failed {id} 0 0 0 912\n"
                + $"[{at.AddMilliseconds(118):O}] [diag-v1] agent_window_send_input {id} 0 87 0 912\n"
                + $"[{at.AddMilliseconds(118):O}] [diag-v1] agent_window_release_native {id} 2 0 0 912\n"
                + $"[{at.AddMilliseconds(118):O}] [diag-v1] agent_window_release_retry {id} 3 5 61235 912\n"
                + $"[{at.AddMilliseconds(118):O}] [diag-v1] agent_window_release_recovered {id} 4 5 62344 912\n"
                + $"[{at.AddMilliseconds(118):O}] [diag-v1] agent_window_release_target_lost {id} 1 0 0 912\n"
                + $"[{at.AddMilliseconds(118):O}] [diag-v1] agent_window_release_native {id} 4 32 0 912 {Sensitive}\n"
                + $"[{at.AddMilliseconds(119):O}] [diag-v1] agent_ack_queue {id} 0 0 0 912\n"
                + $"[{at.AddMilliseconds(120):O}] [diag-v1] agent_gpu_status_lock_failed {id} 0 6 0 912\n"
                + $"[{at.AddMilliseconds(120):O}] [diag-v1] agent_gpu_command_timeout {id} 1 2 2500 912\n"
                + $"[{at.AddMilliseconds(121):O}] [diag-v1] agent_gpu_command_reply_disconnected {id} 2 1 20 912\n"
                + $"[{at.AddMilliseconds(121):O}] [diag-v1] agent_gpu_command_publisher_lock {id} 3 0 4 912\n"
                + $"[{at.AddMilliseconds(121):O}] [diag-v1] agent_gpu_command_reply_lost {id} 1 2 15 912 {Sensitive}\n"
                + $"[{at.AddMilliseconds(121):O}] [diag-v1] agent_token_query_failed {id} 1 6 1 912\n"
                + $"[{at.AddMilliseconds(122):O}] [diag-v1] script_start_requires_elevation {id} 1 740 2 912\n"
                + $"[{at.AddMilliseconds(123):O}] [diag-v1] script_start_uac_cancelled {id} 1 1223 120 912\n"
                + $"[{at.AddMilliseconds(124):O}] [diag-v1] script_start_spawn_failed {id} 2 2 1 912\n"
                + $"[{at.AddMilliseconds(125):O}] [diag-v1] agent_start_key_read 0088aaeebb22 0 5 0 913\n"
                + $"[{at.AddMilliseconds(126):O}] [diag-v1] agent_proc_wait_status_failed {id} 456 6 0 912\n"
                + $"[{at.AddMilliseconds(127):O}] [diag-v1] agent_proc_read_exit_code_failed {id} 456 5 0 912\n"
                + $"[{at.AddMilliseconds(128):O}] [diag-v1] script_exit_unreadable {id} 2 456 450 912\n"
                + $"[{at.AddMilliseconds(129):O}] [diag-v1] agent_proc_cleanup_residual {id} 456 0 0 912\n"
                + $"[{at.AddMilliseconds(130):O}] [diag-v1] agent_proc_cleanup_unverified {id} 0 1 0 912\n"
                + $"[{at.AddMilliseconds(131):O}] [diag-v1] agent_proc_taskkill_timeout {id} 456 10000 0 912\n"
                + $"[{at.AddMilliseconds(132):O}] [diag-v1] agent_proc_taskkill_stopped {id} 456 2243 0 912\n"
                + $"[{at:O}] [diag-v1] agent_receive {Sensitive} 0 1 0 912\n"
                + $"[{at:O}] [diag-v1] master_send {id} 0 1 0 912\n", at);
            var (_, timeline) = Export(logs, data, run, NoEvents);
            Has(timeline, "312\t主控尝试下发\t任务=0；值=912；耗时毫秒=0\t" + id);
            Has(timeline, "912\tRust 代理收到命令\t任务=0；值=1；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理等待显存命令超时（1=已撤回，2=工作线程已领取）\t显存命令（1=换绑，2=重建，3=停止）=1；值=2；耗时毫秒=2500\t" + id);
            Has(timeline, "912\t代理显存命令回执断开（1=初次等待，2=超时后继续等待）\t显存命令（1=换绑，2=重建，3=停止）=2；值=1；耗时毫秒=20\t" + id);
            Has(timeline, "912\t代理无法锁定显存发布器状态\t显存命令（1=换绑，2=重建，3=停止）=3；值=0；耗时毫秒=4\t" + id);
            Missing(timeline, "代理未能交付显存命令回执");
            Has(timeline, "912\t脚本进程已退出（值为退出码）\t任务=1；值=-3；耗时毫秒=70\t" + id);
            Has(timeline, "912\t代理查询令牌提权状态失败（Win32 错误码）\t任务=1；值=6；耗时毫秒=1\t" + id);
            Has(timeline, "912\t普通启动要求管理员权限，代理尝试提权（Win32 错误码）\t任务=1；值=740；耗时毫秒=2\t" + id);
            Has(timeline, "912\t用户取消脚本的 UAC 确认（Win32 错误码）\t任务=1；值=1223；耗时毫秒=120\t" + id);
            Has(timeline, "912\t创建脚本进程失败（系统错误码）\t任务=2；值=2；耗时毫秒=1\t" + id);
            Has(timeline, "913\t代理读取连接密钥失败，启动中止（系统错误码）\t任务=0；值=5；耗时毫秒=0\t0088aaeebb22");
            Has(timeline, "912\t代理等待进程信号失败（值为 Win32 错误码）\t目标进程PID=456；值=6；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理读取已退出进程的退出码失败（值为 Win32 错误码）\t目标进程PID=456；值=5；耗时毫秒=0\t" + id);
            Has(timeline, "912\t脚本进程已退出，退出码不可读（值为子进程 PID）\t任务=2；值=456；耗时毫秒=450\t" + id);
            Has(timeline, "912\t代理清理复查发现残留进程\t目标进程PID=456；值=0；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理无法确认登记名单中的进程都已结束（值为已发现的残留进程数）\t目标进程PID=0；值=1；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理等待 taskkill 超时（值为等待期限毫秒）\t目标进程PID=456；值=10000；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理确认 taskkill 已退出（值为辅助进程 PID）\t目标进程PID=456；值=2243；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理自动关机命令失败（值为退出码）\t任务=0；值=1115；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理注销会话失败（值为系统错误码）\t会话ID=7；值=5；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理松开输入未完全投递（值为 Win32 错误码）\t已投递输入数=1；值=5；耗时毫秒=6\t" + id);
            Has(timeline, "912\t代理创建 PNG 内存流失败（值为 HRESULT）\t任务=0；值=-2147024882；耗时毫秒=9\t" + id);
            Has(timeline, "912\t代理 GUI 回放进程退出（值为退出码）\t目标进程PID=998；值=1；耗时毫秒=137\t" + id);
            Has(timeline, "912\tPowerShell 缺少值表达式（值为次数）\t目标进程PID=998；值=1；耗时毫秒=15\t" + id);
            Has(timeline, "912\tPowerShell 已进入 GUI 回放脚本\t目标进程PID=999；值=0；耗时毫秒=15\t" + id);
            Has(timeline, "912\t代理复制屏幕失败（Win32 错误码）\t截图阶段（1=清理前，2=清理后，3=日志报错）=2；值=5；耗时毫秒=13\t" + id);
            Has(timeline, "912\t代理写入截图帧失败（系统错误码）\t截图阶段（1=清理前，2=清理后，3=日志报错）=3；值=10054；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理读取首个进程快照条目失败（Win32 错误码）\t目标进程PID=456；值=5；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理无法确认整棵进程树已结束（值为已识别数）\t目标进程PID=456；值=0；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理枚举 OK 脚本窗口失败（Win32 错误码）\t目标进程PID=0；值=5；耗时毫秒=0\t" + id);
            Missing(timeline, "代理读取窗口标题失败（Win32 错误码）");
            Has(timeline, "912\t代理命令行查询失败（值为 HRESULT）\t任务=2；值=-2146233088；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理命令行查询失败（值为 CIM 状态码）\t任务=2；值=5；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理写入会话帧失败（系统错误码）\t任务=0；值=10054；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理无法启动任务线程（系统错误码）\t任务=0；值=8；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理无法启动日志抽水线程（值为系统错误码）\t任务=0；值=8；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理日志帧投递失败（1=离线，2=写线程退出，3=发送状态锁，4=日志序号锁）\t任务=0；值=2；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理达到外部日志收尾上限，未能确认已经读完（值为最大读取批次）\t日志采集令牌=6；值=64；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理读取外部日志跟尾边界失败（值为系统错误码）\t日志采集令牌=6；值=32；耗时毫秒=4\t" + id);
            Has(timeline, "912\t代理探测外部日志编码失败（值为系统错误码）\t日志采集令牌=6；值=32；耗时毫秒=5\t" + id);
            Has(timeline, "912\t代理统计历史 JSON 的值不符合格式\t行=13；列=10；耗时毫秒=3\t" + id);
            Has(timeline, "912\t代理替换统计历史失败\t尝试=2；原始错误码=32；耗时毫秒=50\t" + id);
            Has(timeline, "912\t代理未保存本轮统计历史\t本轮记录数=2；耗时毫秒=77\t" + id);
            Has(timeline, "912\t代理已保存统计历史\t尝试=1；统计项数=3；耗时毫秒=80\t" + id);
            Has(timeline, "代理删除统计临时文件失败");
            Has(timeline, "912\t代理开始枚举日志文件：失败\t日志采集令牌=6；原始错误码=123；次数=1；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理打开日志文件：失败\t日志采集令牌=6；原始错误码=32；次数=2；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理打开日志文件：未再观察到故障\t日志采集令牌=6；原始错误码=32；次数=5；耗时毫秒=67000\t" + id);
            Has(timeline, "912\t代理开始枚举日志文件：采集结束时仍有故障\t日志采集令牌=6；原始错误码=123；次数=3；耗时毫秒=68000\t" + id);
            Missing(timeline, "unknown-api");
            Missing(timeline, "代理读取日志文件：失败\t日志采集令牌=6；原始错误码=5");
            Has(timeline, "912\t代理复核截图进程状态失败（值为系统错误码）\t目标进程PID=456；值=6；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理日志帧投递失败\t任务=0；值=1；耗时毫秒=0\t" + id);
            Has(timeline, "912\tRust 代理未能释放窗口输入，拒绝任务\t任务=0；值=0；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理窗口输入未完全投递（值为 Win32 错误码）\t已投递输入数=0；值=87；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理窗口输入释放失败（值为 Win32 错误码）\t失败次数=2；值=0；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理仍在重试释放窗口输入（值为 Win32 错误码）\t失败次数=3；值=5；耗时毫秒=61235\t" + id);
            Has(timeline, "912\t代理已完成窗口输入释放（值为此前 Win32 错误码）\t失败次数=4；值=5；耗时毫秒=62344\t" + id);
            Has(timeline, "912\t代理无法继续核验窗口，开始释放输入\t待释放输入数=1；值=0；耗时毫秒=0\t" + id);
            Missing(timeline, "失败次数=4；值=32");
            Has(timeline, "912\tRust 代理回执入队（1=成功）\t任务=0；值=0；耗时毫秒=0\t" + id);
            Has(timeline, "912\t代理读取显存状态失败（值为字段位掩码）\t任务=0；值=6；耗时毫秒=0\t" + id);
            Missing(timeline, "代理无法编码会话帧");
            Missing(timeline, "代理命令行查询产生错误输出（值为字节数）");
            Missing(timeline, "已投递输入数=0；值=5；耗时毫秒=6");
            Missing(timeline, "目标进程PID=999；值=8");
            Has(timeline, "RDP 连接断开\t任务=0；值=1702；耗时毫秒=735\td1e255ff");
            Missing(timeline, Sensitive);
            Missing(timeline, "999\t主控已写入 TCP");
            Missing(timeline, "912\t主控尝试下发");
        });
    }

    internal static void ObserverIsolation()
    {
        InSandbox((logs, data) =>
        {
            var observer = FailureLog.FailureObserver;
            var crashObserver = CrashLog.CrashObserver;
            var run = Run(Environment.ProcessId, DateTimeOffset.UtcNow.AddMinutes(-1), null);
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            FailureLog.SetRun(run.Id);
            try
            {
                var observed = new List<(string Stage, FailureLog.Level Level, int? Code)>();
                FailureLog.FailureObserver = (stage, level, code) =>
                {
                    observed.Add((stage, level, code));
                    if (observed.Count != 1) return; // Bound the test even if the recursion guard regresses.
                    FailureLog.Write("test.nested-diagnostic", new IOException(Sensitive));
                    throw new InvalidOperationException(Sensitive + "\n[failure-v1] forged");
                };
                FailureLog.Write("test.primary-failure", code: 7);
                FailureLog.Write("telemetry.local-test", new Exception(Sensitive), localOnly: true);
                FailureLog.Write("test.after-observer", code: 8, level: FailureLog.Level.Warning);
                var crashes = 0;
                CrashLog.CrashObserver = (_, _, _) =>
                {
                    if (++crashes != 1) return;
                    CrashLog.NotifyManagedObserver(null);
                    throw new IOException(Sensitive);
                };
                CrashLog.NotifyManagedObserver(new Exception(Sensitive));
                CrashLog.NotifyManagedObserver(null);
                Equal(2, crashes);
                Equal(2, observed.Count);
                Equal(("test.primary-failure", FailureLog.Level.Error, (int?)7), observed[0]);
                Equal(("test.after-observer", FailureLog.Level.Warning, (int?)8), observed[1]);

                var journal = string.Join("\n", Directory.GetFiles(Path.Combine(logs, "failures"), "*.log").Select(File.ReadAllText));
                var (summary, timeline) = Export(logs, data, run, NoEvents, DateTimeOffset.UtcNow);
                foreach (var stage in new[] { "test.primary-failure", "test.nested-diagnostic", "failure-log.notify-observer",
                    "telemetry.local-test", "test.after-observer", "crash-log.notify-observer" })
                {
                    Has(journal, "[failure-v1] " + stage + " ");
                    Has(timeline, stage);
                }
                Missing(journal + timeline + summary, Sensitive);
                Missing(journal + timeline + summary, "forged");
            }
            finally
            {
                CrashLog.CrashObserver = crashObserver;
                FailureLog.FailureObserver = observer;
                FailureLog.SetRun(Guid.Empty);
                FailureLog.Configure(null);
            }
        });
    }

    internal static void HandledRouteTrace()
    {
        var route = "catch-route.normal.fixture.sample.aaaaaaaa";
        var next = "catch-route.forwarded.fixture.sample.bbbbbbbb";
        var now = DateTimeOffset.UtcNow;
        var buffer = new FailureLog.HandledRouteBuffer(2);
        Equal(true, buffer.Enqueue(now, route));
        Equal(false, buffer.Enqueue(now.AddMilliseconds(1), route));
        Equal(false, buffer.Enqueue(now.AddMilliseconds(2), next));
        Equal(false, buffer.Enqueue(now.AddMilliseconds(3), "catch-route.normal.fixture.extra.cccccccc"));
        var seen = new List<(DateTimeOffset At, string Stage)>();
        buffer.Drain((at, stage) => seen.Add((at, stage)));
        Equal(2, seen.Count);
        Equal((now, route), seen[0]);
        Equal((now.AddMilliseconds(2), next), seen[1]);
        Equal(false, buffer.Enqueue(now, route)); // Process-wide once, not once per drain.
        buffer.Drain((at, stage) => seen.Add((at, stage)));
        Equal(2, seen.Count);

        var parallel = new FailureLog.HandledRouteBuffer(8);
        var scheduled = new bool[1000];
        Parallel.For(0, scheduled.Length, i => scheduled[i] = parallel.Enqueue(now, i % 2 == 0 ? route : next));
        Equal(1, scheduled.Count(value => value));
        var drained = new HashSet<string>();
        parallel.Drain((_, stage) => drained.Add(stage));
        Equal(2, drained.Count);

        // Prove the switch in a fresh process, not by setting an environment variable after the logger initialized.
        InSandbox((logs, _) =>
        {
            var launcher = Environment.ProcessPath ?? throw new Exception("missing process path");
            foreach (var enabled in new[] { false, true })
            {
                var subdir = Path.Combine(logs, enabled ? "on" : "off");
                var info = new ProcessStartInfo(launcher)
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                if (Path.GetFileNameWithoutExtension(launcher).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    info.ArgumentList.Add(typeof(DiagnosticChecks).Assembly.Location);
                info.ArgumentList.Add("--handled-route-child");
                info.ArgumentList.Add(subdir);
                info.ArgumentList.Add(enabled ? "on" : "off");
                if (enabled) info.Environment["YOMORI_TRACE_HANDLED_ROUTES"] = "1";
                else info.Environment.Remove("YOMORI_TRACE_HANDLED_ROUTES");
                using var child = Process.Start(info) ?? throw new Exception("could not start route fixture");
                var stderr = child.StandardError.ReadToEndAsync();
                var stdout = child.StandardOutput.ReadToEndAsync();
                try
                {
                    if (!child.WaitForExit(15000)) throw new Exception("route fixture did not exit");
                    if (child.ExitCode != 0) throw new Exception($"route fixture exit {child.ExitCode}: " +
                        stderr.GetAwaiter().GetResult() + stdout.GetAwaiter().GetResult());
                }
                finally
                {
                    if (!child.HasExited) { child.Kill(); child.WaitForExit(5000); }
                }
            }
        });
    }

    internal static int HandledRouteChild(string logs, bool enabled)
    {
        Equal(enabled, FailureLog.HandledRouteTraceEnabled);
        FailureLog.Configure(logs, Path.Combine(logs, "emergency"));
        var callbacks = 0;
        FailureLog.FailureObserver = (_, _, _) => Interlocked.Increment(ref callbacks);
        const string route = "catch-route.normal.fixture.probe.12345678";
        for (var i = 0; i < 30; i++)
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write(route, handledRoute: true);
        // Even an unguarded or over-specified internal call cannot queue data when disabled or leak into the journal.
        FailureLog.Write("catch-route.forwarded.fixture.fallthrough.87654321", new Exception(Sensitive),
            correlation: "9e313c4a", code: 1234, handledRoute: true);
        FailureLog.Write("fixture.unreserved-route", new Exception(Sensitive), handledRoute: true);
        FailureLog.FlushHandledRoutes();
        Equal(0, callbacks);
        var journal = Path.Combine(logs, "failures");
        if (enabled)
        {
            // FailureLog separates records with a blank line to recover from partial writes.
            var lines = Directory.EnumerateFiles(journal, "*.log").SelectMany(File.ReadLines)
                .Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
            Equal(2, lines.Length);
            Equal(1, lines.Count(line => line.Contains(" " + route + " ", StringComparison.Ordinal)));
            Equal(1, lines.Count(line => line.Contains(" catch-route.forwarded.fixture.fallthrough.87654321 ", StringComparison.Ordinal)));
            foreach (var line in lines)
            {
                Has(line, " - - info");
                Missing(line, Sensitive);
                Missing(line, "9e313c4a");
                Missing(line, "unreserved-route");
            }
        }
        else if (Directory.Exists(journal)) Equal(0, Directory.GetFiles(journal, "*.log").Length);
        return 0;
    }

    internal static void BurstDiagnostics()
    {
        var window = new FailureLog.BurstWindow(2, TimeSpan.FromSeconds(1));
        var now = Stopwatch.GetTimestamp();
        var second = now + Stopwatch.Frequency;
        Equal(1, window.Observe("test.failure", "f1af1af1", -1, now));
        for (var repeat = 0; repeat < 200; repeat++)
            Equal(0, window.Observe("test.failure", "f1af1af1", -1, now));
        Equal(1, window.Observe("test.failure", "f1af1af2", -1, now + 1));
        Equal(201, window.Observe("test.failure", "f1af1af1", -1, second));
        Equal(0, window.Observe("test.failure", "f1af1af1", -1, second));
        Equal(1, window.Observe("test.failure", "f1af1af1", -2, second + 1));
        Equal(1, window.Observe("test.failure", "f1af1af2", -1, second + 2)); // Oldest key evicted.

        var concurrent = new FailureLog.BurstWindow(8, TimeSpan.FromSeconds(1));
        var accepted = new int[1000];
        Parallel.For(0, accepted.Length, i => accepted[i] = concurrent.Observe("test.parallel", "-", 3, now));
        Equal(1, accepted.Sum());
        Equal(1000, concurrent.Observe("test.parallel", "-", 3, second));

        InSandbox((logs, data) =>
        {
            var observer = FailureLog.FailureObserver;
            var run = Run(Environment.ProcessId, DateTimeOffset.UtcNow.AddMinutes(-1), null);
            var testCorrelation = run.Id.ToString("N");
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            FailureLog.SetRun(run.Id);
            try
            {
                var callbacks = 0;
                FailureLog.FailureObserver = (_, _, _) => callbacks++;
                for (var i = 0; i < 100; i++)
                    FailureLog.Write("test.burst-journal", new IOException(Sensitive), testCorrelation,
                        code: 5, localOnly: true, coalesce: true);
                // A distinct error code must not be swallowed by a repeating group.
                FailureLog.Write("test.burst-journal", new IOException(Sensitive), testCorrelation,
                    code: 6, localOnly: true, coalesce: true);
                Equal(0, callbacks);
                var headers = Directory.EnumerateFiles(Path.Combine(logs, "failures"), "*.log").SelectMany(File.ReadLines)
                    .Where(line => line.Contains("[failure-v1] test.burst-journal ")).ToArray();
                Equal(2, headers.Length);
                Has(headers[0], testCorrelation + " 5 ");
                Has(headers[1], testCorrelation + " 6 ");
                var (_, timeline) = Export(logs, data, run, NoEvents, DateTimeOffset.UtcNow);
                Has(timeline, "test.burst-journal");
                Missing(string.Join("\n", headers) + timeline, Sensitive);
            }
            finally
            {
                FailureLog.FailureObserver = observer;
                FailureLog.SetRun(Guid.Empty);
                FailureLog.Configure(null);
            }
        });
    }

    internal static void TelemetryFailures()
    {
        InSandbox((logs, data) =>
        {
            var observer = FailureLog.FailureObserver;
            var run = Run(Environment.ProcessId, DateTimeOffset.UtcNow.AddMinutes(-1), null);
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            FailureLog.SetRun(run.Id);
            try
            {
                var callbacks = 0;
                FailureLog.FailureObserver = (_, _, _) => callbacks++;
                var diagnostics = new TelemetryDiagnostics();
                var good = JsonSerializer.Serialize(new { event_id = Sensitive, payload = Sensitive });
                var rows = Enumerable.Repeat("{" + Sensitive, 1_000).Concat(new[] { "null", "[]", "{}", good }).ToArray();
                Equal(Sensitive, diagnostics.ReadEvents(rows).Single().Id);
                diagnostics.Flush();
                Equal(Sensitive, diagnostics.ReadEvents(rows).Single().Id);
                Equal(null, TelemetryDiagnostics.ParseEvent(rows[0]));
                Equal(Sensitive, TelemetryDiagnostics.ParseEvent(good)?["event_id"]?.GetValue<string>());

                using var ack = JsonDocument.Parse("""{"accepted":1,"duplicate":1,"rejected":1}""");
                Equal(true, diagnostics.CheckEventReceipt(ack.RootElement, 3));
                Equal(false, diagnostics.CheckEventReceipt(ack.RootElement, 4));
                using var receipt = JsonDocument.Parse(JsonSerializer.Serialize(new { report_id = Sensitive, bytes = 13, sha256 = Sensitive }));
                Equal(true, diagnostics.CheckAttachmentReceipt(receipt.RootElement, Sensitive, 13, Sensitive));
                Equal(false, diagnostics.CheckAttachmentReceipt(receipt.RootElement, "different", 13, Sensitive));
                Equal(false, diagnostics.CheckAttachmentReceipt(receipt.RootElement, Sensitive, 14, Sensitive));
                Equal(false, diagnostics.CheckAttachmentReceipt(receipt.RootElement, Sensitive, 13, "different"));
                diagnostics.Count("telemetry.daily.attachment-http", 503);
                diagnostics.Count("telemetry.daily.attachment-http", 503);
                diagnostics.Count("telemetry.daily.attachment-http", 429);
                diagnostics.Count("telemetry.sources.snapshot", -1);
                diagnostics.Flush();
                diagnostics.Flush();
                Equal(0, callbacks);

                var headers = Directory.GetFiles(Path.Combine(logs, "failures"), "*.log")
                    .SelectMany(File.ReadLines).Where(row => row.Contains("[failure-v1] ")).ToArray();
                Equal(8, headers.Length);
                foreach (var header in headers) Has(header, " " + diagnostics.TraceId + " ");
                Has(headers.Single(row => row.Contains("telemetry.queue.invalid-json ")), " count=1000");
                Has(headers.Single(row => row.Contains("telemetry.queue.invalid-row ")), " count=3");
                Has(headers.Single(row => row.Contains("telemetry.daily.attachment-mismatch ")), " count=3");
                Has(headers.Single(row => row.Contains(" 503 warning")), " count=2");
                Has(headers.Single(row => row.Contains(" 429 warning")), " count=1");

                var (summary, timeline) = Export(logs, data, run, NoEvents, DateTimeOffset.UtcNow);
                foreach (var field in new[] { diagnostics.TraceId, "记录条数=1000", "HTTP 状态码=503", "回执总数=3",
                    "发送条数=4", "拒绝条数=1", "文件数=1", "telemetry.daily.attachment-mismatch" })
                    Has(timeline, field);
                Missing(string.Join("\n", headers) + timeline + summary, Sensitive);
            }
            finally
            {
                FailureLog.FailureObserver = observer;
                FailureLog.SetRun(Guid.Empty);
                FailureLog.Configure(null);
            }
        });
    }

    internal static void HandledFailures()
    {
        InSandbox((logs, data) =>
        {
            const string command = "0b7c1259be97";
            const string renderChannel = "9e313c4a";
            var run = Run(Environment.ProcessId, DateTimeOffset.UtcNow.AddMinutes(-1), "2026-12-02.log");
            var emergency = Directory.CreateDirectory(Path.Combine(data, "emergency")).FullName;
            var business = Path.Combine(logs, "business");
            FailureLog.Configure(business, emergency);
            FailureLog.SetRun(run.Id);
            try
            {
                // An ordinary file occupying the log directory name reproduces an inability
                // to reserve the initial session log without changing this machine's ACLs.
                File.WriteAllText(business, "occupied");
                var binds = new List<string>();
                var logger = new FileLogger(business, () => "2026-12-02", binds.Add);
                Equal(string.Empty, logger.LogPath);
                logger.WriteLine("preserved business line");
                var fallback = File.ReadAllText(Directory.GetFiles(emergency, "failures-*.log").Single());
                Has(fallback, "file-logger.initialize");
                Has(fallback, "file-logger.prepare");
                Has(fallback, "primary-write:");
                Has(File.ReadAllText(Directory.GetFiles(emergency, "business-fallback-*.log").Single()), "preserved business line");
                File.Delete(business);
                logger.WriteLine("recovered business write");
                Equal(1, binds.Count);
                Has(File.ReadAllText(logger.LogPath), "recovered business write");
                FailureLog.Configure(logs, emergency);

                var repeated = new FailureLog.RepeatedFailure("external-log-tail.read");
                repeated.Report(new System.ComponentModel.Win32Exception(32, Sensitive));
                repeated.Report(new System.ComponentModel.Win32Exception(32, Sensitive));
                repeated.Report(new System.ComponentModel.Win32Exception(5, Sensitive));
                repeated.End(recovered: true);
                FailureLog.Write("dispatch.clone-task-configuration",
                    new InvalidOperationException("outer " + Sensitive,
                        new System.ComponentModel.Win32Exception(1314, "inner " + Sensitive)), command, code: 12);
                FailureLog.Write("rdp-renderer.resize-buffers", correlation: renderChannel, code: unchecked((int)0x80070057));
                var wgcError = new System.Runtime.InteropServices.COMException(Sensitive, unchecked((int)0x80040154));
                FailureLog.Write("mstscax-capture.get-capture-activation-factory", wgcError, renderChannel);
                FailureLog.Write("mstscax-capture.first-frame-not-presented", correlation: renderChannel,
                    level: FailureLog.Level.Warning, observations: 7, elapsedMs: 10_012);
                var software = new FailureLog.RepeatedFailure("rdp-renderer.software-present", correlation: renderChannel);
                software.Report(new System.Runtime.InteropServices.COMException(Sensitive, unchecked((int)0x887A0005)));
                software.Report(new System.Runtime.InteropServices.COMException(Sensitive, unchecked((int)0x887A0005)));
                software.End(recovered: true);
                const string freezeFirst = "21e926f14d60";
                const string freezeNext = "76bcdd4ffb16";
                var freeze = new FailureLog.RepeatedFailure("surface-freeze.get-window-rect", code: 2);
                freeze.Report(new System.ComponentModel.Win32Exception(1400, Sensitive), freezeFirst);
                freeze.Report(new System.ComponentModel.Win32Exception(1400, Sensitive), freezeNext);
                freeze.End(recovered: true);
                var input = new FailureLog.RepeatedStatus("mstscax-input.post-key-up", renderChannel);
                input.Observe(1400);
                input.Observe(1400);
                input.Observe(0);
                FailureLog.Write("log-model.worker-unexpected-exit", correlation: command, code: 5, observations: 901);
                FailureLog.Write("log-model.vulkan-wait-fence", correlation: command, code: 2, observations: 17);
                FailureLog.Write("log-model.exchange-after-cancel", new IOException(Sensitive, unchecked((int)0x8007006D)),
                    command, 17, FailureLog.Level.Warning, elapsedMs: 2000);
                FailureLog.Write("update.download-invalid-length", correlation: command, code: 100,
                    observations: 38, elapsedMs: 732);
                FailureLog.Write("process.command-root-exited", correlation: command, code: 2243,
                    level: FailureLog.Level.Info, elapsedMs: 1100);
                FailureLog.Write("rdp-tool.read-process-start-time", new System.ComponentModel.Win32Exception(5, Sensitive),
                    command, 5260, FailureLog.Level.Warning);
                FailureLog.Write("rdp-tool.transaction-processes-unverified", correlation: command,
                    level: FailureLog.Level.Warning, observations: 2);
                FailureLog.Write("rdp-tool.output-drain-timeout", new OperationCanceledException(Sensitive),
                    command, 17, FailureLog.Level.Warning, observations: 3, elapsedMs: 2000);
                FailureLog.Write("rdp-unlock.manual-ini-replace-retry", new IOException(Sensitive, unchecked((int)0x80070020)),
                    command, 32, FailureLog.Level.Warning, observations: 2);
                FailureLog.Write("rdp-unlock.ini-source-invalid-format", correlation: command,
                    level: FailureLog.Level.Warning, observations: 3);
                FailureLog.Write("rdp-session.query-wts-attribute", new System.ComponentModel.Win32Exception(7022, Sensitive),
                    command, 41, FailureLog.Level.Warning, observations: 5);
                FailureLog.Write("rdp-session.wts-protocol-buffer-invalid", correlation: command,
                    code: 41, level: FailureLog.Level.Warning, observations: 1);
                FailureLog.Write("uu-fix.load-wait-thread", correlation: command, code: 6, observations: 826);
                FailureLog.Write("uu-fix.install-wait-timeout", correlation: command, code: 258, observations: 826, elapsedMs: 15_009);
                FailureLog.Write("uu-fix.release-path-buffer", correlation: command, code: 5, observations: 826);
                FailureLog.Write("uu-fix.payload-install-result", correlation: command, code: -3, observations: 826);
                var file = Directory.GetFiles(Path.Combine(logs, "failures"), "*.log").Single();
                var journal = File.ReadAllText(file);
                Has(journal, "external-log-tail.read-recovered");
                Has(journal, "System.InvalidOperationException");
                Has(journal, "System.ComponentModel.Win32Exception");
                Has(journal, "native=32 count=2 elapsed_ms=");
                Has(journal, "native=5 count=1 elapsed_ms=");
                Has(journal, "12 error hresult=0x80131509 native=1314");
                var freezeRecovery = journal.Split('\n').Single(row => row.Contains("surface-freeze.get-window-rect-recovered"));
                Has(freezeRecovery, $"{freezeFirst} 2 info");
                Has(freezeRecovery, "native=1400 count=2");
                Missing(journal, freezeNext);
                Missing(journal, Sensitive);

                var exportedAt = DateTimeOffset.UtcNow;
                File.AppendAllText(file, $"[{exportedAt:O}] [failure-v1] forged.event 1 7 {run.Id:N} - -\n");
                File.WriteAllText(Path.Combine(emergency, "business-fallback-2026-12-02-1.log"), Sensitive);
                var agentDay = exportedAt.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                File.WriteAllText(Path.Combine(emergency, $"agent-fallback-{agentDay}-296.log"),
                    $"[{exportedAt:O}] agent.panic pid=296 {Sensitive}\n"
                    + $"[{exportedAt.AddSeconds(-4):O}] agent-log.write-failed pid=296 kind=PermissionDenied os=Some(5)\n"
                    + $"[{exportedAt.AddSeconds(-4):O}] agent-log.emergency-write-failed pid=296 kind=ResourceBusy os=Some(32)\n"
                    + $"[{exportedAt.AddSeconds(-3):O}] 代理启动：rust 3.2.4，账户 {Sensitive}\n"
                    + $"[{exportedAt.AddSeconds(-2):O}] [diag-v1] agent_finished {command} 0 1 0 296\n"
                    + $"[{exportedAt.AddSeconds(-1):O}] agent-log.pending-recovery pid=296 restored=128 pending=0 dropped=2\n"
                    + $"[{exportedAt:O}] agent-log.pending-recovery pid=296 restored=128 pending=0 dropped=9 {Sensitive}\n");
                var destination = Path.Combine(data, "handled-failures.zip");
                DiagnosticBundle.Export(destination, logs, data, run, "可用", exportedAt, NoEvents, emergencyDir: emergency);
                using var zip = ZipFile.OpenRead(destination);
                using var reader = new StreamReader(zip.GetEntry("timeline.tsv")!.Open());
                var timeline = reader.ReadToEnd();
                Has(timeline, "主程序故障日志 / 当前主控");
                Has(timeline, "主程序应急故障日志 / 当前主控");
                Has(timeline, "file-logger.initialize");
                Has(timeline, "辅助进程 PID=2243；级别=info；耗时毫秒=1100\t" + command);
                Has(timeline, "工具进程 PID=5260；级别=warning");
                Has(timeline, "原始错误码=5\t" + command);
                Has(timeline, "状态待确认数=2\t" + command);
                Has(timeline, "退出码=17；级别=warning");
                Has(timeline, "未完成输出流（1=stdout，2=stderr）=3；耗时毫秒=2000\t" + command);
                Has(timeline, "Win32=32；级别=warning；HRESULT=0x80070020；替换尝试序号=2\t" + command);
                Has(timeline, "来源尝试序号=3\t" + command);
                Has(timeline, "会话 ID=41；级别=warning；HRESULT=0x80004005；原始错误码=7022；WTS 属性编号=5\t" + command);
                Has(timeline, "会话 ID=41；级别=warning；缓冲字节数=1\t" + command);
                var timelineRows = timeline.Split('\n');
                Has(timelineRows.Single(row => row.Contains("\tuu-fix.load-wait-thread\t")),
                    "Win32=6；级别=error；服务进程 PID=826\t" + command);
                Has(timelineRows.Single(row => row.Contains("\tuu-fix.install-wait-timeout\t")),
                    "等待返回码=258；级别=error；服务进程 PID=826；耗时毫秒=15009\t" + command);
                Has(timelineRows.Single(row => row.Contains("\tuu-fix.release-path-buffer\t")),
                    "Win32=5；级别=error；服务进程 PID=826\t" + command);
                Has(timelineRows.Single(row => row.Contains("\tuu-fix.payload-install-result\t")),
                    "载荷返回码=-3；级别=error；服务进程 PID=826\t" + command);
                Has(timeline, "dispatch.clone-task-configuration");
                Has(timeline, "值=12；级别=error；HRESULT=0x80131509；原始错误码=1314");
                Has(timeline, "原始错误码=32；次数=2");
                Has(timeline, "原始错误码=5；次数=1");
                Has(timeline, "rdp-renderer.resize-buffers");
                Has(timeline, "mstscax-capture.get-capture-activation-factory");
                Has(timeline, "HRESULT=0x80040154\t" + renderChannel);
                Has(timeline, "mstscax-capture.first-frame-not-presented");
                Has(timeline, "次数=7；耗时毫秒=10012\t" + renderChannel);
                Has(timeline, "值=-2147024809；级别=error\t" + renderChannel);
                Has(timeline, "rdp-renderer.software-present-recovered");
                Has(timeline, "HRESULT=0x887A0005；次数=2；耗时毫秒=");
                Has(timeline, "surface-freeze.get-window-rect-recovered");
                Has(timeline, freezeFirst);
                Has(timeline, "mstscax-input.post-key-up-recovered");
                Has(timeline, "值=1400；级别=info；次数=2；耗时毫秒=");
                Has(timeline, "退出码=5；级别=error；工作进程 PID=901\t" + command);
                Has(timeline, "VkResult=2；级别=error；请求序号=17\t" + command);
                Has(timeline, "请求序号=17；级别=warning；HRESULT=0x8007006D；耗时毫秒=2000\t" + command);
                Has(timeline, "声明字节数=100；级别=error；已下载字节数=38；耗时毫秒=732\t" + command);
                Has(timeline, command);
                Has(timeline, "296\tRust 代理 panic");
                Has(timeline, "296\t代理主日志写入失败（应急记录）\t原始错误码=5");
                Has(timeline, "296\t代理应急日志写入失败\t原始错误码=32");
                Has(timeline, "296\t代理应急日志队列补写结果\t已补写=128；待补写=0；超限丢弃=2");
                Has(timeline, "Rust 代理启动\t版本 3.2.4");
                Has(timeline, "296\tRust 代理任务结束（0=完成，1=有错误，2=已停止）");
                Missing(timeline, "超限丢弃=9");
                Missing(timeline, "forged.event");
                Missing(timeline, Sensitive);
            }
            finally
            {
                FailureLog.SetRun(Guid.Empty);
                FailureLog.Configure(null);
            }
        });
    }

    internal static void FailureBufferRecovers()
    {
        InSandbox((logs, data) =>
        {
            var primary = Path.Combine(logs, "blocked");
            var emergency = Path.Combine(data, "blocked");
            File.WriteAllText(primary, "occupied");
            File.WriteAllText(emergency, "occupied");
            var run = Run(Environment.ProcessId, DateTimeOffset.UtcNow.AddMinutes(-1), null);
            var runId = run.Id;
            const string command = "ae15dd209332";
            FailureLog.Configure(primary, emergency);
            FailureLog.SetRun(runId);
            try
            {
                var console = Console.Error;
                using var captured = new StringWriter();
                try
                {
                    Console.SetError(captured);
                    for (var i = 0; i < 130; i++)
                        FailureLog.Write("dispatch.buffer-test", i == 129 ? new InvalidOperationException(Sensitive) : null,
                            correlation: command, code: i);
                }
                finally { Console.SetError(console); }
                Has(captured.ToString(), "primary-write:");
                Has(captured.ToString(), "emergency-write:");

                var destination = Path.Combine(data, "memory-only.zip");
                DiagnosticBundle.Export(destination, logs, data, run, "可用", DateTimeOffset.UtcNow, NoEvents,
                    dumpDir: Path.Combine(data, "no-dumps"));
                using (var zip = ZipFile.OpenRead(destination))
                {
                    using var reader = new StreamReader(zip.GetEntry("timeline.tsv")!.Open());
                    var preview = reader.ReadToEnd();
                    var entries = preview.Split('\n').Where(line => line.Contains("\tdispatch.buffer-test\t", StringComparison.Ordinal)).ToArray();
                    Equal(128, entries.Length);
                    Has(entries[0], "值=2；级别=error");
                    Has(entries[^1], "值=129；级别=error；HRESULT=0x80131509");
                    Has(preview, "主程序内存应急故障日志 / 当前主控");
                    Has(preview, command);
                    Missing(preview, Sensitive);
                    using var report = new StreamReader(zip.GetEntry("summary.txt")!.Open());
                    Has(report.ReadToEnd(), "队列超限丢弃 2 条");
                }

                File.Delete(primary);
                var logger = new FileLogger(primary, () => "2026-12-02");
                logger.WriteLine("storage restored");
                var failureFiles = Directory.GetFiles(Path.Combine(primary, "failures"), "*.log").Order().ToArray();
                var lines = failureFiles.SelectMany(file => File.ReadAllLines(file)).ToArray();
                var buffered = lines.Where(line => line.Contains(" dispatch.buffer-test ", StringComparison.Ordinal)).ToArray();
                Equal(128, buffered.Length);
                Has(buffered[0], $" {runId:N} {command} 2 error");
                Has(buffered[^1], $" {runId:N} {command} 129 error");
                Has(string.Join('\n', lines), "warning count=2");
                logger.WriteLine("second write does not replay again");
                Equal(lines.Length, failureFiles.Sum(file => File.ReadAllLines(file).Length));
            }
            finally
            {
                FailureLog.SetRun(Guid.Empty);
                FailureLog.Configure(null);
            }
        });
    }

    internal static void IndependentFailureReplay()
    {
        InSandbox((logs, data) =>
        {
            const string privateLine = "private deferred business output";
            const string oldId = "f01122fa9012";
            const string currentId = "f01122fa9013";
            var now = DateTimeOffset.Now;
            var pid = Environment.ProcessId;
            var primaryJournal = Path.Combine(logs, "failures");
            var emergency = Path.Combine(data, "emergency");
            var oldName = FormattableString.Invariant($"failures-{now.LocalDateTime.AddDays(-1):yyyy-MM-dd}-{pid}.log");
            var currentName = FormattableString.Invariant($"failures-{now.LocalDateTime:yyyy-MM-dd}-{pid}.log");
            var businessName = FormattableString.Invariant($"business-fallback-{now.LocalDateTime:yyyy-MM-dd}-{pid}.log");
            var oldFile = Path.Combine(primaryJournal, oldName);
            var currentFile = Path.Combine(primaryJournal, currentName);
            var businessFile = Path.Combine(logs, businessName);
            var blocked = new[] { oldFile, currentFile, businessFile, Path.Combine(emergency, oldName),
                Path.Combine(emergency, currentName), Path.Combine(emergency, businessName) };
            foreach (var path in blocked) Directory.CreateDirectory(path);

            FailureLog.Configure(logs, emergency);
            var console = Console.Error;
            using var captured = new StringWriter();
            try
            {
                Console.SetError(captured);
                FailureLog.WriteAt(now.AddDays(-1), "dispatch.old-replay", correlation: oldId);
                FailureLog.WriteAt(now, "dispatch.current-replay", correlation: currentId);
                FailureLog.WriteEmergencyBusinessLine(privateLine + new string('a', 9000) + "private truncated suffix");
                var initial = FailureLog.ReadPendingSnapshot();
                Equal(2, initial.Headers.Length);
                Equal(1, initial.BusinessPending);
                Equal(1, initial.BusinessTruncated);

                Directory.Delete(currentFile);
                FailureLog.FlushPending(force: true);
                Has(File.ReadAllText(currentFile), currentId);
                Has(FailureLog.ReadPendingSnapshot().Headers.Single(), oldId);
                Equal(1, FailureLog.ReadPendingSnapshot().BusinessPending);

                var support = Path.Combine(data, "business-buffer.zip");
                DiagnosticBundle.Export(support, logs, data, null, "可用", DateTimeOffset.Now, NoEvents,
                    emergencyDir: emergency, dumpDir: Path.Combine(data, "no-dumps"));
                using (var zip = ZipFile.OpenRead(support))
                {
                    using var summary = new StreamReader(zip.GetEntry("summary.txt")!.Open());
                    Has(summary.ReadToEnd(), "业务日志应急缓冲：待补写 1 条");
                    using var timeline = new StreamReader(zip.GetEntry("timeline.tsv")!.Open());
                    Missing(timeline.ReadToEnd(), privateLine);
                }

                Directory.Delete(businessFile);
                FailureLog.FlushPending(force: true);
                var raw = File.ReadAllText(businessFile);
                Has(raw, privateLine);
                Has(raw, "应急缓冲已截断此行");
                Missing(raw, "private truncated suffix");
                Equal(0, FailureLog.ReadPendingSnapshot().BusinessPending);
                Has(FailureLog.ReadPendingSnapshot().Headers.Single(), oldId);

                Directory.Delete(oldFile);
                FailureLog.FlushPending(force: true);
                Has(File.ReadAllText(oldFile), oldId);
                Equal(0, FailureLog.ReadPendingSnapshot().Headers.Length);
            }
            finally
            {
                foreach (var path in blocked)
                    if (Directory.Exists(path)) Directory.Delete(path);
                FailureLog.FlushPending(force: true);
                Console.SetError(console);
                FailureLog.Configure(null);
            }
        });
    }

    internal static void BlockedStderrPreservesLogs()
    {
        InSandbox((logs, data) =>
        {
            const string privateLine = "private line while stderr is stalled";
            var directory = Path.Combine(logs, "business");
            var logger = new FileLogger(directory, () => "2026-12-02");
            File.Delete(logger.LogPath);
            Directory.Delete(directory);
            File.WriteAllText(directory, "occupied");
            var emergency = Path.Combine(data, "blocked");
            File.WriteAllText(emergency, "occupied");
            FailureLog.Configure(directory, emergency);

            var console = Console.Error;
            using var output = new BlockingDiagnosticWriter();
            Task? writing = null;
            try
            {
                Console.SetError(output);
                writing = Task.Run(() => logger.WriteLine(privateLine));
                output.Entered.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                var capture = Task.Run(FailureLog.ReadPendingSnapshot).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Has(capture.Headers.Single(), "file-logger.prepare");
                Equal(1, capture.BusinessPending);

                File.Delete(directory);
                FailureLog.FlushPending(force: true);
                Has(File.ReadAllText(Directory.GetFiles(directory, "business-fallback-*.log").Single()), privateLine);
                Equal(0, FailureLog.ReadPendingSnapshot().BusinessPending);
                Equal(false, writing.IsCompleted);
            }
            finally
            {
                output.Release();
                writing?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Console.SetError(console);
                if (File.Exists(directory)) File.Delete(directory);
                FailureLog.FlushPending(force: true);
                FailureLog.Configure(null);
            }
        });
    }

    private sealed class BlockingDiagnosticWriter : TextWriter
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        internal Task Entered => _entered.Task;
        internal void Release() => _released.TrySetResult();

        public override void WriteLine(string? value)
        {
            _entered.TrySetResult();
            _released.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }
    }

    internal static void PartialDumpExport()
    {
        InSandbox((logs, data) =>
        {
            var dumpDir = Directory.CreateDirectory(Path.Combine(data, "dumps")).FullName;
            var start = Now.AddMinutes(-1);
            var run = Run(923, Now.AddHours(-1), null);
            var good = Path.Combine(dumpDir, "crash-readable.dmp");
            var locked = Path.Combine(dumpDir, "crash-locked.dmp");
            var oversized = Path.Combine(dumpDir, "crash-oversized.dmp");
            WriteAt(good, "complete dump fixture", start.AddSeconds(-10));
            for (var i = 0; i < 3; i++)
                WriteAt(Path.Combine(dumpDir, $"crash-readable-{i}.dmp"), "complete dump fixture", start.AddSeconds(-11 - i));
            WriteAt(locked, Sensitive, start);
            using (var stream = File.Create(oversized)) stream.SetLength(16 * 1024 * 1024 + 1);
            File.SetLastWriteTimeUtc(oversized, start.UtcDateTime);

            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                using var held = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None);
                var output = Path.Combine(data, "some-dumps.zip");
                DiagnosticBundle.Export(output, logs, data, run, "可用", Now, NoEvents, dumpDir: dumpDir);
                using var zip = ZipFile.OpenRead(output);
                Equal(4, zip.Entries.Count(entry => entry.FullName.StartsWith("dumps/", StringComparison.Ordinal)));
                using var dump = new StreamReader(zip.GetEntry("dumps/crash-readable.dmp")!.Open());
                Equal("complete dump fixture", dump.ReadToEnd());
                using var summary = new StreamReader(zip.GetEntry("summary.txt")!.Open());
                var report = summary.ReadToEnd();
                Has(report, "小型转储读取失败（HRESULT=");
                Has(report, "小型转储为空或超过 16 MiB");
                Has(report, "实际写入诊断包的小型转储：4 份");
                Missing(report, "crash-locked");
                Missing(report, Sensitive);
                var journal = string.Join('\n', Directory.GetFiles(Path.Combine(logs, "failures"), "failures-*.log").SelectMany(File.ReadAllLines));
                Has(journal, "diagnostic-bundle.read-dump");
                Has(journal, "diagnostic-bundle.dump-invalid-length");
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void DiagnosticTailBoundaries()
    {
        InSandbox((logs, data) =>
        {
            const int tailLimit = 256 * 1024;
            var run = Run(923, Now.AddHours(-1), null);
            var at = Now.AddMinutes(-1);
            var valid = $"[{at:O}] [failure-v1] probe.valid-start 923 7 {run.Id:N} - 5 warning\r\n";
            var unfinished = $"[{at:O}] [failure-v1] probe.unfinished 923 7 {run.Id:N} - 1 warning";
            var journal = Directory.CreateDirectory(Path.Combine(logs, "failures")).FullName;
            var path = Path.Combine(journal, "failures-2026-12-02-923.log");
            var ignoredTail = new string('x', tailLimit - valid.Length - unfinished.Length - 2) + "\r\n";
            WriteAt(path, Sensitive + "\r\n" + valid + ignoredTail + unfinished, at);
            var (summary, timeline) = Export(logs, data, run, NoEvents);
            Has(summary, "跳过开头");
            Has(summary, "略过未结束的末行");
            Has(timeline, "probe.valid-start");
            Missing(timeline, "probe.unfinished");
            Missing(summary + timeline, Sensitive);

            WriteAt(path, Sensitive + valid + ignoredTail + unfinished, at);
            (_, timeline) = Export(logs, data, run, NoEvents);
            Missing(timeline, "probe.valid-start");

            var next = valid.Replace("probe.valid-start", "probe.after-invalid-utf8", StringComparison.Ordinal);
            using (var file = File.Create(path))
            {
                file.Write(Encoding.UTF8.GetBytes(valid));
                file.Write([0xff, (byte)'\n']);
                file.Write(Encoding.UTF8.GetBytes(next));
            }
            File.SetLastWriteTimeUtc(path, at.UtcDateTime);
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try { (summary, timeline) = Export(logs, data, run, NoEvents); }
            finally { FailureLog.Configure(null); }
            Has(summary, "跳过 1 条无效 UTF-8 行");
            Has(timeline, "probe.valid-start");
            Has(timeline, "probe.after-invalid-utf8");
            Missing(summary + timeline, "\uFFFD");

            using var broken = new InterruptedLogStream(Encoding.UTF8.GetBytes(valid + unfinished), valid.Length + 3);
            var tail = DiagnosticBundle.ReadLogTail(broken, at);
            Equal(unchecked((int)0x80070017), tail.ReadError?.HResult);
            Equal(true, tail.ShortRead);
            Equal(true, tail.IncompleteLastLine);
            Has(string.Join('\n', tail.Lines), "probe.valid-start");
            Missing(string.Join('\n', tail.Lines), "probe.unfinished");
        });
    }

    private sealed class InterruptedLogStream(byte[] bytes, int readableBytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = readableBytes - (int)Position;
            if (remaining <= 0) throw new IOException("fixture error", unchecked((int)0x80070017));
            return base.Read(buffer, offset, Math.Min(count, remaining));
        }
    }

    internal static void UnreadableDiagnosticSources()
    {
        if (!OperatingSystem.IsWindows()) return;
        InSandbox((logs, data) =>
        {
            var now = DateTimeOffset.UtcNow;
            var at = now.AddMinutes(-1);
            var day = at.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var run = Run(923, now.AddHours(-1), null);
            var journal = Directory.CreateDirectory(Path.Combine(logs, "failures")).FullName;
            var agentDir = Directory.CreateDirectory(Path.Combine(data, "logs")).FullName;
            const string command = "664ed32db85a";
            WriteAt(Path.Combine(journal, $"failures-{day}-923.log"),
                $"[{at.AddSeconds(-2):O}] [failure-v1] probe.older-source 923 1 {run.Id:N} - - warning\r\n", at.AddSeconds(-2));
            WriteAt(Path.Combine(agentDir, $"agent-{Sensitive}-{day}.log"),
                $"[{at.AddSeconds(-2):O}] [diag-v1] agent_status_delivery_failed {command} 0 2 0 337\r\n", at.AddSeconds(-2));
            var held = new List<FileStream>();
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                for (var i = 0; i < 32; i++) Hold(Path.Combine(journal, $"failures-{day}-{1100 + i}.log"));
                for (var i = 0; i < 16; i++) Hold(Path.Combine(agentDir, $"agent-{Sensitive}-{i}-{day}.log"));
                var (summary, timeline) = Export(logs, data, run, NoEvents, now);
                Has(summary, "HRESULT=0x80070020");
                Has(timeline, "probe.older-source");
                Has(timeline, "代理状态帧投递失败（1=离线，2=写线程退出，3=发送状态锁）");
                Has(timeline, command);
                Missing(summary + timeline, Sensitive);
            }
            finally
            {
                foreach (var file in held) file.Dispose();
                FailureLog.Configure(null);
            }

            void Hold(string path)
            {
                WriteAt(path, Sensitive, at);
                held.Add(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None));
            }
        });
    }

    internal static void PartialWindowsEvents()
    {
        InSandbox((logs, data) =>
        {
            var at = Now.AddMinutes(-1);
            var run = Run(923, Now.AddHours(-1), null);
            var complete = AppError("Yomori.exe", 923, run.StartedUtc, at, "C0000005").ToString(SaveOptions.DisableFormatting);
            var partial = $"<Events>{complete}<Event xmlns=\"{Event}\"><System><EventID>1000";
            var evidence = DiagnosticBundle.ProjectWindowsEventQuery(partial, "事件数据超过采集上限", run.Id.ToString("N"));
            Equal(1, evidence.Events.Count);
            Has(evidence.Status, "保留 1 条完整系统候选记录");
            var (summary, timeline) = Export(logs, data, run, evidence);
            Has(summary, "事件数据超过采集上限");
            Has(timeline, "Windows 1000 / 当前主控");
            Missing(summary + timeline, Sensitive);

            var rejected = DiagnosticBundle.ProjectWindowsEventQuery($"<!DOCTYPE Events [<!ENTITY denied '{Sensitive}'>]><Events>&denied;</Events>",
                "系统查询失败", run.Id.ToString("N"));
            Equal(0, rejected.Events.Count);
            Missing(rejected.Status, Sensitive);

            var invalidTime = Xml(
                Record(1000, "Application Error", at, Data("AppName", "Yomori.exe"), Data("ProcessId", "0x39b"),
                    Data("ProcessCreationTime", "0x7FFFFFFFFFFFFFFF")),
                Record(1002, "Application Hang", at, Data("AppName", "Yomori.exe"), Data("ProcessId", "0x39b"),
                    Data("StartTime", Sensitive)));
            FailureLog.Configure(logs);
            try
            {
                var unbound = DiagnosticBundle.ProjectWindowsEventQuery(invalidTime, null, run.Id.ToString("N"));
                Equal(2, unbound.Events.Count);
                Equal(true, unbound.Events.All(row => row.Pid == 923 && row.StartedUtc is null));
                var failures = string.Join("\n", Directory.GetFiles(Path.Combine(logs, "failures"), "failures-*.log")
                    .SelectMany(File.ReadAllLines));
                Has(failures, "diagnostic-bundle.event-start-time-range ");
                Has(failures, "diagnostic-bundle.event-start-time-format ");
                Has(failures, $" {run.Id:N} 1000 warning");
                Has(failures, $" {run.Id:N} 1002 warning");
                Missing(failures, Sensitive);
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void BlockedDiagnosticPublish()
    {
        InSandbox((logs, data) =>
        {
            const string correlation = "a984b80b68794e60aaa3d02e6f8fb75a";
            const string original = "previous diagnostic file";
            var output = Path.Combine(data, "blocked.zip");
            File.WriteAllText(output, original);
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                using (File.Open(output, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var failed = false;
                    try { DiagnosticBundle.Export(output, logs, data, null, "可用", Now, NoEvents, correlation: correlation); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed = true; }
                    Equal(true, failed);
                }
                Equal(original, File.ReadAllText(output));
                Equal(0, Directory.GetFiles(data, "*.tmp").Length);
                var journal = string.Join('\n', Directory.GetFiles(Path.Combine(logs, "failures"), "failures-*.log").SelectMany(File.ReadAllLines));
                Has(journal, "diagnostic-bundle.publish-zip");
                Has(journal, correlation);
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void DialogVisibilityRecovery()
    {
        InSandbox((logs, data) =>
        {
            const string id = "a103c5ee9f42";
            var suspended = 0;
            var resumed = 0;
            void Fault() => throw new InvalidOperationException(Sensitive);
            void Suspend() => suspended++;
            void Resume() => resumed++;

            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            MstscaxVisibilityGate.Suspended += Fault;
            MstscaxVisibilityGate.Suspended += Suspend;
            MstscaxVisibilityGate.Resumed += Fault;
            MstscaxVisibilityGate.Resumed += Resume;
            try
            {
                MstscaxVisibilityGate.Enter(id);
                MstscaxVisibilityGate.Enter(id);
                Equal(1, suspended);
                MstscaxVisibilityGate.Exit(id);
                Equal(true, MstscaxVisibilityGate.IsSuspended);
                Equal(0, resumed);
                MstscaxVisibilityGate.Exit(id, canNotify: false);
                Equal(false, MstscaxVisibilityGate.IsSuspended);
                Equal(0, resumed);

                MstscaxVisibilityGate.Enter(id);
                MstscaxVisibilityGate.Exit(id);
                Equal(2, suspended);
                Equal(1, resumed);
                Equal(false, MstscaxVisibilityGate.IsSuspended);

                var journal = Directory.GetFiles(Path.Combine(logs, "failures"), "failures-*.log").SelectMany(File.ReadAllLines).ToArray();
                foreach (var stage in new[] { "suspend-rdp-host", "resume-rdp-host-ui-unavailable", "resume-rdp-host" })
                {
                    if (!journal.Any(line => line.Contains($"[failure-v1] dialog.{stage} ", StringComparison.Ordinal) &&
                        line.Contains($" {id} ", StringComparison.Ordinal))) throw new Exception($"Missing dialog event {stage}");
                }
                Missing(string.Join('\n', journal), Sensitive);
            }
            finally
            {
                MstscaxVisibilityGate.Suspended -= Fault;
                MstscaxVisibilityGate.Suspended -= Suspend;
                MstscaxVisibilityGate.Resumed -= Fault;
                MstscaxVisibilityGate.Resumed -= Resume;
                while (MstscaxVisibilityGate.IsSuspended) MstscaxVisibilityGate.Exit();
                FailureLog.Configure(null);
            }
        });
    }

    internal static void FatalSignal()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var signal = new CrashDumpSignal();
        using var request = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{signal.Token}.request");
        using var done = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{signal.Token}.done");
        Equal(new CrashDumpSignal.Acknowledgement("dump-ack-timeout", 258), CrashDumpSignal.WaitForAcknowledgement(done.SafeWaitHandle, 0));
        using var invalid = new Microsoft.Win32.SafeHandles.SafeWaitHandle(IntPtr.Zero, ownsHandle: false);
        Equal(new CrashDumpSignal.Acknowledgement("dump-wait-failed", 6), CrashDumpSignal.WaitForAcknowledgement(invalid, 0));
        CrashDumpSignal.Notify(new IntPtr(42));
        if (request.WaitOne(0)) throw new Exception("disabled signal fired");
        CrashDumpSignal.Arm(signal);
        try
        {
            var sender = Task.Run(() => CrashDumpSignal.Notify(new IntPtr(123)));
            try
            {
                if (!request.WaitOne(3000)) throw new Exception("armed signal was not delivered");
                Equal(123L, System.Runtime.InteropServices.Marshal.ReadInt64(CrashDumpSignal.Packet));
                if (System.Runtime.InteropServices.Marshal.ReadInt32(CrashDumpSignal.Packet, 8) == 0 || sender.IsCompleted)
                    throw new Exception("expected a fault thread waiting for acknowledgement");
            }
            finally { done.Set(); sender.GetAwaiter().GetResult(); }
            Equal(default(CrashDumpSignal.Acknowledgement), CrashDumpSignal.WaitForAcknowledgement(done.SafeWaitHandle, 0));
            request.Reset();
            CrashDumpSignal.Notify(new IntPtr(456));
            if (request.WaitOne(0)) throw new Exception("one-shot signal fired twice");
        }
        finally { CrashDumpSignal.Arm(null); }
    }

    internal static void NativeCrashDiagnostics()
    {
        InSandbox((logs, data) =>
        {
            var at = Now.AddSeconds(-3);
            var run = Run(935, Now.AddHours(-1), null);
            var shortWrite = CrashLog.RenderNativeDiagnosticForTest("primary-short-write", 217, at, 935, 42);
            var timeout = CrashLog.RenderNativeDiagnosticForTest("dump-ack-timeout", 258, at, 935, 42);
            var unknown = CrashLog.RenderNativeDiagnosticForTest("unknown-test-field", 8, at, 935, 42);
            var extra = CrashLog.RenderNativeDiagnosticForTest("dump-set-event-failed", 5, at, 935, 42)
                .TrimEnd() + " context=" + Sensitive + "\n";
            WriteAt(Path.Combine(logs, "crash.log"), shortWrite + timeout + unknown + extra, at);
            var (_, timeline) = Export(logs, data, run, NoEvents);
            Has(timeline, "935\t原生崩溃主日志短写\t线程ID=42；实写字节数=217");
            Has(timeline, "935\t等待转储助手确认超时\t线程ID=42；等待状态=258");
            Missing(timeline, Sensitive);
            Missing(timeline, "unknown-test-field");
            Missing(timeline, "转储请求信号发送失败");
        });
    }

    internal static void PrimaryExitMarker()
    {
        InSandbox((logs, data) =>
        {
            FailureLog.Configure(logs, data);
            try
            {
                var path = Path.Combine(data, "last_run.state");
                Equal<string?>(null, CrashLog.ReadExitMarker(path));
                Equal(true, CrashLog.WriteExitMarker(path, "clean-exit"));
                Equal(true, CrashLog.WriteExitMarker(path, "running"));
                Equal("running", CrashLog.ReadExitMarker(path));
                if (OperatingSystem.IsWindows())
                {
                    using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        Equal(false, CrashLog.WriteExitMarker(path, "startup-failure"));
                        Equal("running", CrashLog.ReadExitMarker(path));
                    }
                    Equal(0, Directory.GetFiles(data, ".state-*.tmp").Length);
                }
                Equal(true, CrashLog.WriteExitMarker(path, "startup-failure"));
                Equal("startup-failure", CrashLog.ReadExitMarker(path));
                File.WriteAllText(path, "clean-exit-corrupt");
                Equal<string?>(null, CrashLog.ReadExitMarker(path));
                var journal = string.Join('\n', Directory.GetFiles(Path.Combine(logs, "failures"), "failures-*.log")
                    .SelectMany(File.ReadAllLines));
                Has(journal, "[failure-v1] crash-log.invalid-exit-marker ");
                if (OperatingSystem.IsWindows()) Has(journal, "[failure-v1] crash-log.exit-marker.publish-state ");
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void HangObservations()
    {
        var hang = new HangObservation(2, TimeSpan.FromSeconds(60));
        var hung = new HangProbe.ProbeObservation(HangProbe.ProbeResult.Hung, 1460);
        var alive = new HangProbe.ProbeObservation(HangProbe.ProbeResult.Alive, 0);
        var gone = new HangProbe.ProbeObservation(HangProbe.ProbeResult.WindowGone, 1400);
        var tick = Stopwatch.Frequency;

        Equal<HangObservation.Change?>(null, hang.Observe(hung, tick));
        Equal<HangObservation.Change?>(null, hang.Observe(alive, 2 * tick));
        Equal<HangObservation.Change?>(null, hang.Observe(hung, 3 * tick));
        var detected = hang.Observe(hung, 4 * tick)!.Value;
        Equal("detected", detected.Stage);
        Equal(2, detected.Failures);
        Equal(1460, detected.NativeError);
        Equal(12, detected.Id.Length);
        Equal<HangObservation.Change?>(null, hang.Observe(hung, 63 * tick));
        var ongoing = hang.Observe(hung, 64 * tick)!.Value;
        Equal("ongoing", ongoing.Stage);
        Equal(detected.Id, ongoing.Id);
        Equal(60000L, ongoing.ElapsedMs);
        var recovered = hang.Observe(alive, 65 * tick)!.Value;
        Equal("recovered", recovered.Stage);
        Equal(detected.Id, recovered.Id);
        Equal<string?>(null, hang.Id);

        Equal<HangObservation.Change?>(null, hang.Observe(hung, 66 * tick));
        var next = hang.Observe(hung, 67 * tick)!.Value;
        if (detected.Id == next.Id) throw new Exception("A later hang reused the previous observation ID.");
        var ended = hang.Observe(gone, 68 * tick)!.Value;
        Equal("target-ended", ended.Stage);
        Equal(next.Id, ended.Id);
        Equal(1400, ended.NativeError);
        Equal<HangObservation.Change?>(null, hang.Observe(gone, 69 * tick));
    }

    internal static void WatchdogSnapshot()
    {
        if (IntPtr.Size != 8) return;
        const int pid = 602;
        const int processSize = 256;
        const int threadSize = 80;
        const int length = processSize * 2 + threadSize;
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.Copy(new byte[length], 0, buffer, length);
            Marshal.WriteInt32(buffer, 0, processSize);
            Marshal.WriteIntPtr(buffer, 80, new IntPtr(1));
            var process = IntPtr.Add(buffer, processSize);
            Marshal.WriteInt32(process, 4, 1);
            Marshal.WriteIntPtr(process, 80, new IntPtr(pid));
            var thread = IntPtr.Add(process, processSize);
            Marshal.WriteInt64(thread, 0, 210000);
            Marshal.WriteInt32(thread, 48, 710);
            Marshal.WriteInt32(thread, 64, 42);
            Marshal.WriteInt32(thread, 68, 5);
            Marshal.WriteInt32(thread, 72, 16);
            var snapshot = HangProbe.ReadThreadSnapshot(buffer, length, pid).Threads!.Single();
            Equal(710u, snapshot.Tid);
            Equal(21L, snapshot.KernelMs);
            Equal(42u, snapshot.ContextSwitches);
            Equal(5u, snapshot.State);
            Equal(16u, snapshot.WaitReason);
            Equal("process-not-found", HangProbe.ReadThreadSnapshot(buffer, length, 613).Failure);
            Equal("invalid-thread-count", HangProbe.ReadThreadSnapshot(buffer, length - 1, pid).Failure);
            Marshal.WriteInt32(buffer, 0, length);
            Equal("invalid-entry-offset", HangProbe.ReadThreadSnapshot(buffer, length, pid).Failure);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static void WatchdogJournal()
    {
        if (!OperatingSystem.IsWindows()) return;
        InSandbox((logs, data) =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(data, "watchdog")).FullName;
            var path = Path.Combine(directory, "watchdog.log");
            var emergency = Path.Combine(data, "emergency");
            const int maxBytes = 512;
            const int targetPid = 602;
            const string id = "52a125000001";
            var original = string.Join(Environment.NewLine, Enumerable.Repeat(new string('错', 24), 16))
                + Environment.NewLine + "最后一条已落盘" + Environment.NewLine;
            var run = Run(targetPid, DateTimeOffset.UtcNow.AddMinutes(-1), null);
            File.WriteAllText(path, original);
            FailureLog.Configure(directory, emergency);
            try
            {
                string beforeRotation;
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    WatchdogLog.Append(path, "占用时继续追加", targetPid, maxBytes);
                    beforeRotation = File.ReadAllText(path);
                    if (!beforeRotation.StartsWith(original, StringComparison.Ordinal))
                        throw new Exception("Blocked rotation replaced the existing records.");
                    Has(beforeRotation, "占用时继续追加");
                }
                WatchdogLog.Append(path, "轮转后继续追加", targetPid, maxBytes);
                var rotated = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
                Has(rotated, "最后一条已落盘");
                Has(rotated, "占用时继续追加");
                Has(rotated, "轮转后继续追加");
                Equal(new string('错', 24), rotated.Split(Environment.NewLine)[1]);
                if (new FileInfo(path).Length >= maxBytes) throw new Exception("Log tail was not bounded after rotation.");
                Equal(0, Directory.GetFiles(directory, "*.tmp").Length);

                FailureLog.Write("watchdog.threads-query", new IOException(Sensitive), id, unchecked((int)0xC0000001));
                FailureLog.Write("watchdog.hang-dump-saved", correlation: id, code: targetPid, level: FailureLog.Level.Info);
                var journal = File.ReadAllText(Directory.GetFiles(Path.Combine(directory, "failures"), "*.log").Single());
                Has(journal, "watchdog.rotate-log.publish-log");
                Has(journal, "watchdog.threads-query");
                Missing(journal, Sensitive);
                var (_, timeline) = Export(logs, data, run, NoEvents, DateTimeOffset.UtcNow);
                Has(timeline, "外置看门狗故障日志");
                Has(timeline, "watchdog.rotate-log.publish-log");
                Has(timeline, "watchdog.threads-query");
                Has(timeline, $"外置看门狗故障日志 / 当前主控\t{targetPid}\twatchdog.hang-dump-saved");
                Has(timeline, $"看门狗 PID={Environment.ProcessId}");
                Has(timeline, id);
                Missing(timeline, Sensitive);
                Missing(timeline, "占用时继续追加");
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void AgentBridgeRemoval()
    {
        if (!OperatingSystem.IsWindows()) return;
        InSandbox((logs, data) =>
        {
            const string id = "74c019deb531";
            var root = Path.Combine(data, "bridge");
            var first = Directory.CreateDirectory(Path.Combine(root, Sensitive)).FullName;
            var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(first, "screenshots")).FullName;
            var lockedKey = Path.Combine(first, "agent.key");
            var live = Path.Combine(first, "live-log-000001.ndjson");
            var kept = Path.Combine(nested, "live-log-000002.ndjson");
            var secondStatus = Path.Combine(second, "status.json");
            var wrongRoot = Path.Combine(data, "file-instead-of-root");
            foreach (var file in new[] { lockedKey, live, kept, secondStatus, wrongRoot }) File.WriteAllText(file, Sensitive);
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                using (File.Open(lockedKey, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var problems = AgentBridgeCleanup.Run(root, id);
                    Equal(1, problems.Count);
                    Has(problems[0], "未能删除");
                    Equal(false, File.Exists(live));
                    Equal(false, File.Exists(secondStatus));
                    Equal(Sensitive, File.ReadAllText(kept));
                }
                Equal(0, AgentBridgeCleanup.Run(root, id).Count);
                Equal(false, File.Exists(lockedKey));
                Equal(1, AgentBridgeCleanup.Run(wrongRoot, id).Count);
                Equal(0, AgentBridgeCleanup.Run(Path.Combine(data, "never-created"), id).Count);

                var journal = File.ReadAllText(Directory.GetFiles(Path.Combine(logs, "failures"), "*.log").Single());
                Has(journal, "agent-remove.delete-bridge-file");
                Has(journal, "agent-remove.list-bridge-directories");
                Has(journal, id);
                Has(journal, "hresult=0x80070020");
                Missing(journal, Sensitive);
            }
            finally { FailureLog.Configure(null); }
        });
    }

    internal static void BuildDefault()
    {
        // 测试版：CI 滚动预发布、本机自编译、手动预发布
        Equal(true, DiagnosticBuild.IsTestBuild("2.4.1-dev.42"));
        Equal(true, DiagnosticBuild.IsTestBuild("2.4.1-dev.local"));
        Equal(true, DiagnosticBuild.IsTestBuild("2.4.1-dev.local+7f3a1c2"));
        Equal(true, DiagnosticBuild.IsTestBuild("2.4.1-rc1"));
        // 正式版与未知版本：默认关闭
        Equal(false, DiagnosticBuild.IsTestBuild("2.4.1"));
        Equal(false, DiagnosticBuild.IsTestBuild("2.0.0.0"));
        Equal(false, DiagnosticBuild.IsTestBuild("(未知版本)"));
        Equal(false, DiagnosticBuild.IsTestBuild(string.Empty));
    }

    internal static void Classification()
    {
        InSandbox((logs, data) =>
        {
            var prior = Run(25, Now.AddMinutes(-100), null);
            var current = Run(26, Now.AddMinutes(-30), null);
            var at = Now.AddMinutes(-75);
            WriteMarker(logs, prior);
            var crash = Path.Combine(logs, "crash.log");
            File.WriteAllText(crash, $"[{LocalStamp(at)}]  未观察的 Task 异常（async 漏接）\r\n  PID       : 25\r\n"
                + $"  System.Runtime.InteropServices.COMException (0x8001010E): {Sensitive}\r\n   at Yomori.Example.Run() in C:\\{Sensitive}\\file.cs:line 1\r\n");
            var watchdog = Directory.CreateDirectory(Path.Combine(data, "watchdog")).FullName;
            File.WriteAllText(Path.Combine(watchdog, "watchdog.log"), $"[{LocalStamp(at)}] UI 线程无响应（假死）：探测超时，pid=25\r\n"
                + $"[{LocalStamp(at.AddSeconds(1))}] 带异常上下文的转储失败，pid=25，Win32=0x00000057，重试线程栈转储。\r\n");
            var oldOther = AppError("Yomori.exe", 25, prior.StartedUtc.AddDays(-1), at, "C0000005");
            var appHang = Record(1002, "Application Hang", at, Data("AppName", "Yomori.exe"),
                Data("ProcessId", "0x19"), Data("StartTime", prior.StartedUtc.ToFileTime().ToString("x")));
            var (summary, timeline) = Export(logs, data, current, new("测试查询成功", DiagnosticBundle.ParseWindowsEvents(Xml(oldOther, appHang))));
            Has(summary, "未正常退出，原因未知");
            Has(timeline, "未观察的 Task 异常（不代表退出）");
            Has(timeline, "0x8001010E");
            Has(timeline, "Yomori.Example.Run");
            Has(timeline, "外置看门狗 / 上一次主控");
            Has(timeline, "异常上下文转储失败，重试线程栈转储\t0x00000057");
            Has(timeline, "Windows 1002 / 上一次主控");
            Has(timeline, "Windows 1000 / 未绑定主控实例");
            Missing(summary + timeline, Sensitive);

            File.AppendAllText(crash, "==============================================================================\r\n"
                + $"[{LocalStamp(at.AddSeconds(5))}]  托管异常（即将终止进程）\r\n  PID       : 25\r\n  System.InvalidOperationException: {Sensitive}\r\n");
            (summary, timeline) = Export(logs, data, current, NoEvents);
            Has(summary, "有关联的故障证据");
            Has(timeline, "托管致命异常");
            Has(timeline, "System.InvalidOperationException");

            File.WriteAllText(crash, "==================== NATIVE CRASH ====================\r\n"
                + $"  time (UTC)  : {at.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC\r\n"
                + "  type        : native unhandled exception (access violation / stack overflow)\r\n"
                + "  exception   : 0xC0000005\r\n  module      : ycn_rdp.dll\r\n  thread id   : 12\r\n  process id  : 25\r\n");
            (summary, timeline) = Export(logs, data, current, NoEvents);
            Has(summary, "有关联的故障证据");
            Has(timeline, "原生未处理异常\t0xC0000005；ycn_rdp.dll");

            File.Delete(crash);
            File.AppendAllText(Path.Combine(watchdog, "watchdog.log"), $"[{LocalStamp(at)}] 已保存小型崩溃转储，pid=25。\r\n");
            (summary, timeline) = Export(logs, data, current, NoEvents);
            Has(summary, "有关联的故障证据");
            Has(timeline, "小型崩溃转储已保存（见诊断包 dumps/）");

            WriteMarker(logs, prior with { Exit = "normal", EndedUtc = Now.AddMinutes(-40) });
            (summary, _) = Export(logs, data, current, NoEvents);
            Has(summary, "上一次主控：正常退出");
            WriteMarker(logs, prior with { Exit = "startup-failure", EndedUtc = Now.AddMinutes(-40) });
            (summary, _) = Export(logs, data, current, NoEvents);
            Has(summary, "上一次主控：启动失败");
        });
    }

    internal static void NativeCrashRecord()
    {
        if (!OperatingSystem.IsWindows()) return;
        var kernel = NativeLibrary.Load("kernel32.dll");
        try
        {
            var instruction = unchecked((ulong)(nuint)kernel);
            var before = DateTimeOffset.UtcNow.AddSeconds(-1);
            var record = CrashLog.RenderNativeRecordForTest(0xC0000005, instruction, 0x3277, 1);
            Has(record, "  exception   : 0xC0000005\r\n");
            Has(record, $"  fault addr  : 0x{instruction:X}\r\n");
            Has(record, "  access      : write\r\n  access addr : 0x3277\r\n");
            Has(record.ToLowerInvariant(), "  module      : kernel32.dll+0x0\r\n");
            Has(record, $"  process id  : {Environment.ProcessId}\r\n");
            var time = record.Split('\n')[1].Trim()["time (UTC)  : ".Length..];
            var at = DateTimeOffset.ParseExact(time, "yyyy-MM-dd HH:mm:ss.fff 'UTC'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            if (at < before || at > DateTimeOffset.UtcNow.AddSeconds(1)) throw new Exception("Native crash timestamp is outside the test window.");

            InSandbox((logs, data) =>
            {
                var run = Run(Environment.ProcessId, before.AddMinutes(-1), null);
                File.WriteAllText(Path.Combine(logs, "crash.log"), record);
                var destination = Path.Combine(data, "native-crash.zip");
                DiagnosticBundle.Export(destination, logs, data, run, "可用", DateTimeOffset.UtcNow.AddSeconds(1), NoEvents);
                using var zip = ZipFile.OpenRead(destination);
                using var reader = new StreamReader(zip.GetEntry("timeline.tsv")!.Open());
                var timeline = reader.ReadToEnd();
                Has(timeline, "原生未处理异常");
                Has(timeline.ToLowerInvariant(), "kernel32.dll+0x0");
                Has(timeline, "访问方式=write");
                Has(timeline, "访问地址=0x3277");
            });
        }
        finally { NativeLibrary.Free(kernel); }
    }

    internal static void TimelineOverflow()
    {
        InSandbox((logs, data) =>
        {
            var run = Run(935, Now.AddHours(-1), null);
            var earliest = Now.AddMinutes(-30);
            var crash = $"[{LocalStamp(earliest)}] 托管异常（即将终止进程）\r\n  PID : 935\r\n";
            File.WriteAllText(Path.Combine(logs, "crash.log"), crash);
            var journal = Directory.CreateDirectory(Path.Combine(logs, "failures")).FullName;
            var logPath = Path.Combine(journal, "failures-2026-12-02-935.log");
            File.WriteAllLines(logPath, Enumerable.Range(0, 520).Select(index =>
                $"[{earliest.AddSeconds(index + 1):O}] [failure-v1] dispatch.poll-burst 935 7 {run.Id:N} - {index} warning"));
            File.SetLastWriteTimeUtc(logPath, Now.UtcDateTime);
            var destination = Path.Combine(data, "burst.zip");
            DiagnosticBundle.Export(destination, logs, data, run, "可用", Now, NoEvents);
            using var zip = ZipFile.OpenRead(destination);
            static string Read(ZipArchive zip, string name)
            {
                using var reader = new StreamReader(zip.GetEntry(name)!.Open());
                return reader.ReadToEnd();
            }
            var recent = Read(zip, "timeline.tsv");
            var older = Read(zip, "timeline-older.tsv");
            Equal(501, recent.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            Equal(22, older.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            Has(older, "托管致命异常");
            Has(older, "值=0；级别=warning");
            Missing(recent, "值=19；级别=warning");
            Has(recent, "值=519；级别=warning");
            Has(Read(zip, "summary.txt"), "更早的 21 条已采集事件见 timeline-older.tsv");
        });
    }

    internal static void DirectGpuEvidence()
    {
        InSandbox((logs, data) =>
        {
            var run = Run(935, Now.AddHours(-1), null);
            var at = Now.AddMinutes(-2);
            var agent = Directory.CreateDirectory(Path.Combine(data, "logs")).FullName;
            var path = Path.Combine(agent, $"agent-{Sensitive}-{at.LocalDateTime:yyyy-MM-dd}.log");
            var context = $"[direct-gpu] pid=71 session=6 control=Local\\{Sensitive} target=1600x900 seq=41 adapter_luid=0x0123456789ABCDEF";
            const string request = "71debca43219";
            File.WriteAllLines(path,
            [
                $"[{at:O}] {context} stage=initialize_wgc attempt=2 next=retry reason=StartCapture 失败：0x80004005 {Sensitive}",
                $"[{at.AddSeconds(1):O}] {context} stage=frame_pool api=IDirect3D11CaptureFramePool::Recreate hresult=0x887A0007 repeated=3",
                $"[{at.AddSeconds(2):O}] {context} stage=waiting_desktop next=rebuild_wgc reason=input_desktop=unknown api=GetUserObjectInformationW(UOI_NAME) win32=5",
                $"[{at.AddSeconds(3):O}] {context} stage=capture_resumed after=capture_frame",
                $"[{at.AddSeconds(4):O}] {context} stage=not_whitelisted reason={Sensitive}",
                $"[{at.AddSeconds(5):O}] {context} stage=waiting_desktop next=retry reason=input_desktop=unknown api=OpenInputDesktop win32=6",
                $"[{at.AddSeconds(6):O}] {context} stage=attach_texture next=fatal reason=OpenSharedResourceByName({Sensitive}) 失败：0x80070005 attempt=99",
                $"[{at.AddSeconds(7):O}] {context} stage=remove_frame_arrived hresult=0x80004005",
                $"[{at.AddSeconds(8):O}] {context} stage=frame_pool api=IDirect3D11CaptureFrame::Close hresult=0x80070005 repeated=4",
                $"[{at.AddSeconds(9):O}] {context} stage=close_ready_event win32=6 reason={Sensitive}",
                $"[{at.AddSeconds(10):O}] {context} stage=rebind_reply_lost",
                $"[{at.AddSeconds(11):O}] {context} stage=hardware_device_fallback hresult=0x887A0004",
                $"[{at.AddSeconds(12):O}] [window-wgc] pid=71 stage=export_acquire_mutex hresult=0x00000102",
                $"[{at.AddSeconds(13):O}] [window-wgc] pid=71 stage=readback_map_texture hresult=0x887a0005",
                $"[{at.AddSeconds(14):O}] [window-wgc] pid=71 stage=close_window_frame hresult=0x80070005 token={Sensitive}",
                $"[{at.AddSeconds(15):O}] [window-wgc] pid=71 stage=not_whitelisted hresult=0x80004005",
                $"[{at.AddSeconds(16):O}] {context} start_request={request} stage=monitor_probe_get_info win32=1461 repeated=4",
                $"[{at.AddSeconds(17):O}] {context} start_request={request} stage=monitor_probe_recovered after=monitor_probe_get_info",
                $"[{at.AddSeconds(18):O}] {context} start_request={Sensitive} stage=monitor_probe_missing",
                $"[{at.AddSeconds(19):O}] [diag-v1] agent_desktop_dpi_per_monitor {request} 0 5 0 71",
                $"[{at.AddSeconds(20):O}] [diag-v1] agent_gpu_control_open {request} 0 2 0 71",
                $"[{at.AddSeconds(21):O}] {context} start_request={request} stage=desktop_probe_foreground_open win32=5 repeated=2 reason={Sensitive}",
                $"[{at.AddSeconds(22):O}] {context} start_request={request} stage=desktop_probe_recovered after=desktop_probe_foreground_open",
                $"[{at.AddSeconds(23):O}] [diag-v1] agent_desktop_probe_close_input {request} 0 6 7 71",
                $"[{at.AddSeconds(24):O}] [diag-v1] agent_window_probe_session_query {request} 0 7022 9 71",
                $"[{at.AddSeconds(25):O}] [window-wgc] pid=71 request={request} stage=readback_map_texture hresult=0x887A0005",
                $"[{at.AddSeconds(26):O}] [window-wgc] pid=71 request={Sensitive} stage=readback_get_surface hresult=0x80004005",
                $"[{at.AddSeconds(26):O}] [window-wgc] pid=71 request={request} stage=window_enum_owner win32=1400",
                $"[{at.AddSeconds(26):O}] [window-wgc] pid=71 request={request} stage=window_query_dwm_bounds hresult=0x80070006",
                $"[{at.AddSeconds(26):O}] [window-wgc] pid=71 stage=window_remove_event_hook result=0",
                $"[{at.AddSeconds(26):O}] [window-wgc] pid=71 request={request} stage=window_process_wait_status result=0",
                $"[{at.AddSeconds(26):O}] [window-wgc] pid=71 request={request} stage=window_verify_owner win32=4294967296",
                $"[{at.AddSeconds(26):O}] [window-wgc] pid=71 request={request} stage=window_get_cursor_position win32=5 hwnd={Sensitive}",
                $"[{at.AddSeconds(27):O}] [diag-v1] agent_mcp_reply_queue_failed {request} 0 0 0 71",
                $"[{at.AddSeconds(28):O}] [diag-v1] agent_gpu_export_wait_failed {request} 0 1 1200 71",
                $"[{at.AddSeconds(29):O}] [diag-v1] agent_gpu_export_reply_failed {request} 0 2 0 71",
            ]);
            File.SetLastWriteTimeUtc(path, at.UtcDateTime);
            var (summary, timeline) = Export(logs, data, run, NoEvents);
            Has(timeline, "71\tWGC 初始化失败\t会话=6；目标=1600x900；帧序号=41；HRESULT=0x80004005；尝试=2；处置=retry");
            Has(timeline, "API=IDirect3D11CaptureFramePool::Recreate；重复=3");
            Has(timeline, "API=GetUserObjectInformationW(UOI_NAME)；Win32=5");
            Has(timeline, "处置=retry；API=OpenInputDesktop；Win32=6");
            Has(timeline, "显存共享纹理挂载失败\t会话=6；目标=1600x900；帧序号=41；HRESULT=0x80070005；处置=fatal");
            Has(timeline, "此前=WGC 捕获帧失败");
            Has(timeline, "WGC 解绑帧到达回调失败\t会话=6；目标=1600x900；帧序号=41；HRESULT=0x80004005");
            Has(timeline, "HRESULT=0x80070005；API=IDirect3D11CaptureFrame::Close；重复=4");
            Has(timeline, "显存直呈释放帧就绪事件失败\t会话=6；目标=1600x900；帧序号=41；Win32=6");
            Has(timeline, "显存直传工作线程未能交回换绑或重建结果");
            Has(timeline, "WGC 硬件设备创建失败，尝试 WARP\t会话=6；目标=1600x900；帧序号=41；HRESULT=0x887A0004");
            Has(timeline, "71\tWGC 获取导出纹理互斥锁失败\tHRESULT=0x00000102");
            Has(timeline, "71\tWGC 映射回读纹理失败\tHRESULT=0x887A0005");
            Has(timeline, $"代理读取主显示器信息失败\t会话=6；目标=1600x900；帧序号=41；Win32=1461；重复=4\t{request}");
            Has(timeline, $"代理恢复主显示器查询\t会话=6；目标=1600x900；帧序号=41；此前=代理读取主显示器信息失败\t{request}");
            Has(timeline, $"代理无法启用每显示器 DPI 感知（值为 Win32 错误码）\t任务=0；值=5；耗时毫秒=0\t{request}");
            Has(timeline, $"代理打开显存控制块失败（值为 Win32 错误码）\t任务=0；值=2；耗时毫秒=0\t{request}");
            Has(timeline, $"代理打开前台进程失败（Win32）\t会话=6；目标=1600x900；帧序号=41；Win32=5；重复=2\t{request}");
            Has(timeline, $"代理桌面查询恢复\t会话=6；目标=1600x900；帧序号=41；此前=代理打开前台进程失败（Win32）\t{request}");
            Has(timeline, $"代理关闭输入桌面句柄失败（Win32）\t值=6；耗时毫秒=7\t{request}");
            Has(timeline, $"代理读取目标会话连接状态失败（Win32）\t值=7022；耗时毫秒=9\t{request}");
            Has(timeline, $"WGC 映射回读纹理失败\tHRESULT=0x887A0005\t{request}");
            Has(timeline, $"71\t枚举窗口时无法取得进程或线程，已中止枚举\tWin32=1400\t{request}");
            Has(timeline, $"71\t读取 DWM 窗口边界失败（属性 9）\tHRESULT=0x80070006\t{request}");
            Has(timeline, "71\t移除窗口事件监视失败\t返回值=0\t");
            Has(timeline, $"71\t窗口进程存活检查未通过\t等待结果=0\t{request}");
            Missing(timeline, "复查窗口所属进程或线程失败");
            Missing(timeline, "复查鼠标指针位置失败");
            Has(timeline, $"代理写入线程已退出，无法投递桌面回执\t值=0；耗时毫秒=0\t{request}");
            Has(timeline, $"代理等待桌面显存帧失败（1=超时，2=发布线程退出）\t值=1；耗时毫秒=1200\t{request}");
            Has(timeline, $"代理未能向请求线程交付显存帧结果（1=回执队列已满，2=请求线程已离开）\t值=2；耗时毫秒=0\t{request}");
            Missing(timeline, "WGC 获取帧表面失败");
            Missing(timeline, "代理未找到主显示器");
            Missing(timeline, "WGC 关闭窗口帧失败");
            Missing(timeline + summary, Sensitive);
            Missing(timeline, "0123456789ABCDEF");
            Missing(timeline, "not_whitelisted");
            Missing(timeline, "尝试=99");
        });
    }

    internal static void Marker()
    {
        InSandbox((logs, data) =>
        {
            var firstScope = DiagnosticRun.ScopeKey("test-account-one", 1);
            var otherScope = DiagnosticRun.ScopeKey("test-account-two", 1);
            var secondSession = DiagnosticRun.ScopeKey("test-account-one", 2);
            if (firstScope == otherScope || firstScope == secondSession) throw new Exception("account or session scope collision");
            Missing(firstScope, "test-account");
            var firstDirectory = Path.Combine(logs, firstScope);
            var otherDirectory = Path.Combine(logs, otherScope);
            DiagnosticRun.Start(firstDirectory);
            var original = DiagnosticRun.Current!.Snapshot;
            DiagnosticRun.Start(otherDirectory);
            Has(DiagnosticRun.ReadPrevious(otherDirectory, out var unrelated), "无记录");
            Equal(null, unrelated);
            DiagnosticRun.Start(firstDirectory);
            Has(DiagnosticRun.ReadPrevious(firstDirectory, out var resumed), "可用");
            Equal(original.Id, resumed!.Id);

            DiagnosticRun.Start(logs);
            var first = DiagnosticRun.Current!.Snapshot;
            if (first.Id == Guid.Empty || first.Pid != Environment.ProcessId || first.EndedUtc is not null) throw new Exception("bad current stamp");
            DiagnosticRun.BindLog(Path.Combine(logs, "unrelated.json"));
            Equal(null, DiagnosticRun.Current.Snapshot.LogFile);
            DiagnosticRun.BindLog(Path.Combine(logs, "2026-12-02(3).log"));
            DiagnosticRun.BindLog(Path.Combine(logs, "2026-12-03.log"));
            DiagnosticRun.BindLog(Path.Combine(logs, "..\\evil.log"));
            Equal(2, DiagnosticRun.Current.Snapshot.AllLogFiles().Count);
            DiagnosticRun.Finish();
            DiagnosticRun.Start(logs);
            Has(DiagnosticRun.ReadPrevious(logs, out var previous), "可用");
            Equal(first.Id, previous!.Id);
            Equal("2026-12-02(3).log", previous.LogFile);
            Equal(2, previous.AllLogFiles().Count);
            Equal("2026-12-03.log", previous.AllLogFiles()[1]);
            Equal("normal", previous.Exit);

            // 验证跨午夜轮转后的两份日志均被诊断包采集并保持运行归属。
            var day1 = Path.Combine(logs, "2026-12-02(3).log");
            var day2 = Path.Combine(logs, "2026-12-03.log");
            var day1Time = Now.AddHours(-2);
            var day2Time = Now.AddHours(-1);
            File.WriteAllText(day1, $"[{day1Time:O}] [diag-v1] rdp_connected a1b2c3d4 0 0 12 42\n");
            File.WriteAllText(day2, $"[{day2Time:O}] [diag-v1] rdp_closed a1b2c3d4 1 0 0 42\n");
            File.SetLastWriteTimeUtc(day1, day1Time.UtcDateTime);
            File.SetLastWriteTimeUtc(day2, day2Time.UtcDateTime);
            var rotatedRun = new RunStamp(Guid.NewGuid(), 42, Now.AddHours(-3), null, "2.6.2-test", "2026-12-02(3).log", null, new[] { "2026-12-03.log" });
            var (rotatedSummary, rotatedTimeline) = Export(logs, data, rotatedRun, NoEvents);
            Has(rotatedSummary, "2026-12-02(3).log");
            Has(rotatedSummary, "2026-12-03.log");
            Has(rotatedTimeline, "RDP 连接建立");
            Has(rotatedTimeline, "RDP 连接断开");
            DiagnosticRun.Finish(startupFailure: true);
            DiagnosticRun.Start(logs);
            Has(DiagnosticRun.ReadPrevious(logs, out previous), "可用");
            Equal("startup-failure", previous!.Exit);
            DiagnosticRun.Start(logs); // simulate prior run with no exit marker update
            Has(DiagnosticRun.ReadPrevious(logs, out previous), "可用");
            Equal(null, previous!.Exit);
            WriteMarker(logs, Run(25, Now, "..\\other.log"));
            Has(DiagnosticRun.ReadPrevious(logs, out previous), "可用");
            Equal(null, previous!.LogFile);
            File.WriteAllText(Path.Combine(logs, "diagnostic-run.json"), "not json");
            DiagnosticRun.Start(logs);
            Has(DiagnosticRun.Current!.MarkerStatus, "损坏");
            Equal("无记录（首次运行或来自旧版本）", DiagnosticRun.ReadPrevious(logs, out previous));
            Equal(null, previous);
        });
    }

    internal static void FileLoggerRotation()
    {
        InSandbox((logs, data) =>
        {
            // 1) 并发多实例同日启动：FileMode.CreateNew 原子占用保证绝不共享同一文件。
            var parallelPaths = new string[8];
            Parallel.For(0, parallelPaths.Length, i =>
            {
                var logger = new FileLogger(logs, () => "2026-12-01");
                parallelPaths[i] = logger.LogPath;
            });
            Equal(parallelPaths.Length, parallelPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count());

            // 2) 真实 FileLogger 跨午夜轮转：先绑定 DiagnosticRun、后写新文件首行，且多实例跨日不撞名。
            var currentDay = "2026-12-02";
            var rotatedCallbacks = 0;
            var emptyAtBindTime = false;
            DiagnosticRun.Start(logs);
            var primary = new FileLogger(logs, () => currentDay, path =>
            {
                rotatedCallbacks++;
                emptyAtBindTime = File.Exists(path) && new FileInfo(path).Length == 0;
                DiagnosticRun.BindLog(path);
            });
            var peer = new FileLogger(logs, () => currentDay);
            if (string.Equals(primary.LogPath, peer.LogPath, StringComparison.OrdinalIgnoreCase))
                throw new Exception("same-day FileLogger instances collided on the same file");
            DiagnosticRun.BindLog(primary.LogPath);

            var pid = DiagnosticRun.Current!.Snapshot.Pid;
            var day1Time = Now.AddHours(-2);
            var day2Time = Now.AddHours(-1);
            var day1Path = primary.LogPath;
            primary.WriteLine($"[{day1Time:O}] [diag-v1] rdp_connected a1b2c3d4 0 0 12 {pid}");

            currentDay = "2026-12-03";
            Parallel.Invoke(
                () => primary.WriteLine($"[{day2Time:O}] [diag-v1] rdp_closed a1b2c3d4 1 0 0 {pid}"),
                () => peer.WriteLine($"[{day2Time:O}] [diag-v1] rdp_closed b2c3d4e5 1 0 0 {pid + 1}"));

            Equal(1, rotatedCallbacks);
            if (!emptyAtBindTime) throw new Exception("rotated log was written before DiagnosticRun.BindLog ran");
            if (string.Equals(primary.LogPath, peer.LogPath, StringComparison.OrdinalIgnoreCase))
                throw new Exception("concurrent midnight rotation collided across loggers");

            var day2Path = primary.LogPath;
            Equal(2, DiagnosticRun.Current.Snapshot.AllLogFiles().Count);
            Equal(Path.GetFileName(day1Path), DiagnosticRun.Current.Snapshot.AllLogFiles()[0]);
            Equal(Path.GetFileName(day2Path), DiagnosticRun.Current.Snapshot.AllLogFiles()[1]);

            File.SetLastWriteTimeUtc(day1Path, day1Time.UtcDateTime);
            File.SetLastWriteTimeUtc(day2Path, day2Time.UtcDateTime);
            var snapshot = DiagnosticRun.Current.Snapshot with { StartedUtc = Now.AddHours(-3) };
            var (summary, timeline) = Export(logs, data, snapshot, NoEvents);
            Has(summary, Path.GetFileName(day1Path));
            Has(summary, Path.GetFileName(day2Path));
            Has(timeline, "RDP 连接建立");
            Has(timeline, "RDP 连接断开");
            DiagnosticRun.Finish();
        });
    }

    internal static void FileLoggerConcurrentBinding()
    {
        InSandbox((logs, data) =>
        {
            const string initialDay = "2026-12-01";
            const string blockedDay = "2026-12-02";
            const string nextDay = "2026-12-03";
            var today = initialDay;
            var secondSelected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var budget = TimeSpan.FromSeconds(8);
            var reads = 0;
            var bindings = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var logger = new FileLogger(logs, bindLog: path =>
            {
                var name = Path.GetFileNameWithoutExtension(path);
                bindings.Enqueue(name);
                if (name == blockedDay)
                {
                    entered.TrySetResult();
                    release.Task.WaitAsync(budget).GetAwaiter().GetResult();
                }
                return true;
            }, todayProvider: () =>
            {
                var day = Volatile.Read(ref today);
                if (day == blockedDay && Interlocked.Increment(ref reads) == 2) secondSelected.TrySetResult();
                return day;
            });

            var writers = new List<Task>();
            try
            {
                Volatile.Write(ref today, blockedDay);
                writers.Add(Task.Run(() => logger.WriteLine("first delayed line")));
                entered.Task.WaitAsync(budget).GetAwaiter().GetResult();
                writers.Add(Task.Run(() => logger.WriteLine("second delayed line")));
                secondSelected.Task.WaitAsync(budget).GetAwaiter().GetResult();
                Volatile.Write(ref today, nextDay);
                writers.Add(Task.Run(() => logger.WriteLine("next day line")));
                Equal(true, SpinWait.SpinUntil(() => logger.SessionLabel == nextDay, budget));
            }
            finally
            {
                release.TrySetResult();
                Task.WhenAll(writers).WaitAsync(budget).GetAwaiter().GetResult();
            }

            logger.WriteLine("another next day line");
            Equal(1, bindings.Count(name => name == blockedDay));
            Equal(1, bindings.Count(name => name == nextDay));
            var previousLines = File.ReadAllLines(Path.Combine(logs, blockedDay + ".log"));
            Equal(2, previousLines.Length);
            Has(string.Join('\n', previousLines), "first delayed line");
            Has(string.Join('\n', previousLines), "second delayed line");
            Equal(2, File.ReadAllLines(Path.Combine(logs, nextDay + ".log")).Length);

            var retention = Directory.CreateDirectory(Path.Combine(data, "retention")).FullName;
            for (var i = 1; i <= 20; i++)
            {
                var existing = Path.Combine(retention, $"2026-01-{i:00}.log");
                File.WriteAllText(existing, "older session with newer filesystem time");
                File.SetLastWriteTimeUtc(existing, DateTime.UtcNow.AddHours(1));
            }
            var active = new FileLogger(retention, () => initialDay);
            Equal(true, File.Exists(active.LogPath));
            Equal(20, Directory.GetFiles(retention, "*.log").Length);
        });
    }

    internal static void MarkerWriteRecovery()
    {
        if (!OperatingSystem.IsWindows()) return;
        InSandbox((logs, data) =>
        {
            var markerPath = Path.Combine(logs, "diagnostic-run.json");
            FailureLog.Configure(logs, Path.Combine(data, "emergency"));
            try
            {
                DiagnosticRun.Start(logs);
                var older = DiagnosticRun.Current!.Snapshot.Id;
                DiagnosticRun.Finish();
                DiagnosticRun.Start(logs);
                var prior = DiagnosticRun.Current!.Snapshot.Id;
                DiagnosticRun.Finish();

                var day = "2026-12-02";
                FileLogger logger;
                RunStamp active;
                var pid = Environment.ProcessId;
                using (File.Open(markerPath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    DiagnosticRun.Start(logs);
                    logger = new FileLogger(logs, DiagnosticRun.BindLog, () => day);
                    logger.WriteLine($"[{DateTimeOffset.UtcNow:O}] [diag-v1] rdp_connected a1b2c3d4 0 0 12 {pid}");
                    active = DiagnosticRun.Current!.Snapshot;
                    var status = DiagnosticRun.ReadPreviousForExport(logs, active, out var unavailable);
                    Has(status, "无法读取");
                    Equal(null, unavailable);
                    DiagnosticRun.ReadPrevious(logs, out var olderOnDisk);
                    Equal(older, olderOnDisk!.Id);
                    Has(DiagnosticRun.Current.MarkerStatus, "无法写入");
                    Has(File.ReadAllText(logger.LogPath), "rdp_connected");
                }
                var day1Path = logger.LogPath;
                var priorFromActive = DiagnosticRun.ReadPreviousForExport(logs, active, out var priorOnDisk);
                Has(priorFromActive, "尚未轮换");
                Equal(prior, priorOnDisk!.Id);
                logger.WriteLine("marker can be written again");
                Equal("可用", DiagnosticRun.Current!.MarkerStatus);
                Equal(Path.GetFileName(day1Path), ReadActive().LogFile);
                DiagnosticRun.ReadPrevious(logs, out var recoveredPrior);
                Equal(prior, recoveredPrior!.Id);

                day = "2026-12-03";
                using (File.Open(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    logger.WriteLine($"[{DateTimeOffset.UtcNow:O}] [diag-v1] rdp_closed a1b2c3d4 1 0 0 {pid}");
                    Has(File.ReadAllText(logger.LogPath), "rdp_closed");
                    Equal(1, ReadActive().AllLogFiles().Count);
                }
                var day2Path = logger.LogPath;
                logger.WriteLine("rotated marker recovered");
                Equal(2, ReadActive().AllLogFiles().Count);
                Equal(Path.GetFileName(day2Path), ReadActive().AllLogFiles()[1]);
                DateTimeOffset? ended;
                using (File.Open(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    DiagnosticRun.Finish();
                    ended = DiagnosticRun.Current.Snapshot.EndedUtc;
                    Equal(null, ReadActive().EndedUtc);
                }
                DiagnosticRun.Finish(startupFailure: true);
                Equal(ended, ReadActive().EndedUtc);
                Equal("normal", ReadActive().Exit);

                DiagnosticRun.Start(logs);
                DiagnosticRun.ReadPrevious(logs, out var saved);
                Equal(active.Id, saved!.Id);
                var (_, timeline) = Export(logs, data, DiagnosticRun.Current!.Snapshot, NoEvents, DateTimeOffset.UtcNow);
                Has(timeline, "RDP 连接建立");
                Has(timeline, "RDP 连接断开");
                var journal = string.Join('\n', Directory.GetFiles(Path.Combine(logs, "failures"), "failures-*.log").SelectMany(File.ReadAllLines));
                Has(journal, "diagnostic-run.persist-recovered");
            }
            finally { FailureLog.Configure(null); }

            RunStamp ReadActive() => JsonSerializer.Deserialize<RunStamp>(File.ReadAllText(markerPath))!;
        });
    }

    internal static void Termination()
    {
        InSandbox((logs, data) =>
        {
            var launcher = Environment.ProcessPath ?? throw new Exception("missing process path");
            var info = new ProcessStartInfo(launcher) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(launcher).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(typeof(DiagnosticChecks).Assembly.Location);
            info.ArgumentList.Add("--marker-child");
            info.ArgumentList.Add(logs);
            using var child = Process.Start(info) ?? throw new Exception("could not start marker child");
            try
            {
                var id = child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                if (!Guid.TryParseExact(id, "N", out var stamp)) throw new Exception("child did not write marker");
                child.Kill();
                if (!child.WaitForExit(5000)) throw new Exception("child did not exit");
                DiagnosticRun.Start(logs);
                Has(DiagnosticRun.ReadPrevious(logs, out var previous), "可用");
                Equal(stamp, previous!.Id);
                Equal(child.Id, previous.Pid);
                Equal(null, previous.Exit);
                var zipPath = Path.Combine(logs, "termination.zip");
                DiagnosticBundle.Export(zipPath, logs, data, DiagnosticRun.Current!.Snapshot, "可用", DateTimeOffset.UtcNow, NoEvents, dumpDir: Path.Combine(data, "hangdumps"));
                using var archive = ZipFile.OpenRead(zipPath);
                using var answer = new StreamReader(archive.GetEntry("summary.txt")!.Open());
                Has(answer.ReadToEnd(), "未正常退出，原因未知");
            }
            finally
            {
                if (!child.HasExited) { child.Kill(); child.WaitForExit(5000); }
            }
        });
    }

    internal static void Midnight()
    {
        InSandbox((logs, data) =>
        {
            var boundary = new DateTimeOffset(Now.LocalDateTime.Date.AddHours(0));
            var before = boundary.AddSeconds(-3);
            var after = boundary.AddSeconds(4);
            var current = Run(32, boundary.AddMinutes(1), null);
            var previous = Run(31, boundary.AddHours(-1), "2026-12-02.log");
            WriteMarker(logs, previous);
            WriteAt(Path.Combine(logs, previous.LogFile!), $"[{Clock(before)}] [embed] 已挂上画面\n[{Clock(after)}] [embed] 已摘除画面\n", after);
            var agent = Directory.CreateDirectory(Path.Combine(data, "logs")).FullName;
            var oldDay = (boundary.LocalDateTime - TimeSpan.FromDays(5)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            WriteAt(Path.Combine(agent, $"agent-test-{oldDay}.log"), $"[{Clock(before)}] 已连接主控 localhost\n[{Clock(after)}] 会话结束：主控断开连接\n", after);
            var path = Path.Combine(logs, "midnight.zip");
            DiagnosticBundle.Export(path, logs, data, current, "可用", boundary.AddMinutes(2), NoEvents, dumpDir: Path.Combine(data, "hangdumps"));
            using var archive = ZipFile.OpenRead(path);
            using var reader = new StreamReader(archive.GetEntry("timeline.tsv")!.Open());
            var text = reader.ReadToEnd();
            Has(text, $"{before.ToUniversalTime():O}\t上一次主控业务日志\t31\tRDP 画面挂载");
            Has(text, $"{after.ToUniversalTime():O}\t上一次主控业务日志\t31\tRDP 画面摘除");
            Has(text, $"{after.ToUniversalTime():O}\t本机代理 #1");
        });
    }

    internal static void LiveSystemQuery()
    {
        if (!OperatingSystem.IsWindows()) return;
        var result = DiagnosticBundle.ReadWindowsEventsAsync().GetAwaiter().GetResult();
        if (Environment.GetEnvironmentVariable("YOMORI_REQUIRE_LIVE_DIAGNOSTIC_EVENTS") == "1") Has(result.Status, "已查询");
        else if (!result.Status.StartsWith("已查询", StringComparison.Ordinal) && result.Events.Count != 0) Has(result.Status, "完整系统候选记录");
        Console.WriteLine("  本机 Windows 事件：" + result.Status + "；Yomori 映像记录：" + result.Events.Count);
    }

    private static void InSandbox(Action<string, string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "yomori-diagnostic-check-" + Guid.NewGuid().ToString("N"));
        var logs = Directory.CreateDirectory(Path.Combine(root, "main")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        try { test(logs, data); }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static (string Summary, string Timeline) Export(string logs, string data, RunStamp current,
        DiagnosticBundle.SystemEvidence system, DateTimeOffset? now = null)
    {
        var path = Path.Combine(logs, "test-diagnostic.zip");
        DiagnosticBundle.Export(path, logs, data, current, "可用", now ?? Now, system, dumpDir: Path.Combine(data, "hangdumps"));
        using var zip = ZipFile.OpenRead(path);
        if (zip.GetEntry("summary.txt") is null || zip.GetEntry("timeline.tsv") is null)
            throw new Exception("diagnostic text entries missing");
        string Read(string entry) { using var sr = new StreamReader(zip.GetEntry(entry)!.Open()); return sr.ReadToEnd(); }
        return (Read("summary.txt"), Read("timeline.tsv"));
    }

    private static RunStamp Run(int pid, DateTimeOffset began, string? log) => new(Guid.NewGuid(), pid, began, null, "2.5.1-dev.323+2a919d4", log, null);
    private static void WriteMarker(string logs, RunStamp run) => File.WriteAllText(Path.Combine(logs, "diagnostic-run.previous.json"), JsonSerializer.Serialize(run));
    private static void WriteAt(string path, string text, DateTimeOffset at) { File.WriteAllText(path, text); File.SetLastWriteTimeUtc(path, at.UtcDateTime); }
    private static string LocalStamp(DateTimeOffset at) => at.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
    private static string Clock(DateTimeOffset at) => at.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    private static string Xml(params XElement[] events) => new XElement("Events", events).ToString();
    private static XElement Data(string? name, string value) => new(Event + "Data", name is null ? null : new XAttribute("Name", name), value);
    private static XElement Record(int id, string provider, DateTimeOffset at, params XElement[] data) => new(Event + "Event",
        new XElement(Event + "System", new XElement(Event + "Provider", new XAttribute("Name", provider)),
            new XElement(Event + "EventID", id), new XElement(Event + "Execution", new XAttribute("ProcessID", 1234)),
            new XElement(Event + "TimeCreated", new XAttribute("SystemTime", at.UtcDateTime.ToString("O")))), new XElement(Event + "EventData", data));
    private static XElement AppError(string app, int pid, DateTimeOffset started, DateTimeOffset at, string code) => Record(1000, "Application Error", at,
        Data("AppName", app), Data("AppVersion", "2.5.1.0"), Data("ModuleName", "ycn_rdp.dll"), Data("ExceptionCode", code),
        Data("ProcessId", "0x" + pid.ToString("x")), Data("ProcessCreationTime", "0x" + started.ToFileTime().ToString("x")),
        Data("FaultingOffset", "0000ab01"), Data("AppPath", Sensitive));
    private static void Has(string value, string expected) { if (!value.Contains(expected, StringComparison.Ordinal)) throw new Exception("not found: " + expected); }
    private static void Missing(string value, string unexpected) { if (value.Contains(unexpected, StringComparison.Ordinal)) throw new Exception("unexpected sensitive or unrelated field"); }
    private static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}"); }
}
