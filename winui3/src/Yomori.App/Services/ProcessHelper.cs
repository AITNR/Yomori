// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Yomori.Services;

/// <summary>
/// 一次"结束进程"尝试的结果。
///
/// 为什么要它：原来 <c>taskkill</c> 是"发了就算完"，输出与退出码全丢，
/// 日志里只留下"正在结束 X"。于是**没人能判断到底关掉没有** ——
/// 用户对着还在跑的游戏，只能猜是没杀掉还是画面没刷新（真机踩过）。
/// </summary>
public sealed class ProcessTerminateResult
{
    public ProcessTerminateResult(bool ok, int exitCode, string detail)
    {
        Ok = ok;
        ExitCode = exitCode;
        Detail = detail ?? string.Empty;
    }

    /// <summary>是否确认结束（或本来就不存在）。</summary>
    public bool Ok { get; }

    /// <summary>taskkill 的退出码；托管 API 或跳过时为 -1。</summary>
    public int ExitCode { get; }

    /// <summary>失败原因 / 补充说明（taskkill 的 stderr 或托管 API 的异常消息）。</summary>
    public string Detail { get; }

    public static ProcessTerminateResult Skip(string reason) => new(true, -1, reason);

    /// <summary>日志用的一行摘要。</summary>
    public string Summary => Ok
        ? (Detail.Length > 0 ? "已结束（" + Detail + "）" : "已结束")
        : (Detail.Length > 0 ? $"未能结束：{Detail}" : "未能结束");

    /// <summary>失败时给用户的下一步建议 —— 绝大多数情况是权限/自我保护。</summary>
    public string Hint => Ok
        ? string.Empty
        : "目标进程可能带反作弊保护、或属于更高权限的运行环境，普通权限结束不了。";
}

/// <summary>
/// 一次进程快照里的一条：PID、父 PID、镜像名（带 <c>.exe</c>）。
///
/// 有了父 PID，才能自己按父子关系列出"某个进程派生了哪些后代"。
/// 这件事 .NET 的 <c>Kill(entireProcessTree: true)</c> 干不可靠（实测漏后代），见 <see cref="ProcessHelper.TerminateProcessTree"/>。
/// </summary>
public sealed class ProcessSnapshotEntry
{
    public ProcessSnapshotEntry(int pid, int parentPid, string name)
    {
        Pid = pid;
        ParentPid = parentPid;
        Name = (name ?? string.Empty).Trim();
    }

    public int Pid { get; }

    public int ParentPid { get; }

    /// <summary>镜像名，Windows 给的本来带 <c>.exe</c>（如 <c>March7th Assistant.exe</c>）。</summary>
    public string Name { get; }

    public override string ToString() => Name.Length > 0 ? $"{Name}(PID {Pid})" : $"PID {Pid}";
}

/// <summary>
/// 进程 / 窗口探测与清理。
/// 对应 Python 版 ScriptRunnerWorker 中的 tasklist / EnumWindows / taskkill 逻辑。
/// </summary>
public static class ProcessHelper
{
    private const int CommandlineQueryTimeoutMs = 8000;
    private const long CommandlineCacheTtlMs = 750;
    private const int CommandlineCacheCapacity = 32;
    private const int CommandlineOutputLimit = 128;
    private static readonly Regex TasklistCsvRow = new(
        @"\A\x22(?<image>[^\x22]+)\x22,\x22(?<pid>[0-9]{1,10})\x22(?:,\x22[^\x22]*\x22){3}\z",
        RegexOptions.CultureInvariant);
    private const string CommandlineQueryScript = """
        $ProgressPreference = 'SilentlyContinue'
        try {
            $pattern = '*' + $env:YOMORI_CIM_PATTERN + '*'
            $found = Get-CimInstance Win32_Process -ErrorAction Stop |
                Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -like $pattern } |
                Select-Object -First 1 -ExpandProperty ProcessId
            if ($null -eq $found) { [Console]::Out.WriteLine('absent') }
            else { [Console]::Out.WriteLine('hit') }
        } catch {
            $errorCode = [int]$_.Exception.HResult
            $cimStatus = -1
            if ($_.Exception -is [Microsoft.Management.Infrastructure.CimException]) {
                $cimStatus = [int]$_.Exception.NativeErrorCode
            }
            [Console]::Out.WriteLine(('error:{0}:{1}' -f $errorCode, $cimStatus))
            exit 1
        }
        """;
    private static readonly string EncodedCommandlineQuery = Convert.ToBase64String(Encoding.Unicode.GetBytes(CommandlineQueryScript));

    /// <summary>
    /// cmdline_keyword 的轮询节拍是 250ms，而一次 CIM 查询本身通常更贵。
    /// 以进程级缓存合并同一关键词的短时间查询；false 也缓存，才能覆盖“尚未出现”的高频轮询。
    /// </summary>
    private static readonly CommandlineKeywordQueryCache s_commandlineKeywordQueries =
        new(QueryCommandlineKeyword, TimeSpan.FromMilliseconds(CommandlineCacheTtlMs), CommandlineCacheCapacity);

