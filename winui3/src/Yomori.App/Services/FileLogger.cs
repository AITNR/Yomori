// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Yomori.Helpers;

namespace Yomori.Services;

/// <summary>
/// 按程序启动批次与自然日轮转写日志：logs/2026-05-26.log、logs/2026-05-26(2).log。
/// 跨午夜自动切分到新日期文件，避免常驻多天把日志全部堆在启动当天的文件里。
/// </summary>
public sealed class FileLogger
{
    private readonly object _lock = new();
    private readonly object _bindLock = new();
    private readonly Func<string> _todayProvider;
    private readonly Action<string>? _onRotated;
    private string _currentDate;
    private string _sessionLabel;
    private string _logPath;
    private string _boundPath;
    private int _bindingThreadId;

    public FileLogger(string logDir, Action<string>? onRotated = null) : this(logDir, null, onRotated)
    {
    }

    internal FileLogger(string logDir, Func<string>? todayProvider, Action<string>? onRotated = null)
    {
        LogDir = logDir;
        _todayProvider = todayProvider ?? FormatHelper.TodayText;
        _onRotated = onRotated;
        Directory.CreateDirectory(LogDir);
        PruneOldSessions();
        _currentDate = _todayProvider();
        (_sessionLabel, _logPath) = ClaimSessionFile(_currentDate);
        _boundPath = _logPath;
    }

    public string LogDir { get; }

    public string LogPath
    {
        get { lock (_lock) return _logPath; }
    }

    public string SessionLabel
    {
        get { lock (_lock) return _sessionLabel; }
    }

    public string MakeLine(string message) => $"[{FormatHelper.NowTimeText()}] {message}";

    /// <summary>写入一行并返回格式化后的内容。</summary>
    public string Log(string message)
    {
        var line = MakeLine(message);
        WriteLine(line);
        return line;
    }

    public void WriteLine(string line)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(LogDir);
                RotateIfDateChangedLocked();
                var needsBind = _onRotated is not null
                    && !string.Equals(_boundPath, _logPath, StringComparison.Ordinal)
                    && Volatile.Read(ref _bindingThreadId) != Environment.CurrentManagedThreadId;
                if (!needsBind)
                {
                    File.AppendAllText(_logPath, line.TrimEnd() + Environment.NewLine, new UTF8Encoding(false));
                    return;
                }
            }
            catch
            {
                // 日志写入失败不应影响主流程
                return;
            }
        }

        // 跨日轮转慢路径：先在 _lock 外、_bindLock 内完成诊断绑定，再写入新文件的首行，
        // 消除「新文件已落盘但尚未绑定诊断记录」期间导出或崩溃漏收日志的窗口。
        lock (_bindLock)
        {
            string? toBind;
            lock (_lock)
            {
                toBind = !string.Equals(_boundPath, _logPath, StringComparison.Ordinal) ? _logPath : null;
            }

            if (toBind is not null)
            {
                Volatile.Write(ref _bindingThreadId, Environment.CurrentManagedThreadId);
                try
                {
                    _onRotated?.Invoke(toBind);
                }
                catch
                {
                    // 轮转回调失败不影响写日志
                }
                finally
                {
                    Volatile.Write(ref _bindingThreadId, 0);
                    lock (_lock)
                    {
                        if (string.Equals(_logPath, toBind, StringComparison.Ordinal))
                        {
                            _boundPath = toBind;
                        }
                    }
                }
            }
        }

        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(LogDir);
                File.AppendAllText(_logPath, line.TrimEnd() + Environment.NewLine, new UTF8Encoding(false));
            }
            catch
            {
                // 日志写入失败不应影响主流程
            }
        }
    }

    private void RotateIfDateChangedLocked()
    {
        var today = _todayProvider();
        if (string.Equals(today, _currentDate, StringComparison.Ordinal))
        {
            return;
        }

        _currentDate = today;
        PruneOldSessions();
        (_sessionLabel, _logPath) = ClaimSessionFile(today);
    }

    /// <summary>构造 session 标记，用于日志总结器隔离不同脚本的日志段。</summary>
    public static string BuildSessionMarker(string taskName, string markerType) =>
        $"===== SESSION {markerType.Trim().ToUpperInvariant()} : {taskName} =====";

    /// <summary>会话日志文件名：<c>2026-10-09.log</c> 与同日的 <c>2026-10-09(2).log</c>。</summary>
    private static readonly Regex SessionLogName = new(@"^\d{4}-\d{2}-\d{2}(\(\d+\))?\.log$", RegexOptions.IgnoreCase);

    /// <summary>保留最近多少份会话日志。日志的价值全在"最近几次"，更早的留着只是占盘。</summary>
    private const int MaxSessionLogs = 20;

    /// <summary>
    /// 删掉超出份数的<b>会话日志</b>，避免 logs/ 只增不减。
    ///
    /// 三条纪律（碰坏任意一条都可能删掉不该删的东西）：
    ///   ① <b>只认会话日志的命名</b>（<c>YYYY-MM-DD.log</c> / <c>YYYY-MM-DD(N).log</c>）。
    ///      <c>crash.log</c> 不在这个模式里 —— 它由 <c>CrashLog</c> 自己按 4MB 轮转，
    ///      <c>last_run.state</c>、<c>agent_boot.log</c> 同理，这里一律不碰。
    ///   ② <b>按最后写入时间排序</b>，不是按文件名：同一天多次启动会生成 (2)(3)(4)…
    ///      文件名字典序与真实新旧不总是一致。
    ///   ③ <b>只在启动时做一次</b>，且全程 try/catch —— 清理失败绝不能影响记日志本身；
    ///      日志目录在 OneDrive 下，被同步占用而删不掉是常态，静默跳过即可。
    /// </summary>
    private void PruneOldSessions()
    {
        try
        {
            var dir = new DirectoryInfo(LogDir);
            if (!dir.Exists)
            {
                return;
            }

            var sessions = new List<FileInfo>();
            foreach (var file in dir.EnumerateFiles("*.log"))
            {
                if (SessionLogName.IsMatch(file.Name))
                {
                    sessions.Add(file);
                }
            }

            if (sessions.Count <= MaxSessionLogs)
            {
                return;
            }

            var stale = sessions
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxSessionLogs)
                .ToList();

            foreach (var file in stale)
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                    // 单个文件删不掉（被同步/占用）不影响其余清理
                }
            }
        }
        catch
        {
            // 清理失败绝不能影响记日志
        }
    }

    /// <summary>
    /// 使用 <see cref="FileMode.CreateNew"/> 原子占用指定日期的不冲突会话日志文件，
    /// 防止多会话/多进程在启动或跨午夜同时轮转时选中并共享同一份业务日志。
    /// </summary>
    private (string Label, string Path) ClaimSessionFile(string baseName)
    {
        Directory.CreateDirectory(LogDir);
        for (var index = 1; index <= 10000; index++)
        {
            var label = index == 1 ? baseName : $"{baseName}({index})";
            var path = Path.Combine(LogDir, label + ".log");
            try
            {
                using var stream = new FileStream(
                    path,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                return (label, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // 已被其他实例或同日早先会话原子占用，顺延下一个序号
            }
            catch
            {
                // 目录不可写等异常不阻塞主流程，退回计算出的目标路径
                return (label, path);
            }
        }

        var fallbackLabel = $"{baseName}({Environment.ProcessId})";
        return (fallbackLabel, Path.Combine(LogDir, fallbackLabel + ".log"));
    }
}
