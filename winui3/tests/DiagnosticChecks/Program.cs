using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Yomori.Services;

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
    ("Local ZIP, PID correlation and privacy", DiagnosticChecks.Bundle),
    ("Command stages correlate across controller and agent", DiagnosticChecks.CommandTrace),
    ("Fatal signal is opt-in, one-shot and acknowledged", DiagnosticChecks.FatalSignal),
    ("Test-build dump default follows prerelease version", DiagnosticChecks.BuildDefault),
    ("Managed/native crash, hang, disconnect and unknown exit", DiagnosticChecks.Classification),
    ("Run marker lifecycle, user/session isolation and corrupt markers", DiagnosticChecks.Marker),
    ("FileLogger atomic allocation, midnight rotation and bind-before-write", DiagnosticChecks.FileLoggerRotation),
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
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 19, 0, 0, TimeSpan.Zero);
    private static readonly XNamespace Event = "http://schemas.microsoft.com/win/2004/08/events/event";
    private static readonly DiagnosticBundle.SystemEvidence NoEvents = new("测试：无记录", []);
    private const string Sensitive = "DoNotExport_credential_6331";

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
            Has(summary, "小型转储：时间窗内 1 份，见 dumps/");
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
                + $"[{at:O}] [diag-v1] agent_receive {Sensitive} 0 1 0 912\n"
                + $"[{at:O}] [diag-v1] master_send {id} 0 1 0 912\n", at);
            var (_, timeline) = Export(logs, data, run, NoEvents);
            Has(timeline, "312\t主控尝试下发\t任务=0；值=912；耗时毫秒=0\t" + id);
            Has(timeline, "912\tRust 代理收到命令\t任务=0；值=1；耗时毫秒=0\t" + id);
            Has(timeline, "912\t脚本进程已退出（值为退出码）\t任务=1；值=-3；耗时毫秒=70\t" + id);
            Has(timeline, "RDP 连接断开\t任务=0；值=1702；耗时毫秒=735\td1e255ff");
            Missing(timeline, Sensitive);
            Missing(timeline, "999\t主控已写入 TCP");
            Missing(timeline, "912\t主控尝试下发");
        });
    }

    internal static void FatalSignal()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var signal = new CrashDumpSignal();
        using var request = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{signal.Token}.request");
        using var done = EventWaitHandle.OpenExisting($@"Local\Yomori.Dump.{signal.Token}.done");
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
            request.Reset();
            CrashDumpSignal.Notify(new IntPtr(456));
            if (request.WaitOne(0)) throw new Exception("one-shot signal fired twice");
        }
        finally { CrashDumpSignal.Arm(null); }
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
            File.WriteAllText(Path.Combine(watchdog, "watchdog.log"), $"[{LocalStamp(at)}] UI 线程无响应（假死）：探测超时，pid=25\r\n");
            var oldOther = AppError("Yomori.exe", 25, prior.StartedUtc.AddDays(-1), at, "C0000005");
            var appHang = Record(1002, "Application Hang", at, Data("AppName", "Yomori.exe"),
                Data("ProcessId", "0x19"), Data("StartTime", prior.StartedUtc.ToFileTime().ToString("x")));
            var (summary, timeline) = Export(logs, data, current, new("测试查询成功", DiagnosticBundle.ParseWindowsEvents(Xml(oldOther, appHang))));
            Has(summary, "未正常退出，原因未知");
            Has(timeline, "未观察的 Task 异常（不代表退出）");
            Has(timeline, "0x8001010E");
            Has(timeline, "Yomori.Example.Run");
            Has(timeline, "外置看门狗 / 上一次主控");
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
        else if (!result.Status.StartsWith("已查询", StringComparison.Ordinal) && result.Events.Count != 0) throw new Exception("query failure must not return records");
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

    private static (string Summary, string Timeline) Export(string logs, string data, RunStamp current, DiagnosticBundle.SystemEvidence system)
    {
        var path = Path.Combine(logs, "test-diagnostic.zip");
        DiagnosticBundle.Export(path, logs, data, current, "可用", Now, system, dumpDir: Path.Combine(data, "hangdumps"));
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