    /// <summary>去掉 <c>.exe</c> 的镜像名（<c>Process.ProcessName</c> 不带扩展名，比较前必须统一）。</summary>
    public static string BareImageName(string? imageName)
    {
        var text = (imageName ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        return text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? text[..^4] : text;
    }

    /// <summary>
    /// 任务名要拿去**按名字**清理时，先确认它"像个镜像名"。
    ///
    /// 为什么需要这道闸：任务名可能是「原神日常」这种给人看的显示名，
    /// 直接拿去做 <c>taskkill /IM</c> 不但打不中，还有误杀同名程序的风险。
    /// 判定从宽（.exe 结尾、或单个词）—— 因为任务名在本工程里绝大多数就是 exe 名，
    /// 而漏掉它的代价是"子进程漏网"（见 <see cref="TerminateProcessTree"/> 的案例）。
    /// </summary>
    public static bool LooksLikeImageName(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0 || text.Length > 128)
        {
            return false;
        }

        if (text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !text.Contains('/') && !text.Contains('\\') && !text.Contains(' ');
    }

    /// <summary>
    /// 一次 Toolhelp32 快照拿全系统的 PID / 父 PID / 镜像名。
    /// 失败（极少数受限环境）返回空表，调用方按"拿不到父子关系"降级即可。
    /// </summary>
    public static List<ProcessSnapshotEntry> SnapshotProcesses() => SnapshotProcesses(out _);

    internal static List<ProcessSnapshotEntry> SnapshotProcesses(out bool complete, string? correlation = null,
        Action<string, Exception>? report = null)
    {
        const int ErrorNoMoreFiles = 18;
        complete = false;
        var result = new List<ProcessSnapshotEntry>();
        var snapshot = IntPtr.Zero;
        try
        {
            snapshot = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.Th32csSnapProcess, 0);
            if (snapshot == IntPtr.Zero || snapshot == NativeMethods.InvalidHandleValue)
            {
                Report("process.snapshot-create", new Win32Exception(Marshal.GetLastPInvokeError()));
                return result;
            }

            var size = Marshal.SizeOf<NativeMethods.ProcessEntry32W>();
            var entry = new NativeMethods.ProcessEntry32W { dwSize = size };
            if (!NativeMethods.Process32FirstW(snapshot, ref entry))
            {
                var error = Marshal.GetLastPInvokeError();
                complete = error == ErrorNoMoreFiles;
                if (!complete) Report("process.snapshot-first", new Win32Exception(error));
                return result;
            }

            while (true)
            {
                var pid = (int)entry.th32ProcessID;
                if (pid > 0)
                {
                    result.Add(new ProcessSnapshotEntry(pid, (int)entry.th32ParentProcessID, entry.szExeFile ?? string.Empty));
                }

                // 每轮用新结构体，避免上一轮较长的镜像名残留在缓冲区里
                entry = new NativeMethods.ProcessEntry32W { dwSize = size };
                if (!NativeMethods.Process32NextW(snapshot, ref entry))
                {
                    var error = Marshal.GetLastPInvokeError();
                    complete = error == ErrorNoMoreFiles;
                    if (!complete) Report("process.snapshot-next", new Win32Exception(error), result.Count);
                    break;
                }
            }
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.process-helper.snapshot-processes.e0c538dd", handledRoute: true);
            Report("process.snapshot", error, result.Count);
        }
        finally
        {
            if (snapshot != IntPtr.Zero && snapshot != NativeMethods.InvalidHandleValue)
            {
                try
                {
                    if (!NativeMethods.CloseHandle(snapshot))
                        Report("process.snapshot-close", new Win32Exception(Marshal.GetLastPInvokeError()));
                }
                catch (Exception error)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.process-helper.snapshot-processes.a13caac7", handledRoute: true);
                    Report("process.snapshot-close", error);
                }
            }
        }

        return result;

