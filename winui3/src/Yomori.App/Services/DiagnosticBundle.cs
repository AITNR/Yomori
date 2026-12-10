using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Yomori.Services;

/// <summary>Local-only support export. Project evidence into known fields; never copy raw logs or event XML.</summary>
internal static class DiagnosticBundle
{
    private const int MaxTailBytes = 256 * 1024;
    private static readonly TimeSpan Window = TimeSpan.FromDays(2);
    private const string CrashDumpSaved = "小型崩溃转储已保存（见诊断包 dumps/）";

    /// <summary>外置看门狗保存小型转储的目录（与 Yomori.Watchdog 的 PrivateDumpDir 一致）。</summary>
    internal static string DefaultDumpDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "Diagnostics", "HangDumps");
    private static readonly Regex AgentFile = new(@"^agent-.+-(?<day>\d{4}-\d{2}-\d{2})\.log$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex PidLine = new(@"^\s*(?:PID\s*:|PID\s+|process id\s*:)\s*(\d+)(?:\s|$)", RegexOptions.CultureInvariant);
    private static readonly Regex WatchdogPid = new(@"\bpid=(\d+)\b", RegexOptions.CultureInvariant);
    private static readonly Regex CrashCode = new(@"\b0x[0-9a-fA-F]{8}\b", RegexOptions.CultureInvariant);
    private static readonly Regex ExceptionType = new(@"^\s*(?:--->\s*)?((?:System|Microsoft|WinRT|Yomori)(?:\.[a-zA-Z_][a-zA-Z0-9_]{0,70})+Exception)(?=\s|:|$)", RegexOptions.CultureInvariant);
    private static readonly Regex StackMethod = new(@"^\s*at ((?:System|Microsoft|WinRT|Yomori)\.[a-zA-Z0-9_.`+<>]{1,180})\(", RegexOptions.CultureInvariant);
    private static readonly Regex BuildVersion = new(@"\A\d+(?:\.\d+){1,3}(?:-[a-zA-Z0-9.-]{1,48})?(?:\+[a-fA-F0-9]{7,40})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex SafeModule = new(@"\A(?:ycn_rdp|coreclr|ntdll|kernelbase|windows\.ui\.xaml|microsoft\.ui\.xaml|combase|d3d11|dxgi|mstscax|freerdp[0-9-]*|winpr[0-9-]*)\.dll\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SafeHex = new(@"\A(?:0x)?[0-9a-fA-F]{1,16}\z", RegexOptions.CultureInvariant);
    private static readonly string[] FullStamp = ["yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss"];
    private static readonly string[] ClockStamp = ["HH:mm:ss.fff", "HH:mm:ss"];
    private static readonly (string Prefix, string Label)[] MainEvents =
    [
        ("[embed] 已挂上画面", "RDP 画面挂载"), ("[embed] 已摘除画面", "RDP 画面摘除"),
        ("[embed] D3D 渲染器初始化成功", "D3D 初始化成功"), ("[embed] D3D 初始化失败", "D3D 初始化失败"),
        ("[embed] Present 失败", "D3D 呈现失败"), ("[embed] 首帧重试耗尽", "RDP 首帧重试耗尽"),
        ("连接建立：桌面", "RDP 画面连接建立"), ("连接断开：", "RDP 画面连接断开（非代理 TCP 状态）"),
        ("正在建立内嵌画面连接", "RDP 开始连接"), ("内嵌连接失败：", "RDP 内嵌连接失败"),
        ("代理已连接：", "主控记录代理 TCP 连接"), ("代理会话异常：", "主控记录代理 TCP 会话异常（不代表代理崩溃）"),
        ("===== SESSION START", "开始执行任务"), ("===== SESSION END", "任务执行结束"),
    ];
    private static readonly (string Prefix, string Label)[] AgentEvents =
    [
        ("代理启动：rust ", "Rust 代理启动"), ("已连接主控 ", "代理 TCP 已连接"),
        ("会话结束：主控断开连接", "代理 TCP 对端关闭（不代表进程崩溃）"),
        ("会话结束：主控结束会话", "代理收到主动结束会话请求"),
        ("连接主控失败：", "代理连接主控失败"), ("写会话帧失败，写线程退出", "代理 TCP 写入失败"),
        ("收到指令 ", "代理收到指令"), ("[收尾] 正在注销本会话", "代理准备按任务设置注销会话"),
    ];

    internal sealed record SystemEvent(int Id, DateTimeOffset At, string App,
        int? Pid, DateTimeOffset? StartedUtc, string? Version, string? Module, string? Code, string? Offset, string? ManagedType);
    internal sealed record SystemEvidence(string Status, IReadOnlyList<SystemEvent> Events);
    private sealed record Point(DateTimeOffset At, string Source, string Label, int? Pid = null, string? Detail = null, string? Correlation = null);
    private static readonly Regex TraceLine = new(@"\A(?:\[\d\d:\d\d:\d\d\] )?\[(?<utc>[^\]]{20,40})\] \[diag-v1\] (?<stage>[a-z_]{3,24}) (?<id>[a-fA-F0-9]{8}|[a-fA-F0-9]{12}) (?<task>[0-9]{1,7}) (?<value>-?[0-9]{1,12}) (?<ms>[0-9]{1,12}) (?<pid>[0-9]{1,10})\s*\z", RegexOptions.CultureInvariant);

    private static bool ReadTrace(string line, string source, bool agent, int? mainPid, DateTimeOffset from, DateTimeOffset to, List<Point> points)
    {
        var row = TraceLine.Match(line);
        if (!row.Success || !DateTimeOffset.TryParseExact(row.Groups["utc"].Value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            || time < from || time > to || !int.TryParse(row.Groups["pid"].Value, out var pid) || pid <= 0 || (!agent && pid != mainPid)) return false;
        var stage = row.Groups["stage"].Value;
        var label = (agent, stage) switch
        {
            (false, "master_send") => "主控尝试下发",
            (false, "master_sent") => "主控已写入 TCP",
            (false, "master_blocked") => "主控未下发（1=离线，2=版本不支持）",
            (false, "master_write_failed") => "主控写入 TCP 失败（HRESULT）",
            (false, "master_ack") => "主控收到回执（1=接受，0=拒绝）",
            (false, "master_stop") => "主控已下发停止（1=紧急）",
            (true, "agent_stop") => "Rust 代理收到停止（1=紧急，2=无在跑任务）",
            (false, "rdp_connect") => "RDP 连接开始",
            (false, "rdp_connected") => "RDP 连接建立",
            (false, "rdp_closed") => "RDP 连接断开",
            (false, "rdp_attach") => "RDP 画面挂载",
            (false, "rdp_detach") => "RDP 画面摘除",
            (false, "rdp_failed") => "RDP 连接失败",
            (true, "agent_receive") => "Rust 代理收到命令",
            (true, "agent_reject") => "Rust 代理拒绝（1=忙，2=任务解析失败）",
            (true, "agent_ack_queue") => "Rust 代理回执入队（1=成功）",
            (true, "agent_finished") => "Rust 代理任务结束（0=完成，1=有错误，2=已停止）",
            (true, "script_spawn") => "脚本进程已启动（值为子进程 PID）",
            (true, "script_exit") => "脚本进程已退出（值为退出码）",
            (true, "script_launch_exit") => "脚本启动确认期进程退出（可能由其他实例接手；值为退出码）",
            (true, "task_finished") => "代理报告任务结束（1=异常）",
            _ => null,
        };
        if (label is null) return false;
        var id = row.Groups["id"].Value.ToLowerInvariant();
        if (id.Length != (stage.StartsWith("rdp_", StringComparison.Ordinal) ? 8 : 12)) return false;
        points.Add(new(time, source, label, pid, $"任务={row.Groups["task"].Value}；值={row.Groups["value"].Value}；耗时毫秒={row.Groups["ms"].Value}", id));
        return true;
    }

    internal static async Task ExportAsync(string destination, string logDir, string dataDir, RunStamp? current, string markerStatus, string? dumpDir = null)
    {
        var now = DateTimeOffset.UtcNow;
        var system = await ReadWindowsEventsAsync().ConfigureAwait(false);
        Export(destination, logDir, dataDir, current, markerStatus, now, system, DiagnosticRun.ScopedDirectory(logDir), dumpDir);
    }

    internal static void Export(string destination, string logDir, string dataDir, RunStamp? current,
        string markerStatus, DateTimeOffset now, SystemEvidence system, string? markerDir = null, string? dumpDir = null)
    {
        var fullPath = Path.GetFullPath(destination);
        if (!string.Equals(Path.GetExtension(fullPath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("诊断包必须保存为 .zip。", nameof(destination));
        if (Directory.Exists(fullPath) || (File.Exists(fullPath) && File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("不能覆盖链接或目录。");

        var previousStatus = DiagnosticRun.ReadPrevious(markerDir ?? logDir, out var previous);
        var earliest = now - Window;
        var points = new List<Point>();
        var sources = new List<string>();
        void Capture(string label, string file, Action<string[], DateTimeOffset> project)
        {
            try
            {
                var tail = Tail(file, out var truncated);
                var count = points.Count;
                project(tail, File.GetLastWriteTimeUtc(file));
                sources.Add($"{label}：已读取，提取 {points.Count - count} 条" + (truncated ? "（仅文件末尾）" : ""));
            }
            catch (FileNotFoundException) { sources.Add(label + "：文件不存在"); }
            catch (DirectoryNotFoundException) { sources.Add(label + "：目录不存在"); }
            catch { sources.Add(label + "：无法读取或已跳过链接"); }
        }

        foreach (var (run, label) in new[] { (previous, "上一次主控"), (current, "当前主控") })
        {
            var logFiles = run?.AllLogFiles();
            if (logFiles is null || logFiles.Count == 0) { sources.Add(label + "业务日志：未绑定进程实例"); continue; }
            foreach (var name in logFiles)
            {
                var sourceLabel = logFiles.Count == 1 ? label + "业务日志" : $"{label}业务日志（{name}）";
                Capture(sourceLabel, Path.Combine(logDir, name), (lines, written) =>
                    ReadMain(lines, label, run!, written, run!.EndedUtc ?? (run == previous ? current?.StartedUtc ?? now : now), earliest, points));
            }
        }

        foreach (var file in new[] { "crash.log.1", "crash.log" })
            Capture(file, Path.Combine(logDir, file), (lines, _) => ReadCrash(lines, earliest, now, points));
        Capture("外置看门狗", Path.Combine(dataDir, "watchdog", "watchdog.log"), (lines, _) =>
        {
            foreach (var line in lines)
            {
                if (!SplitStamp(line, null, out var at, out var body) || at < earliest || at > now) continue;
                var state = body.StartsWith("UI 线程无响应（假死）", StringComparison.Ordinal) ? "UI 假死探测" :
                    body.StartsWith("UI 线程无响应已恢复", StringComparison.Ordinal) ? "UI 已恢复" :
                    body.StartsWith("已保存小型假死转储", StringComparison.Ordinal) ? "小型假死转储已保存（见诊断包 dumps/）" :
                    body.StartsWith("已保存小型崩溃转储", StringComparison.Ordinal) ? CrashDumpSaved :
                    body.StartsWith("小型转储失败", StringComparison.Ordinal) ? "小型转储失败" :
                    body.StartsWith("转储跳过：本地配额已满", StringComparison.Ordinal) ? "小型转储未采集：配额已满" : null;
                if (state is not null && MatchPid(WatchdogPid, body) is { } pid)
                    points.Add(new(at, "外置看门狗", state, pid, SafeCode(body)));
            }
        });

        try
        {
            var agentDir = Path.Combine(dataDir, "logs");
            EnsureLocalPath(agentDir);
            var files = Directory.EnumerateFiles(agentDir, "agent-*.log", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
                .Select(path => (Path: path, Match: AgentFile.Match(Path.GetFileName(path))))
                .Where(file => file.Match.Success && TryDay(file.Match.Groups["day"].Value, out var day)
                    && day <= now.LocalDateTime.Date)
                .Select(file => (file.Path, file.Match, Written: File.GetLastWriteTimeUtc(file.Path)))
                .Where(file => file.Written >= earliest.UtcDateTime)
                .OrderByDescending(file => file.Written)
                .ThenBy(file => file.Match.Value, StringComparer.OrdinalIgnoreCase)
                .Take(17).ToArray();
            if (files.Length == 0) sources.Add("本机 Rust 代理：时间范围内没有运行日志");
            if (files.Length > 16) sources.Add("本机 Rust 代理：仅采集最近的 16 个日志文件");
            var aliases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files.Take(16))
            {
                var key = file.Match.Value[..file.Match.Groups["day"].Index];
                if (!aliases.TryGetValue(key, out var index)) aliases.Add(key, index = aliases.Count + 1);
                var label = $"本机代理 #{index}（按账户日志分组，非进程实例）";
                TryDay(file.Match.Groups["day"].Value, out var day);
                Capture(label, file.Path, (lines, written) => ReadAgent(lines, label, day, written, earliest, now, points));
            }
        }
        catch (DirectoryNotFoundException) { sources.Add("本机 Rust 代理：日志目录不存在"); }
        catch { sources.Add("本机 Rust 代理：日志目录不可读或已跳过链接"); }

        foreach (var (slot, label) in new[] { ("agent", "主槽"), ("agent_b", "备用槽") })
        foreach (var name in new[] { "startup_error.log", "crash.log" })
        {
            var source = $"本机代理{label} {name}";
            Capture(source, Path.Combine(dataDir, slot, name), (lines, _) =>
            {
                // Old slot logs carry only HH:mm:ss in Rust, possibly across days/accounts. Do not invent an event date/PID.
                var clue = Enumerable.Reverse(lines).Select(line => ProjectAgentSlotLine(line, name)).FirstOrDefault(text => text is not null);
                if (clue is not null) sources.Add(source + "：历史线索（时间、账户及进程无法关联）— " + clue);
            });
        }

        var windows = system.Events.Where(e => e.At >= earliest && e.At <= now).OrderBy(e => e.At).ToArray();
        string Scope(DateTimeOffset at, int? pid, DateTimeOffset? start = null)
        {
            foreach (var (run, label) in new[] { (previous, "上一次主控"), (current, "当前主控") })
            {
                if (run is null || pid != run.Pid || at < run.StartedUtc ||
                    at > (run.EndedUtc ?? (run == previous ? current?.StartedUtc ?? now : now))) continue;
                if (start is null || (start.Value - run.StartedUtc).Duration() <= TimeSpan.FromSeconds(1)) return label;
            }
            return "未绑定主控实例";
        }
        // Crash-log and watchdog entries are direct PID+time evidence; Windows Application Error has the target PID in EventData.
        // System/Execution/@ProcessID is the event writer, and especially for .NET Runtime/WER is not an identity match.
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (point.Source is "崩溃日志" or "外置看门狗")
                points[i] = point with { Source = point.Source + " / " + Scope(point.At, point.Pid) };
        }
        foreach (var ev in windows)
        {
            var scope = ev.App == "Yomori.exe" ? Scope(ev.At, ev.Pid, ev.StartedUtc) : "代理映像（未绑定实例）";
            var label = ev.Id switch
            {
                1000 when ev.Code == "0xE0434352" => "Windows 记录了 CLR 异常退出",
                1000 => "Windows 记录了应用程序错误",
                1002 => "Windows 记录了应用无响应",
                1026 => ".NET Runtime 异常线索（同映像；不单独确认进程）",
                _ => "Windows 错误报告线索（同映像；不单独确认进程）",
            };
            var detail = string.Join("；", new[] { ev.App, ev.Version is null ? null : "版本 " + ev.Version, ev.Module,
                ev.Code, ev.Offset is null ? null : "偏移 " + ev.Offset, ev.ManagedType }.Where(s => s is not null));
            points.Add(new(ev.At, "Windows " + ev.Id + " / " + scope, label, ev.Pid, detail));
        }

        // 故障转储：只收时间窗内的 .dmp。目录不存在、文件正在写或读取失败都不阻断整包导出。
        var dumps = new List<string>();
        try
        {
            foreach (var file in new DirectoryInfo(dumpDir ?? DefaultDumpDir).EnumerateFiles("*.dmp"))
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var written = file.LastWriteTimeUtc;
                if (written < earliest || written > now.AddSeconds(1)) continue;
                dumps.Add(file.FullName);
            }
        }
        catch { /* 转储目录缺失或不可读：按「无转储」处理 */ }
        dumps.Sort((a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));

        var report = new StringBuilder("Yomori 本地诊断包 / 2\n");
        report.AppendLine($"导出时间：{now:O}；时间线最近 48 小时（UTC）");
        report.AppendLine("仅导出白名单字段及事件摘要，不含原文、完整配置、命令参数、截图或外部脚本日志；不会自动上传。");
        report.AppendLine("远程主机上的代理文件不可直接采集。旧代理日志只有账户分组，新结构化事件带代理 PID 和命令 ID；连接断开不等于进程崩溃。");
        report.AppendLine("旧业务和代理日志仅带时分秒，日期按文件最后写入及跨午夜顺序估算。");
        report.AppendLine("未找到事件不代表没有故障。最后一条业务记录也不等于根因。");
        report.AppendLine($"小型转储：时间窗内 {dumps.Count} 份，见 dumps/；可能含敏感内存片段，转发前请确认。解析线程栈需同次构建的符号（CI 的 diagnostics-symbols-<版本>）。");
        report.AppendLine($"进程记录：当前 {markerStatus}；上一轮 {previousStatus}。\n");
        foreach (var (run, label) in new[] { (previous, "上一次主控"), (current, "当前主控") })
        {
            if (run is null) { report.AppendLine(label + "：没有可用的进程实例记录"); continue; }
            var tied = points.Where(p => p.Source.EndsWith(" / " + label, StringComparison.Ordinal)).ToArray();
            var state = run == current ? "运行中" : run.Exit switch
            {
                "normal" => "正常退出",
                "startup-failure" => "启动失败（程序显式记录）",
                _ when tied.Any(p => p.Label is "原生未处理异常" or "托管致命异常" or CrashDumpSaved || p.Source.StartsWith("Windows 1000 / ", StringComparison.Ordinal)) => "未正常退出，有关联的故障证据（不等于已找到根因）",
                _ => "未正常退出，原因未知（未取得足够的崩溃证据）",
            };
            report.AppendLine($"{label}：{state}；PID={run.Pid}；实例={run.Id:N}；版本={Version(run.Version) ?? "未知"}；启动={run.StartedUtc:O}；结束记录={run.EndedUtc:O}");
        }
        report.AppendLine($"\nWindows 应用程序事件：{system.Status}；范围内相关记录 {windows.Length} 条。");
        foreach (var source in sources) report.AppendLine("- " + source);

        var timeLine = new StringBuilder("时间 (UTC)\t来源\tPID\t事件\t详情\t关联ID（命令或通道）\n");
        var ordered = points.OrderByDescending(p => p.At).Take(500).Reverse();
        if (points.Count == 0) report.AppendLine("\n没有可供关联的事件；请复现故障后重新导出。");
        if (points.Count > 500) report.AppendLine("\n时间线最多保留最近 500 条白名单事件。");
        foreach (var p in ordered)
            timeLine.AppendLine($"{p.At.ToUniversalTime():O}\t{p.Source}\t{p.Pid}\t{p.Label}\t{p.Detail}\t{p.Correlation}");

        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "summary.txt", report.ToString());
                WriteEntry(archive, "timeline.tsv", timeLine.ToString());
                foreach (var dump in dumps)
                {
                    try
                    {
                        // ReadWrite 共享：看门狗可能还在写这份转储，不许因为占用就整包失败。
                        using var input = new FileStream(dump, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var output = archive.CreateEntry("dumps/" + Path.GetFileName(dump), CompressionLevel.Optimal).Open();
                        input.CopyTo(output);
                    }
                    catch { /* 单个转储读取失败不影响其余证据 */ }
                }
            }
            File.Move(temp, fullPath, overwrite: true);
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(true));
        writer.Write(content);
    }

    private static void ReadMain(string[] lines, string label, RunStamp run, DateTimeOffset written, DateTimeOffset end, DateTimeOffset earliest, List<Point> points)
    {
        foreach (var line in lines)
            ReadTrace(line, label + "命令 / RDP", false, run.Pid, run.StartedUtc > earliest ? run.StartedUtc : earliest, end, points);
        foreach (var (at, body) in ReadClockTail(lines, written))
        {
            if (at < earliest || at < run.StartedUtc.AddSeconds(-1) || at > end.AddSeconds(1)) continue;
            foreach (var (prefix, description) in MainEvents)
            {
                var pos = body.IndexOf(prefix, StringComparison.Ordinal);
                if (pos == 0 || (pos > 0 && body[..pos].TrimEnd().EndsWith(']')))
                {
                    points.Add(new(at, label + "业务日志", description, run.Pid, SafeCode(body)));
                    break;
                }
            }
        }
    }

    private static void ReadAgent(string[] lines, string label, DateTime day, DateTimeOffset written, DateTimeOffset earliest, DateTimeOffset end, List<Point> points)
    {
        foreach (var line in lines) ReadTrace(line, label + " / 结构化命令", true, null, earliest, end, points);
        foreach (var (at, body) in ReadClockTail(lines, written))
        {
            if (at.LocalDateTime.Date < day || at < earliest || at > end) continue;
            foreach (var (prefix, description) in AgentEvents)
            {
                if (!body.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var version = prefix == "代理启动：rust " ? Version(body[prefix.Length..].Split('，', 2)[0]) : null;
                points.Add(new(at, label, description, Detail: version is null ? null : "版本 " + version));
                break;
            }
        }
    }

    // Legacy lines only carry local HH:mm:ss. Anchor to the last write; an unlogged gap of a day
    // cannot be reconstructed, so the report labels these times as estimates.
    private static IEnumerable<(DateTimeOffset At, string Body)> ReadClockTail(string[] lines, DateTimeOffset written)
    {
        var day = written.LocalDateTime.Date;
        var newer = written.LocalDateTime.TimeOfDay;
        foreach (var line in Enumerable.Reverse(lines))
        {
            if (!SplitStamp(line, day, out var at, out var body)) continue;
            var clock = at.LocalDateTime.TimeOfDay;
            if (clock - newer > TimeSpan.FromHours(12))
            {
                day = day.AddDays(-1);
                if (!SplitStamp(line, day, out at, out body)) continue;
            }
            newer = clock;
            yield return (at, body);
        }
    }

    private static string? ProjectAgentSlotLine(string line, string name)
    {
        if (!SplitStamp(line, DateTime.Today, out _, out var body)) return null;
        if (name == "crash.log") return body.StartsWith("panic: ", StringComparison.Ordinal) ? "Rust panic" : null;
        if (body.StartsWith("缺少 --agent 参数", StringComparison.Ordinal)) return "缺少代理启动模式参数";
        if (body.StartsWith("缺少 --connect:host:port 参数", StringComparison.Ordinal)) return "缺少主控地址参数";
        return body.Length == 0 ? null : "代理启动错误（原文不导出）";
    }

    private static void ReadCrash(string[] lines, DateTimeOffset from, DateTimeOffset to, List<Point> points)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var native = lines[i].TrimEnd('\r') == "==================== NATIVE CRASH ====================";
            if (native && ++i >= lines.Length) break;
            var body = string.Empty;
            DateTimeOffset at;
            if (native)
            {
                var stamp = lines[i].Trim();
                const string prefix = "time (UTC)  : ";
                if (!stamp.StartsWith(prefix, StringComparison.Ordinal) ||
                    !DateTimeOffset.TryParseExact(stamp[prefix.Length..], "yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out at)) continue;
            }
            else if (!SplitStamp(lines[i], null, out at, out body)) continue;
            if (at < from || at > to) continue;
            var kind = native ? "原生未处理异常" :
                body.StartsWith("托管异常（即将终止进程）", StringComparison.Ordinal) ? "托管致命异常" :
                body.StartsWith("UI 线程未处理异常", StringComparison.Ordinal) ? "UI 托管异常（已处理，不代表退出）" :
                body.StartsWith("未观察的 Task 异常", StringComparison.Ordinal) ? "未观察的 Task 异常（不代表退出）" :
                body.StartsWith("UI 线程无响应（卡死）", StringComparison.Ordinal) ? "UI 假死探测" :
                body.StartsWith("UI 线程无响应已恢复", StringComparison.Ordinal) ? "UI 已恢复" : null;
            if (kind is null) continue;
            int? pid = null;
            var facts = new List<string>();
            for (var j = i + 1; j < Math.Min(i + 45, lines.Length); j++)
            {
                var line = lines[j].Trim();
                if (line.StartsWith("=======", StringComparison.Ordinal) || line.StartsWith("-------", StringComparison.Ordinal)
                    || line.StartsWith("---- 业务日志末尾", StringComparison.Ordinal) || SplitStamp(line, null, out _, out _)) break;
                pid ??= MatchPid(PidLine, line);
                if (line.StartsWith("exception ", StringComparison.Ordinal) && SafeCode(line) is { } code) facts.Add(code);
                if (line.StartsWith("module ", StringComparison.Ordinal))
                {
                    var module = line[(line.IndexOf(':') + 1)..].Trim();
                    if (SafeModule.IsMatch(module)) facts.Add(module);
                }
                var type = ExceptionType.Match(line);
                if (type.Success)
                {
                    facts.Add(type.Groups[1].Value);
                    if (SafeCode(line) is { } managedCode) facts.Add(managedCode);
                }
                var method = StackMethod.Match(line);
                if (method.Success && facts.Count < 14) facts.Add(method.Groups[1].Value);
            }
            points.Add(new(at, "崩溃日志", kind, pid, string.Join("；", facts.Distinct().Take(16))));
        }
    }

    internal static FileStream OpenSource(string path)
    {
        EnsureLocalPath(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private static void EnsureLocalPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("不读取网络或设备路径。");
        var folder = Path.GetDirectoryName(full);
        while (folder is not null)
        {
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("不读取重解析目录。");
            folder = Path.GetDirectoryName(folder);
        }
        if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("不读取重解析文件。");
    }

    private static string[] Tail(string path, out bool truncated)
    {
        using var file = OpenSource(path);
        var size = file.Length;
        truncated = size > MaxTailBytes;
        file.Position = Math.Max(0, size - MaxTailBytes);
        var buffer = new byte[(int)Math.Min(size, MaxTailBytes)];
        var count = file.ReadAtLeast(buffer, buffer.Length, false);
        var start = truncated ? Array.IndexOf(buffer, (byte)'\n', 0, count) + 1 : 0;
        if (truncated && start == 0) return [];
        return Encoding.UTF8.GetString(buffer, start, count - start).TrimStart('\uFEFF').Split('\n');
    }

    private static bool SplitStamp(string line, DateTime? day, out DateTimeOffset at, out string body)
    {
        line = line.Trim();
        at = default;
        body = "";
        if (!line.StartsWith('[')) return false;
        var close = line.IndexOf(']');
        if (close is < 2 or > 27) return false;
        var text = line.AsSpan(1, close - 1);
        var style = DateTimeStyles.None;
        if (text.EndsWith("Z", StringComparison.Ordinal))
        {
            style = DateTimeStyles.AssumeUniversal;
            text = text[..^1];
        }
        if (!DateTimeOffset.TryParseExact(text, FullStamp, CultureInfo.InvariantCulture, style, out at))
        {
            if (day is null || !DateTime.TryParseExact(text, ClockStamp, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var clock)) return false;
            at = new DateTimeOffset(day.Value.Date + clock.TimeOfDay);
        }
        body = line[(close + 1)..].TrimStart();
        return true;
    }

    private static bool TryDay(string value, out DateTime day) => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    private static int? MatchPid(Regex pattern, string text) => int.TryParse(pattern.Match(text).Groups[1].Value, CultureInfo.InvariantCulture, out var pid) && pid > 0 ? pid : null;
    private static string? SafeCode(string text) => CrashCode.Match(text) is { Success: true } match ? "0x" + match.Value[2..].ToUpperInvariant() : null;
    private static string? Version(string? text) => text is not null && BuildVersion.IsMatch(text) ? text : null;
    private static string? Hex(string? text) => text is not null && SafeHex.IsMatch(text) ? "0x" + (text.StartsWith("0x") ? text[2..] : text).ToUpperInvariant() : null;
    private static uint? HexPid(string? value) => Hex(value) is { } formatted && uint.TryParse(formatted.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var pid) ? pid : null;

    internal static IReadOnlyList<SystemEvent> ParseWindowsEvents(string xml)
    {
        using var input = new StringReader(xml);
        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 2_000_000 });
        var root = XDocument.Load(reader).Root;
        var result = new List<SystemEvent>();
        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
        foreach (var item in root?.Elements(ns + "Event") ?? [])
        {
            var sys = item.Element(ns + "System");
            var provider = (string?)sys?.Element(ns + "Provider")?.Attribute("Name");
            if (!int.TryParse(sys?.Element(ns + "EventID")?.Value, out var id) ||
                !DateTimeOffset.TryParse((string?)sys?.Element(ns + "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) continue;
            var data = item.Element(ns + "EventData")?.Elements(ns + "Data").ToArray() ?? [];
            string? Field(string name) => data.FirstOrDefault(e => (string?)e.Attribute("Name") == name)?.Value;
            string? FirstLineApplication() => data.FirstOrDefault()?.Value.Split('\n').Select(s => s.Trim()).FirstOrDefault(s => s.StartsWith("Application: ", StringComparison.Ordinal))?[13..];
            var app = (id, provider) switch
            {
                (1000, "Application Error") => Field("AppName") ?? data.ElementAtOrDefault(0)?.Value,
                (1001, "Windows Error Reporting") when Field("EventName") is "APPCRASH" or "BEX64" or "BEX" or "AppHangB1" or "CLR20r3" => Field("P1"),
                (1002, "Application Hang") => Field("AppName") ?? data.ElementAtOrDefault(0)?.Value,
                (1026, ".NET Runtime") => FirstLineApplication(),
                _ => null,
            };
            app = app?.ToLowerInvariant() switch
            {
                "yomori.exe" => "Yomori.exe", "yomori.agent.exe" => "Yomori.Agent.exe", "yomori-agent.exe" => "yomori-agent.exe", _ => null,
            };
            if (app is null) continue;
            var module = id == 1000 ? Field("ModuleName") ?? data.ElementAtOrDefault(3)?.Value : null;
            var targetPid = id switch { 1000 => HexPid(Field("ProcessId") ?? data.ElementAtOrDefault(8)?.Value),
                1002 => HexPid(Field("ProcessId") ?? data.ElementAtOrDefault(2)?.Value), _ => null };
            var start = id switch { 1000 => Field("ProcessCreationTime") ?? data.ElementAtOrDefault(9)?.Value,
                1002 => Field("StartTime") ?? data.ElementAtOrDefault(3)?.Value, _ => null };
            DateTimeOffset? started = null;
            if (start is not null && Hex(start) is { } hex && long.TryParse(hex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var fileTime))
            {
                try { if (fileTime > 0) started = DateTimeOffset.FromFileTime(fileTime).ToUniversalTime(); } catch (ArgumentOutOfRangeException) { }
            }
            var code = id == 1000 ? Hex(Field("ExceptionCode") ?? data.ElementAtOrDefault(6)?.Value) : null;
            if (code?.Length != 10) code = null;
            var offset = id == 1000 ? Hex(Field("FaultingOffset") ?? data.ElementAtOrDefault(7)?.Value) : null;
            var version = id is 1000 or 1002 ? Version(Field("AppVersion") ?? data.ElementAtOrDefault(1)?.Value) : null;
            var managedType = id == 1026 ? data.FirstOrDefault()?.Value.Split('\n').Select(s => s.Trim().Replace("Exception Info: ", "", StringComparison.Ordinal))
                .Select(s => ExceptionType.Match(s)).FirstOrDefault(m => m.Success)?.Groups[1].Value : null;
            result.Add(new(id, at, app, targetPid is > 0 and <= int.MaxValue ? (int)targetPid.Value : null, started,
                version, module is not null && SafeModule.IsMatch(module) ? module : null, code, offset, managedType));
        }
        return result;
    }

    internal static async Task<SystemEvidence> ReadWindowsEventsAsync()
    {
        if (!OperatingSystem.IsWindows()) return new("不是 Windows，未读取", []);
        try
        {
            using var process = new Process { StartInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "wevtutil.exe"),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
            } };
            foreach (var arg in new[] { "qe", "Application", "/q:*[System[(EventID=1000 or EventID=1001 or EventID=1002 or EventID=1026) and TimeCreated[timediff(@SystemTime) <= 172800000]]]", "/c:160", "/rd:true", "/f:xml", "/e:Events" })
                process.StartInfo.ArgumentList.Add(arg);
            if (!process.Start()) return new("系统查询未启动", []);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                var output = new StringBuilder();
                var buffer = new char[8192];
                int count;
                while ((count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (output.Length + count > 1_900_000) return new("事件数据超过采集上限", []);
                    output.Append(buffer, 0, count);
                }
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                if (process.ExitCode != 0) return new($"系统查询失败（退出码 {process.ExitCode}）", []);
                var xml = output.ToString().TrimStart('\uFEFF');
                return new("已查询（最多 160 条系统候选记录）", string.IsNullOrWhiteSpace(xml) ? [] : ParseWindowsEvents(xml));
            }
            catch (OperationCanceledException) { return new("系统查询超时", []); }
            finally { try { if (!process.HasExited) process.Kill(); } catch { } }
        }
        catch { return new("系统事件无法读取或解析", []); }
    }
}