        void Report(string operation, Exception error, int? count = null)
        {
            if (report is not null) report(operation, error);
            else FailureLog.Write(operation, error, correlation, (error as Win32Exception)?.NativeErrorCode, observations: count);
        }
    }

    /// <summary>
    /// 收集 <paramref name="pid"/> 的**全部后代**（不含自己），父在前的 BFS 顺序（越靠后 = 越深）。
    ///
    /// 关键性质：进程死了之后，它的子进程仍带着**原始父 PID**（Windows 不会重新认父），
    /// 所以"根已经退出、只剩孤儿"的场景照样能列出来 —— 这正是漏网事故里最难查的那一半。
    /// </summary>
    public static List<ProcessSnapshotEntry> DescendantsOf(int pid, List<ProcessSnapshotEntry>? snapshot = null)
    {
        var result = new List<ProcessSnapshotEntry>();
        if (pid <= 0)
        {
            return result;
        }

        var all = snapshot ?? SnapshotProcesses();
        if (all.Count == 0)
        {
            return result;
        }

        var seen = new HashSet<int> { pid };
        var queue = new Queue<int>();
        queue.Enqueue(pid);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var item in all)
            {
                if (item.ParentPid != current || !seen.Add(item.Pid))
                {
                    continue;
                }

                result.Add(item);
                queue.Enqueue(item.Pid);
            }
        }

        return result;
    }

    /// <summary>
    /// 指定 PID 是否**还是原来那个进程**（镜像名一致）。
    /// 加名字校验是为了防 PID 被系统复用后把"新来的无关进程"误判成残留。
    /// </summary>
    public static bool IsSameProcessAlive(int pid, string? imageName, string? correlation = null)
        => ObserveSameProcess(pid, imageName, correlation) is not false;

    internal static bool? ObserveSameProcess(int pid, string? imageName, string? correlation = null)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            var bare = BareImageName(imageName);
            if (bare.Length == 0)
            {
                return true;
            }

            return string.Equals(process.ProcessName, bare, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.process-helper.observe-same-proces.6ee27da2", handledRoute: true);
            // 查不到 = 已经退出了
            return false;
        }
        catch (Exception error)
        {
            FailureLog.Write("process.identity-query", error, correlation, pid, level: FailureLog.Level.Warning);
            return null;
        }
    }

    /// <summary>把用户填写的进程名转成 taskkill /IM 可尝试的名称。</summary>
    public static List<string> ProcessNameCandidates(string? raw)
    {
        var result = new List<string>();
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return result;
        }

        var name = Path.GetFileName(text);
        AddUnique(result, name);
        if (!text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            AddUnique(result, name + ".exe");
        }

        return result;
    }

    /// <summary>
    /// 按 Windows 镜像名检测进程是否在运行。
    /// 优先用托管 API（快、不受系统语言 / 代码页影响），失败再回落到 tasklist（与 Python 版一致）。
    /// 名称可以不带 .exe，也可以写成路径，内部会展开候选名。
    /// </summary>
    public static bool IsProcessNameRunning(string processName)
        => ObserveProcessName(processName) is true;

    internal static bool? ObserveProcessName(string processName, string? correlation = null,
        Action<string, int, Exception>? report = null)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var complete = true;
        foreach (var candidate in ProcessNameCandidates(processName))
        {
            var present = ObserveExactImage(candidate, correlation, report);
            if (present is true) return true;
            complete &= present.HasValue;
        }

        return complete ? false : null;
    }

    /// <summary>单个镜像名（可带 .exe）的检测：托管枚举为主，只有枚举本身失败才回落 tasklist。</summary>
    private static bool? ObserveExactImage(string imageName, string? correlation, Action<string, int, Exception>? report)
    {
        var bare = imageName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? imageName[..^4]
            : imageName;
        if (bare.Length == 0)
        {
            return false;
        }

        try
        {
            // 【枚举成功且为空 = 确实不在，不要再回落 tasklist】
            // 原先无论命中与否都会落到 TasklistHasImage —— 而 tasklist 是外部进程，
            // 一次约 2 秒。清理名单里绝大多数名字在停止那一刻早就退出了，
            // 于是每条「未在运行」都要白等 2-3 秒：真机一次停止有 8 次，光这就 20 秒。
            var processes = Process.GetProcessesByName(bare);
            foreach (var process in processes) process.Dispose();
            return processes.Length != 0;
        }
        catch (Exception error)
        {
            ReportProcessLookup("process-monitor.enumerate-image", 0, error, correlation, report);
            var result = RunHidden(Path.Combine(Environment.SystemDirectory, "tasklist.exe"),
                $"/FI \"IMAGENAME eq {imageName}\" /FO CSV /NH", 5000, preserveOutput: true, correlation: correlation,
                requireEmptyStandardError: true);
            if (!result.Ok)
            {
                FailureLog.Write("process-monitor.tasklist-failed", correlation: correlation, code: result.ExitCode);
                return null;
            }

            var observed = ParseTasklistImage(result.Detail, imageName);
            if (observed is null)
                FailureLog.Write("process-monitor.tasklist-invalid-output", correlation: correlation, observations: result.Detail.Length);
            return observed;
        }
    }

    internal static bool? ParseTasklistImage(string output, string imageName)
    {
        var bare = BareImageName(imageName);
        var recognized = false;
        var unexpected = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("INFO: No tasks are running which match", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("信息: 没有运行的任务", StringComparison.Ordinal) ||
                line.StartsWith("没有运行的任务匹配", StringComparison.Ordinal))
            {
                recognized = true;
                continue;
            }
            var row = TasklistCsvRow.Match(line);
            if (!row.Success || !uint.TryParse(row.Groups["pid"].Value,
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                unexpected = true;
                continue;
            }
            recognized = true;
            if (string.Equals(BareImageName(row.Groups["image"].Value), bare, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return recognized && !unexpected ? false : null;
    }

    /// <summary>兜底：按进程名 / 主窗口标题包含关键词检测。</summary>
    public static bool IsProcessKeywordPresent(string keyword)
        => ObserveProcessKeyword(keyword) is true;

    internal static bool? ObserveProcessKeyword(string keyword, string? correlation = null,
        Action<string, int, Exception>? report = null)
    {
        var text = (keyword ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return false;
        }

        if (ObserveProcessName(text, correlation, report) is true) return true;

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.process-helper.observe-process-key.3d3387de", handledRoute: true);
            ReportProcessLookup("process-monitor.enumerate-keyword", 0, error, correlation, report);
            return null;
        }

        var complete = true;
        var currentPid = Environment.ProcessId;
        try
        {
            foreach (var process in processes)
            {
                var pid = 0;
                try
                {
                    pid = process.Id;
                    if (pid == currentPid) continue;
                    if (process.ProcessName.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                        process.MainWindowTitle.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (Exception error)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.process-helper.observe-process-key.2dc1f372", handledRoute: true);
                    if (pid > 0 && error is (ArgumentException or InvalidOperationException) &&
                        ObserveSameProcess(pid, null, correlation) is false) continue;
                    complete = false;
                    ReportProcessLookup("process-monitor.read-candidate", pid, error, correlation, report);
                }
            }
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }

        return complete ? false : null;
    }

    private static void ReportProcessLookup(string stage, int pid, Exception error, string? correlation,
        Action<string, int, Exception>? report)
    {
        if (report is not null) report(stage, pid, error);
        else FailureLog.Write(stage, error, correlation, pid, FailureLog.Level.Warning);
    }

    /// <summary>按命令行关键词检测（PowerShell / CIM，沿用 Python 版实现）。</summary>
    public static bool IsCommandlineKeywordRunning(string keyword)
        => ObserveCommandlineKeyword(keyword) == true;

    internal static bool? ObserveCommandlineKeyword(string keyword) => s_commandlineKeywordQueries.Lookup(keyword);

    /// <summary>
    /// 执行一次真实的 CIM 查询。输出读取与进程等待并行，确保 8 秒预算覆盖整个调用，
    /// 而不是只覆盖读取结束后的 <see cref="Process.WaitForExit(int)"/>。
    /// </summary>
    private static bool? QueryCommandlineKeyword(string text)
    {
        var id = Guid.NewGuid().ToString("N");
        var timer = Stopwatch.StartNew();
        var stage = "start";
        Process? process = null;
        var exited = false;

        try
        {
            var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", EncodedCommandlineQuery })
                startInfo.ArgumentList.Add(argument);
            startInfo.Environment["YOMORI_CIM_PATTERN"] = text;

            process = Process.Start(startInfo);
            if (process is null)
            {
                FailureLog.Write("process.commandline-start-empty", correlation: id);
                return null;
            }

            stage = "read-pipes";
            var outputTask = ReadProbeOutputAsync(process.StandardOutput, CommandlineOutputLimit);
            var errorTask = ReadProbeOutputAsync(process.StandardError, 0);
            ObserveReadFailures("process.commandline-read-pipes", id, outputTask, errorTask);
            int RemainingMs() => (int)Math.Max(0, CommandlineQueryTimeoutMs - timer.ElapsedMilliseconds);

            stage = "wait";
            exited = process.WaitForExit(RemainingMs());
            if (!exited)
            {
                FailureLog.Write("process.commandline-query-timeout", correlation: id, code: process.Id,
                    elapsedMs: timer.ElapsedMilliseconds);
                return null;
            }

            stage = "read-pipes";
            if (!Task.WaitAll(new Task[] { outputTask, errorTask }, RemainingMs()))
            {
                FailureLog.Write("process.commandline-pipes-timeout", correlation: id, code: process.Id,
                    elapsedMs: timer.ElapsedMilliseconds);
                return null;
            }

            stage = "result";
            return ParseCommandlineQueryResult(outputTask.Result.Prefix, outputTask.Result.Length,
                errorTask.Result.Length, process.ExitCode, id, timer.ElapsedMilliseconds);
        }
        catch (Exception error)
        {
            FailureLog.Write($"process.commandline-{stage}", error, id, elapsedMs: timer.ElapsedMilliseconds);
            return null;
        }
        finally
        {
            if (process is not null)
            {
                if (!exited) StopCommandlineQuery(process, id, timer);
                try { process.Dispose(); }
                catch (Exception error) { FailureLog.Write("process.commandline-release", error, id); }
            }
        }
    }

    private static void StopCommandlineQuery(Process process, string correlation, Stopwatch timer)
    {
        try
        {
            if (!process.HasExited) process.Kill(true);
            if (!process.WaitForExit(500))
                FailureLog.Write("process.commandline-stop-unconfirmed", correlation: correlation, elapsedMs: timer.ElapsedMilliseconds);
        }
        catch (Exception error)
        {
            FailureLog.Write("process.commandline-stop-query", error, correlation, elapsedMs: timer.ElapsedMilliseconds);
        }
    }

    internal static bool? ParseCommandlineQueryResult(string prefix, long stdoutLength, long stderrLength, int exitCode,
        string correlation, long elapsedMs)
    {
        if (stderrLength != 0)
            FailureLog.Write("process.commandline-stderr", correlation: correlation, observations: (int)Math.Min(int.MaxValue, stderrLength), elapsedMs: elapsedMs);
        if (exitCode != 0)
        {
            FailureLog.Write("process.commandline-query-exit", correlation: correlation, code: exitCode, elapsedMs: elapsedMs);
            if (stdoutLength == prefix.Length && exitCode == 1)
            {
                var fields = prefix.Trim().Split(':');
                if (fields.Length == 3 && fields[0] == "error" &&
                    int.TryParse(fields[1], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var hresult) &&
                    int.TryParse(fields[2], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var status))
                {
                    FailureLog.Write("process.commandline-cim-hresult", correlation: correlation, code: hresult, elapsedMs: elapsedMs);
                    if (status >= 0) FailureLog.Write("process.commandline-cim-status", correlation: correlation, code: status, elapsedMs: elapsedMs);
                }
            }
            return null;
        }
        if (stderrLength != 0) return null;
        if (stdoutLength == prefix.Length)
        {
            switch (prefix.Trim())
            {
                case "hit": return true;
                case "absent": return false;
            }
        }
        FailureLog.Write("process.commandline-invalid-output", correlation: correlation, observations: (int)Math.Min(int.MaxValue, stdoutLength), elapsedMs: elapsedMs);
        return null;
    }

    private static async Task<(string Prefix, long Length)> ReadProbeOutputAsync(StreamReader reader, int prefixLimit)
    {
        var prefix = new StringBuilder(prefixLimit);
        var buffer = new char[512];
        long length = 0;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
            prefix.Append(buffer, 0, Math.Min(read, prefixLimit - prefix.Length));
        }
        return (prefix.ToString(), length);
    }

    private static void ObserveReadFailures(string operation, string? correlation, params Task[] tasks)
    {
        _ = Task.WhenAll(tasks).ContinueWith(
            task => FailureLog.Write(operation, task.Exception, correlation),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>是否存在包含指定关键词的可见窗口。</summary>
    public static bool IsWindowTitlePresent(string keyword)
    {
        var text = (keyword ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return false;
        }

        var lower = text.ToLowerInvariant();
        foreach (var title in VisibleWindowTitles())
        {
            if (title.ToLowerInvariant().Contains(lower))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsOkWindowProcess(string scriptPath, string imagePath)
    {
        var name = Path.GetFileNameWithoutExtension(scriptPath);
        var directory = Path.GetDirectoryName(scriptPath);
        if (directory is null || !name.StartsWith("ok", StringComparison.OrdinalIgnoreCase)) return false;

        if (Path.GetExtension(scriptPath).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(scriptPath, imagePath, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(Path.Combine(directory, "ok.exe"), imagePath, StringComparison.OrdinalIgnoreCase)) return true;

        var imageName = Path.GetFileName(imagePath);
        if (!imageName.Equals("pythonw.exe", StringComparison.OrdinalIgnoreCase) &&
            !imageName.Equals("python.exe", StringComparison.OrdinalIgnoreCase)) return false;

        var pythonDirectory = Path.Combine(directory, "data", "apps", name, "python");
        return string.Equals(Path.GetDirectoryName(imagePath), pythonDirectory, StringComparison.OrdinalIgnoreCase);
    }

    internal static (IMonitoredProcess? Process, string Title, bool Complete) FindOkScriptWindow(string scriptPath,
        long launchedAt, uint sessionId, int? knownWindowPid, Action<string, int, int> report)
    {
        IMonitoredProcess? process = null;
        var title = string.Empty;
        var observedAt = DateTime.UtcNow.ToFileTimeUtc();
        var windowClass = new StringBuilder(128);
        var complete = true;
        var enumerated = NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.GetWindow(hwnd, NativeMethods.GwOwner) != IntPtr.Zero)
                return true;

            // PyAppify 的更新界面与 ok-script 的 Qt 主窗口是独立的界面。
            if (NativeMethods.GetClassNameW(hwnd, windowClass, windowClass.Capacity) <= 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != 1400 && knownWindowPid is { } known &&
                    NativeMethods.GetWindowThreadProcessId(hwnd, out var failedPid) != 0 && unchecked((int)failedPid) == known)
                    complete = false;
                ReportWindowError("window-monitor.class", error, report);
                return true;
            }
            var className = windowClass.ToString();
            if (!className.StartsWith("Qt", StringComparison.Ordinal) || !className.Contains("QWindow", StringComparison.Ordinal))
                return true;

            if (NativeMethods.GetWindowThreadProcessId(hwnd, out var pid) == 0)
            {
                ReportWindowError("window-monitor.owner", Marshal.GetLastPInvokeError(), report);
                return true;
            }
            var target = unchecked((int)pid);
            var windowTitle = GetWindowTitle(hwnd, (stage, _, code) =>
            {
                report(stage, target, code);
                if (knownWindowPid == target) complete = false;
            });
            if (string.IsNullOrWhiteSpace(windowTitle)) return true;

            process = ProcessLauncher.OpenStartedProcess(pid, launchedAt, observedAt, sessionId,
                image => IsOkWindowProcess(scriptPath, image), report: (stage, candidate, code) =>
                {
                    report(stage, candidate, code);
                    if (knownWindowPid == candidate && stage != "process.attach-close") complete = false;
                });
            if (process is null) return true;
            title = windowTitle;
            return false;
        }, IntPtr.Zero);
        var enumerationError = Marshal.GetLastPInvokeError();
        if (!enumerated && process is null)
        {
            report("window-monitor.enumerate-ok", 0, enumerationError);
            complete = false;
        }
        return (process, title, complete);
    }

    /// <summary>
    /// 关键词 → 用于匹配**窗口标题 / 镜像名**的键（小写、已剥扩展名）。
    ///
    /// 为什么必须剥：镜像名（<c>ProcessName</c>）本来就不带 <c>.exe</c>，
    /// 窗口标题是「原神」「星穹铁道」这种人类可读文本也不会带 ——
    /// 而游戏本体的真实镜像名往往是英文（原神 = <c>YuanShen</c>、崩铁 = <c>StarRail</c>），
    /// 按名字 <c>taskkill /IM</c> 注定失败，**只剩按窗口标题兜底这一条路**能把游戏清掉。
    /// 拿带扩展名的原始关键词去比标题（「原神.exe」vs「原神」）会让这条路整个失效。
    /// </summary>
    public static string TitleMatchKey(string? keyword)
    {
        var text = (keyword ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var name = Path.GetFileNameWithoutExtension(text).Trim();
        return (name.Length == 0 ? text : name).ToLowerInvariant();
    }

    /// <summary>按窗口标题关键词收集窗口所属 PID。</summary>
    public static List<int> WindowPidsByKeyword(string keyword)
        => WindowPidsByKeyword(keyword, out _);

    internal static List<int> WindowPidsByKeyword(string keyword, out bool complete, string? correlation = null)
    {
        complete = true;
        var pids = new List<int>();
        var text = (keyword ?? string.Empty).Trim();
        if (text.Length == 0) return pids;

        var queryFailed = false;
        void Report(string stage, int _, int code)
        {
            if (code == 1400) return; // The window closed during the scan.
            queryFailed = true;
            ReportWindowError(stage, code, correlation: correlation);
        }
        var enumerated = NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
            {
                return true;
            }

            var title = GetWindowTitle(hwnd, Report);
            if (title is null || !title.Contains(text, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (NativeMethods.GetWindowThreadProcessId(hwnd, out var pid) == 0)
            {
                Report("window-monitor.owner", 0, Marshal.GetLastPInvokeError());
            }
            else if (!pids.Contains((int)pid))
            {
                pids.Add((int)pid);
            }

            return true;
        }, IntPtr.Zero);
        if (!enumerated) ReportWindowError("window-monitor.enumerate-cleanup", Marshal.GetLastPInvokeError(), correlation: correlation);
        complete = enumerated && !queryFailed;

        return pids;
    }

    /// <summary>枚举所有可见窗口标题。</summary>
    public static List<string> VisibleWindowTitles() => VisibleWindowTitles(out _, null);

    internal static List<string> VisibleWindowTitles(out bool complete, Action<string, int, int>? report)
    {
        var titles = new List<string>();
        var titleFailed = false;
        void ReportTitleError(string stage, int pid, int code)
        {
            titleFailed = true;
            ReportWindowError(stage, code, report);
        }
        var enumerated = NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
            {
                return true;
            }

            var title = GetWindowTitle(hwnd, ReportTitleError);
            if (title is not null)
            {
                titles.Add(title);
            }

            return true;
        }, IntPtr.Zero);
        if (!enumerated) ReportWindowError("window-monitor.enumerate-titles", Marshal.GetLastPInvokeError(), report);
        complete = enumerated && !titleFailed;

        return titles;
    }

    /// <summary>按镜像名结束进程树：taskkill /IM /T /F。返回结果用于日志回执。</summary>
    public static ProcessTerminateResult TerminateProcessName(string processName, string? correlation = null)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return ProcessTerminateResult.Skip("进程名为空");
        }

        // 【先查再杀】taskkill 哪怕目标根本不存在，也要花近 2 秒（实测 1931ms，
        // 它要跟内核做一轮往返）。清理名单里大量名字本来就是"已经不在"的状态，
        // 不先判断的话，每个名字白等 2 秒 —— 一次停止光这一项就能拖掉十几秒。
        var running = ObserveProcessName(processName, correlation);
        if (running is null)
        {
            FailureLog.Write("process.terminate-image-unconfirmed", correlation: correlation);
            return new ProcessTerminateResult(false, -1, "无法确认目标进程是否在运行");
        }
        if (running is false)
        {
            return ProcessTerminateResult.Skip("未在运行");
        }

        var result = RunHidden("taskkill", $"/IM \"{processName}\" /T /F", 10000, correlation: correlation);
        return new ProcessTerminateResult(result.Ok, result.ExitCode, result.Detail);
    }

    /// <summary>按 PID 结束进程树：taskkill /PID /T /F。返回结果用于日志回执。</summary>
    public static ProcessTerminateResult TerminatePidTree(int pid, string? correlation = null)
    {
        if (pid <= 0)
        {
            return ProcessTerminateResult.Skip("PID 无效");
        }

        // 同上：PID 已经被系统回收 / 进程早已退出时，别让 taskkill 白跑 2 秒。
        if (!IsSameProcessAlive(pid, null, correlation))
        {
            return ProcessTerminateResult.Skip("进程已不存在");
        }

        var result = RunHidden("taskkill", $"/PID {pid} /T /F", 10000, correlation: correlation);
        return new ProcessTerminateResult(result.Ok, result.ExitCode, result.Detail);
    }

    /// <summary>
    /// 一次 taskkill 结束多个 PID（`/PID a /PID b …`）。
    ///
    /// <para>【为什么需要】taskkill 的固定开销约 2 秒/次，与"杀几个进程"无关。
    /// 逐个调用的代价是 N×2 秒：真机日志里一次停止要清 12 个后代，光这就 24 秒，
    /// 用户看到的是"点了停止，十几秒后才轮到游戏本体"。</para>
    ///
    /// <para>只有 1 个时退回单个版本；0 个时直接算成功（本来就没有）。</para>
    /// </summary>
    public static ProcessTerminateResult TerminatePidTreeBatch(IReadOnlyList<int> pids, string? correlation = null)
    {
        var alive = new List<int>();
        foreach (var pid in pids)
        {
            if (pid > 0 && !alive.Contains(pid) && IsSameProcessAlive(pid, null, correlation))
            {
                alive.Add(pid);
            }
        }

        if (alive.Count == 0)
        {
            return new ProcessTerminateResult(true, -1, "进程都已不存在");
        }

        if (alive.Count == 1)
        {
            return TerminatePidTree(alive[0], correlation);
        }

        var arguments = new StringBuilder();
        foreach (var pid in alive)
        {
            arguments.Append("/PID ").Append(pid).Append(' ');
        }

        arguments.Append("/T /F");
        var result = RunHidden("taskkill", arguments.ToString(), 15000, correlation: correlation);
        return new ProcessTerminateResult(result.Ok, result.ExitCode, result.Detail);
    }

    /// <summary>
    /// 直接结束单个 PID，不走 taskkill（毫秒级）。返回 true = 已结束或本来就不在。
    /// 清理后代时先走这个，只有被拒的才退回批量 taskkill。
    /// </summary>
    public static bool TryKill(int pid, string? correlation = null) => pid > 0 && KillByPid(pid, correlation).Length == 0;

    /// <summary>
    /// 结束**整棵进程树**：taskkill 不成自己按 PPID 逐层收，最后**复查**才给结论。
    ///
    /// 【为什么不再信"托管 API 说成功"】2026-09-27 真机事故：
    /// 任务配的 `March7th Launcher.exe` 只是个壳，真正干活的引擎是它派生的 `March7th Assistant.exe`。
    /// 停止时 <c>taskkill /IM /T /F</c> 被拒（拒绝访问），降级 <c>Kill(entireProcessTree: true)</c>
    /// **回报"结束成功"，却只带走了根 PID**；漏网的子进程发现游戏窗口没了，
    /// 22:42:57 自己 `游戏终止 → 游戏启动` 把游戏重新拉起来，一直跑到 22:49 才收尾 ——
    /// 用户看到的就是"明明停止了，过一会又自己跑起来"。
    ///
    /// 所以本方法的纪律是：**任何结束动作之后都必须自己复查**，
    /// 结论只能来自"目标还在不在"，绝不来自 taskkill 的退出码或托管 API 没抛异常。
    ///
    /// 顺序也重要：父子关系必须在**动手之前**取（根一死，查询方就只剩孤儿记录），
    /// 结束时**从叶子往根**收（先断掉会自己重启的子进程，最后才收根）。
    /// </summary>
    public static ProcessTerminateResult TerminateProcessTree(int pid, string? correlation = null)
    {
        if (pid <= 0)
        {
            return ProcessTerminateResult.Skip("PID 无效");
        }

        // ① 先拍快照，把整棵树记下来 —— 动手之后父子关系就变了
        var id = correlation ?? Guid.NewGuid().ToString("N");
        var snapshot = SnapshotProcesses(out var complete, id);
        var targets = DescendantsOf(pid, snapshot);
        var root = FindById(snapshot, pid);
        if (root is not null)
        {
            targets.Insert(0, root);
        }

        if (targets.Count == 0)
        {
            if (!complete) return IncompleteCleanup();
            // 根和后代都查不到 = 本来就不在
            return new ProcessTerminateResult(true, -1, "进程已不存在");
        }

        // ② taskkill 便宜且能带上我们枚举不到的层，先让它试一把
        var viaTaskkill = TerminatePidTree(pid, id);

        // ③ 复查①：不看退出码，看进程还在不在
        var remaining = AliveTargets(targets, id);
        if (remaining.Count == 0)
        {
            if (!complete) return IncompleteCleanup();
            var how = viaTaskkill.Ok ? viaTaskkill.Detail : "taskkill 报错但复查确认已无残留";
            return new ProcessTerminateResult(true, viaTaskkill.ExitCode, DescribeKilled(targets, how));
        }

        // ④ 剩下的自己动手，**从叶子往根**（BFS 顺序倒过来就是最深优先）
        var failures = new List<string>();
        for (var i = remaining.Count - 1; i >= 0; i--)
        {
            var item = remaining[i];
            var reason = KillByPid(item.Pid, id);
            if (reason.Length > 0)
            {
                failures.Add($"{item}：{reason}");
            }
        }

        // ⑤ 复查②：结论必须是查出来的，不是猜出来的
        Thread.Sleep(200);
        var stillAlive = AliveTargets(targets, id);
        if (stillAlive.Count == 0)
        {
            if (!complete) return IncompleteCleanup();
            var how = viaTaskkill.Ok ? "taskkill 部分生效" : "taskkill 被拒，改用托管 API 逐层结束";
            return new ProcessTerminateResult(true, -1, DescribeKilled(targets, how));
        }

        var names = new List<string>();
        foreach (var item in stillAlive)
        {
            AddUnique(names, item.ToString());
        }

        var prefix = failures.Count > 0 ? string.Join("；", failures) + "；" : string.Empty;
        FailureLog.Write("process.tree-residual", correlation: id, code: pid, observations: stillAlive.Count);
        return new ProcessTerminateResult(
            false,
            -1,
            $"{prefix}整树 {targets.Count} 个进程中仍有 {stillAlive.Count} 个在运行：{string.Join("、", names)}");

        ProcessTerminateResult IncompleteCleanup()
        {
            FailureLog.Write("process.tree-cleanup-unverified", correlation: id, code: pid, observations: targets.Count);
            return new ProcessTerminateResult(false, -1, "进程快照不完整，无法确认整棵进程树已结束。");
        }
    }

    private static ProcessSnapshotEntry? FindById(List<ProcessSnapshotEntry> snapshot, int pid)
    {
        foreach (var item in snapshot)
        {
            if (item.Pid == pid)
            {
                return item;
            }
        }

        return null;
    }

    private static List<ProcessSnapshotEntry> AliveTargets(List<ProcessSnapshotEntry> targets, string correlation)
    {
        var result = new List<ProcessSnapshotEntry>();
        foreach (var item in targets)
        {
            if (IsSameProcessAlive(item.Pid, item.Name, correlation))
            {
                result.Add(item);
            }
        }

        return result;
    }

    /// <summary>结束单个 PID（不管后代 —— 后代由调用方按顺序各自处理）。返回空串 = 成功或本来就不在。</summary>
    private static string KillByPid(int pid, string? correlation = null)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill();
            if (process.WaitForExit(2000)) return string.Empty;
            FailureLog.Write("process.kill-wait-timeout", correlation: correlation, code: pid, elapsedMs: 2000);
            return "等待进程退出超时";
        }
        catch (ArgumentException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.process-helper.kill-by-pid.9980f137", handledRoute: true);
            return string.Empty;
        }
        catch (Exception ex)
        {
            FailureLog.Write("process.kill-by-pid", ex, correlation, pid);
            return ex.Message;
        }
    }

    private static string DescribeKilled(List<ProcessSnapshotEntry> targets, string how)
    {
        var names = new List<string>();
        foreach (var item in targets)
        {
            AddUnique(names, item.Name.Length > 0 ? item.Name : $"PID {item.Pid}");
        }

        var list = names.Count > 4
            ? string.Join("、", names.GetRange(0, 4)) + $" 等 {names.Count} 种"
            : string.Join("、", names);

        return $"整棵进程树 {targets.Count} 个进程已结束（{list}）；{how}";
    }

    /// <summary>
    /// 给指定进程的所有可见顶层窗口发 WM_CLOSE —— 走游戏自己的"正常退出"流程。
    ///
    /// 为什么要这条：对带反作弊保护的游戏，强制结束进程会被驱动拦下；
    /// 但"请求窗口关闭"是应用层消息，走的是游戏自己的退出逻辑，反作弊不拦。
    /// 代价是有些游戏会弹一个"确认退出"对话框，需要用户或后续按键确认。
    /// </summary>
    public static int CloseMainWindowsByPid(int pid, string? correlation = null)
    {
        if (pid <= 0)
        {
            return 0;
        }

        var closed = 0;
        try
        {
            var enumerated = NativeMethods.EnumWindows((hwnd, _) =>
            {
                if (NativeMethods.GetWindowThreadProcessId(hwnd, out var owner) == 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != 1400) FailureLog.Write("window-close.query-owner", new Win32Exception(error), correlation, pid);
                    return true;
                }
                if (owner != (uint)pid || !NativeMethods.IsWindowVisible(hwnd))
                {
                    return true;
                }

                if (NativeMethods.PostMessageW(hwnd, NativeMethods.WmClose, IntPtr.Zero, IntPtr.Zero))
                {
                    closed++;
                }
                else
                {
                    var error = Marshal.GetLastPInvokeError();
                    FailureLog.Write("window-close.post-message", new Win32Exception(error), correlation, pid);
                }

                return true;
            }, IntPtr.Zero);
            if (!enumerated)
                FailureLog.Write("window-close.enumerate", new Win32Exception(Marshal.GetLastPInvokeError()), correlation, pid);
        }
        catch (Exception error)
        {
            FailureLog.Write("window-close.find-and-post", error, correlation, pid);
        }

        return closed;
    }

    /// <summary>向当前前台窗口发送一次 Enter（仅用于用户明确确认过的启动确认框）。</summary>
    public static void PressEnter()
    {
        NativeMethods.keybd_event(NativeMethods.VkReturn, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VkReturn, 0, NativeMethods.KeyEventFKeyUp, UIntPtr.Zero);
    }

    private static string? GetWindowTitle(IntPtr hwnd, Action<string, int, int>? report = null)
    {
        var length = NativeMethods.GetWindowTextLengthW(hwnd);
        if (length <= 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != 0) ReportWindowError("window-monitor.title-length", error, report);
            return null;
        }

        var builder = new StringBuilder(length + 1);
        if (NativeMethods.GetWindowTextW(hwnd, builder, builder.Capacity) > 0) return builder.ToString();
        var copyError = Marshal.GetLastPInvokeError();
        if (copyError != 0) ReportWindowError("window-monitor.title-read", copyError, report);
        return null;
    }

    private static void ReportWindowError(string stage, int code, Action<string, int, int>? report = null, string? correlation = null)
    {
        // An enumerated window can disappear before its title or PID is read.
        if (code == 1400) return;
        if (report is not null) report(stage, 0, code);
        else FailureLog.Write(stage, new Win32Exception(code), correlation, code, FailureLog.Level.Warning);
    }

    /// <summary>
    /// 跑一个隐藏外部命令并**把结果带回来**。
    ///
    /// 为什么必须带回来：以前这里把 taskkill 的输出与退出码全丢掉、异常也吞掉，
    /// 于是"结束失败"和"结束成功"在日志里长得一模一样。
    /// 输出用异步读，避免子进程写满管道缓冲导致 WaitForExit 卡住（经典的死锁写法）。
    /// </summary>
    /// <summary>
    /// 跑一条不打算给人看的很短的控制台命令，返回 (成功, 退出码, 原文)。
    ///
    /// <para>给 `schtasks` 这类"只回一句话、但这句话就是失败原因"的工具用。输出按 OEM 编码
    /// （中文系统 CP936）解码，按 UTF-8 读会把原因读成问号。读管道是异步的 ——
    /// 子进程写满缓冲时同步读 `WaitForExit` 会死锁，这是本项目点名过的写法。</para>
    /// </summary>
    public static (bool Ok, int ExitCode, string Detail) RunCommand(
        string fileName, string arguments, int timeoutMs = 20000, bool preserveOutput = false, string? correlation = null)
        => RunHidden(fileName, arguments, timeoutMs, preserveOutput, correlation);

    private static (bool Ok, int ExitCode, string Detail) RunHidden(
        string fileName, string arguments, int timeoutMs, bool preserveOutput = false, string? correlation = null,
        bool requireEmptyStandardError = false)
    {
        var timer = Stopwatch.StartNew();
        var stage = "start-command";
        try
        {
            if (timeoutMs < Timeout.Infinite) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
            int RemainingMs() => timeoutMs == Timeout.Infinite ? Timeout.Infinite : (int)Math.Max(0, timeoutMs - timer.ElapsedMilliseconds);
            var startInfo = new ProcessStartInfo(fileName)
            {
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            // taskkill 在中文系统上按 ANSI/OEM 输出，用 UTF-8 读会乱码
            var encoding = ConsoleTextEncoding(correlation);
            startInfo.StandardOutputEncoding = encoding;
            startInfo.StandardErrorEncoding = encoding;

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                FailureLog.Write("process.start-returned-null", correlation: correlation);
                return (false, -1, $"无法启动 {fileName}");
            }

            stage = "open-command-pipes";
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            ObserveReadFailures("process.command-read-pipes", correlation, stdout, stderr);

            stage = "wait-command";
            bool exited;
            try
            {
                exited = process.WaitForExit(RemainingMs());
            }
            catch (Exception error)
            {
                FailureLog.Write("process.wait-command", error, correlation, elapsedMs: timer.ElapsedMilliseconds);
                StopHiddenCommand(process, correlation, timer);
                return (false, -1, error.Message);
            }

            if (!exited)
            {
                FailureLog.Write("process.wait-timeout", correlation: correlation, code: timeoutMs, elapsedMs: timer.ElapsedMilliseconds);
                StopHiddenCommand(process, correlation, timer);
                return (false, -1, $"{fileName} 超时（>{timeoutMs}ms）");
            }

            stage = "drain-command-pipes";
            if (!Task.WaitAll(new Task[] { stdout, stderr }, RemainingMs()))
            {
                FailureLog.Write("process.command-pipes-timeout", correlation: correlation, code: process.ExitCode,
                    elapsedMs: timer.ElapsedMilliseconds);
                return (false, process.ExitCode, $"{fileName} 已退出，输出读取超时（>{timeoutMs}ms）");
            }

            var exitCode = process.ExitCode;
            var standardError = stderr.Result;
            if (exitCode == 0 && !string.IsNullOrWhiteSpace(standardError))
            {
                FailureLog.Write("process.command-stderr", correlation: correlation, code: exitCode,
                    level: FailureLog.Level.Warning, observations: standardError.Length, elapsedMs: timer.ElapsedMilliseconds);
                if (requireEmptyStandardError) return (false, exitCode, $"{fileName} 返回了错误输出，结果未确认");
            }
            if (preserveOutput && exitCode == 0)
            {
                return (true, 0, stdout.Result.Trim());
            }

            var text = (standardError + stdout.Result).Trim();
            text = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (text.Length > 300)
            {
                text = text[..300];
            }

            if (exitCode != 0) FailureLog.Write("process.nonzero-exit", correlation: correlation, code: exitCode);
            return (exitCode == 0, exitCode, text);
        }
        catch (Exception ex)
        {
            FailureLog.Write("process." + stage, ex, correlation, elapsedMs: timer.ElapsedMilliseconds);
            return (false, -1, ex.Message);
        }
    }

    private static void StopHiddenCommand(Process process, string? correlation, Stopwatch timer)
    {
        var pid = process.Id;
        try { process.Kill(entireProcessTree: true); }
        catch (Exception error)
        {
            FailureLog.Write("process.command-stop-failed", error, correlation, pid, elapsedMs: timer.ElapsedMilliseconds);
        }

        try
        {
            var exited = process.WaitForExit(1000);
            FailureLog.Write(exited ? "process.command-root-exited" : "process.command-stop-timeout", correlation: correlation,
                code: pid, level: exited ? FailureLog.Level.Info : FailureLog.Level.Warning, elapsedMs: timer.ElapsedMilliseconds);
        }
        catch (Exception error)
        {
            FailureLog.Write("process.command-stop-wait-failed", error, correlation, pid, elapsedMs: timer.ElapsedMilliseconds);
        }
    }

    /// <summary>取当前系统控制台命令的 OEM 文本编码（如简体中文 CP936、繁体 CP950）；取不到再退回 CP936 / UTF-8。</summary>
    private static Encoding ConsoleTextEncoding(string? correlation)
    {
        var oemCp = System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
        if (oemCp > 0)
        {
            try
            {
                return Encoding.GetEncoding(oemCp);
            }
            catch (Exception error)
            {
                FailureLog.Write("process.command-oem-encoding", error, correlation, oemCp, FailureLog.Level.Warning);
            }
        }

        try
        {
            return Encoding.GetEncoding(936);
        }
        catch (Exception error)
        {
            FailureLog.Write("process.command-fallback-encoding", error, correlation, 936, FailureLog.Level.Warning);
            return Encoding.UTF8;
        }
    }

    private static void AddUnique(List<string> target, string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return;
        }

        foreach (var item in target)
        {
            if (string.Equals(item, text, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        target.Add(text);
    }
}

/// <summary>
/// 命令行关键词查询的有界短 TTL 缓存，并对同一关键词的并发查询做单飞合并。
///
/// <para>键按 <see cref="StringComparer.OrdinalIgnoreCase"/> 合并，因为 PowerShell 的
/// <c>-like</c> 默认不区分大小写；值仅在完成查询后开始计时，避免慢查询刚结束就被判为过期。</para>
/// <para>等待同一在途查询时使用 <see cref="Monitor.Wait(object)"/>，不引入第二套取消/超时语义；
/// 真实查询本身继续受原 8 秒上限约束。</para>
/// </summary>
internal sealed class CommandlineKeywordQueryCache
{
    private readonly object _sync = new();
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, bool?> _query;
    private readonly Func<long> _clock;
    private readonly long _ttlMilliseconds;
    private readonly int _capacity;

    internal CommandlineKeywordQueryCache(
        Func<string, bool?> query,
        TimeSpan ttl,
        int capacity,
        Func<long>? clock = null)
    {
        _query = query ?? throw new ArgumentNullException(nameof(query));
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl));
        }

        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _clock = clock ?? (() => Environment.TickCount64);
        _ttlMilliseconds = Math.Max(1L, (long)Math.Ceiling(ttl.TotalMilliseconds));
        _capacity = capacity;
    }

    internal bool? Lookup(string keyword)
    {
        var text = (keyword ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return false;
        }

        CacheEntry? ownedEntry = null;
        lock (_sync)
        {
            var now = _clock();
            RemoveExpiredLocked(now);

            if (_entries.TryGetValue(text, out var existing))
            {
                if (existing.InFlight)
                {
                    while (existing.InFlight)
                    {
                        Monitor.Wait(_sync);
                    }

                    return existing.Value;
                }

                if (now < existing.ExpiresAtMilliseconds)
                {
                    return existing.Value;
                }

                _entries.Remove(text);
            }

            if (MakeRoomLocked())
            {
                ownedEntry = new CacheEntry { InFlight = true };
                _entries[text] = ownedEntry;
            }
        }

        // 32 个关键词全部在途时仍允许查询，只是不进入缓存，保证表本身始终有界。
        return ownedEntry is null ? ExecuteSafely(text) : ExecuteAndPublish(text, ownedEntry);
    }

    private bool? ExecuteAndPublish(string keyword, CacheEntry entry)
    {
        var result = ExecuteSafely(keyword);
        lock (_sync)
        {
            entry.Value = result;
            entry.ExpiresAtMilliseconds = AddTtl(_clock());
            entry.InFlight = false;
            Monitor.PulseAll(_sync);
        }

        return result;
    }

    private bool? ExecuteSafely(string keyword)
    {
        try
        {
            return _query(keyword);
        }
        catch (Exception error)
        {
            FailureLog.Write("process.commandline-cache-query", error);
            return null;
        }
    }

    private void RemoveExpiredLocked(long now)
    {
        List<string>? expired = null;
        foreach (var pair in _entries)
        {
            if (!pair.Value.InFlight && now >= pair.Value.ExpiresAtMilliseconds)
            {
                (expired ??= new List<string>()).Add(pair.Key);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var key in expired)
        {
            _entries.Remove(key);
        }
    }

    private bool MakeRoomLocked()
    {
        if (_entries.Count < _capacity)
        {
            return true;
        }

        string? oldestKey = null;
        var oldestExpiry = long.MaxValue;
        foreach (var pair in _entries)
        {
            if (!pair.Value.InFlight && pair.Value.ExpiresAtMilliseconds < oldestExpiry)
            {
                oldestKey = pair.Key;
                oldestExpiry = pair.Value.ExpiresAtMilliseconds;
            }
        }

        if (oldestKey is null)
        {
            return false;
        }

        _entries.Remove(oldestKey);
        return true;
    }

    private long AddTtl(long now)
    {
        return now > long.MaxValue - _ttlMilliseconds
            ? long.MaxValue
            : now + _ttlMilliseconds;
    }

    private sealed class CacheEntry
    {
        public bool InFlight { get; set; }
        public bool? Value { get; set; }
        public long ExpiresAtMilliseconds { get; set; }
    }
}
