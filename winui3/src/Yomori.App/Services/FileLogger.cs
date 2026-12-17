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
    private readonly Func<string, bool>? _bindLog;
    private readonly Dictionary<string, int> _waitingForBind = new(StringComparer.OrdinalIgnoreCase);
    private string _currentDate;
    private SessionFile? _session;
    private int _bindingThreadId;

    private sealed class SessionFile(string label, string path)
    {
        internal string Label { get; } = label;
        internal string Name { get; } = label + ".log";
        internal string Path { get; } = path;
        internal bool IsBound { get; set; }
    }

    private readonly record struct WriteFailure(string Operation, Exception Error);

    public FileLogger(string logDir, Action<string>? onRotated = null) : this(logDir, null, onRotated)
    {
    }

    internal FileLogger(string logDir, Func<string>? todayProvider, Action<string>? onRotated = null)
        : this(logDir, todayProvider, onRotated is null ? null : path => { onRotated(path); return true; }, bindInitial: false)
    {
    }

    internal FileLogger(string logDir, Func<string, bool> bindLog, Func<string>? todayProvider = null)
        : this(logDir, todayProvider, bindLog, bindInitial: true)
    {
    }

    private FileLogger(string logDir, Func<string>? todayProvider, Func<string, bool>? bindLog, bool bindInitial)
    {
        LogDir = logDir;
        _todayProvider = todayProvider ?? FormatHelper.TodayText;
        _bindLog = bindLog;
        _currentDate = string.Empty;
        try
        {
            RotateIfDateChangedLocked();
        }
        catch (Exception error)
        {
            FailureLog.Write("file-logger.initialize", error);
            return;
        }
        if (_session is { } session)
        {
            Exception? bindingError = null;
            session.IsBound = !bindInitial || TryBindLog(session.Path, out bindingError);
            if (bindingError is not null) FailureLog.Write("file-logger.bind-session", bindingError);
        }
        PruneOldSessions();
    }

    public string LogDir { get; }

    public string LogPath
    {
        get { lock (_lock) return _session?.Path ?? string.Empty; }
    }

    public string SessionLabel
    {
        get { lock (_lock) return _session?.Label ?? string.Empty; }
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
        var failure = WriteLineCore(line, out var rotated, out var bindingError);
        if (failure is { } failed)
        {
            // Retain the raw line before reporting the failure to potentially redirected stderr.
            FailureLog.WriteEmergencyBusinessLine(line, reportLastResort: false);
            FailureLog.Write(failed.Operation, failed.Error);
        }
        else FailureLog.FlushPending();
        if (bindingError is not null) FailureLog.Write("file-logger.bind-session", bindingError);
        if (rotated) PruneOldSessions();
    }

    private WriteFailure? WriteLineCore(string line, out bool rotated, out Exception? bindingError)
    {
        rotated = false;
        bindingError = null;
        SessionFile session;
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(LogDir);
                rotated = RotateIfDateChangedLocked();
                session = _session!;
            }
            catch (Exception error)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.file-logger.write-line-core.3a867969", handledRoute: true);
                return new WriteFailure("file-logger.prepare", error);
            }

            if (_bindLog is null || session.IsBound ||
                Volatile.Read(ref _bindingThreadId) == Environment.CurrentManagedThreadId)
                return AppendLineLocked(session.Path, line);
            _waitingForBind.TryGetValue(session.Name, out var waiting);
            _waitingForBind[session.Name] = waiting + 1;
        }

        // Try the marker before appending to the selected file. A failed marker write only
        // defers the binding, and a later append can retry without losing the business line.
        try
        {
            lock (_bindLock)
            {
                var bound = session.IsBound || TryBindLog(session.Path, out bindingError);
                lock (_lock)
                {
                    session.IsBound = bound;
                    return AppendLineLocked(session.Path, line);
                }
            }
        }
        finally
        {
            lock (_lock)
            {
                var waiting = _waitingForBind[session.Name];
                if (waiting == 1) _waitingForBind.Remove(session.Name);
                else _waitingForBind[session.Name] = waiting - 1;
            }
        }
    }

    private bool TryBindLog(string path, out Exception? bindingError)
    {
        bindingError = null;
        Volatile.Write(ref _bindingThreadId, Environment.CurrentManagedThreadId);
        try { return _bindLog?.Invoke(path) ?? true; }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.file-logger.try-bind-log.a221acdc", handledRoute: true);
            bindingError = error;
            return false;
        }
        finally { Volatile.Write(ref _bindingThreadId, 0); }
    }

    private static WriteFailure? AppendLineLocked(string path, string line)
    {
        try
        {
            File.AppendAllText(path, line.TrimEnd() + Environment.NewLine, new UTF8Encoding(false));
            return null;
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.file-logger.append-line-locked.7b4db46c", handledRoute: true);
            return new WriteFailure("file-logger.append", error);
        }
    }

    private bool RotateIfDateChangedLocked()
    {
        var today = _todayProvider();
        if (_session is not null && string.Equals(today, _currentDate, StringComparison.Ordinal))
        {
            return false;
        }

        var (label, path) = ClaimSessionFile(today);
        _session = new SessionFile(label, path);
        _currentDate = today;
        return true;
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
    ///   ③ <b>只在建立新会话文件时清理</b>。单个文件被占用时保留该文件，继续处理其余文件。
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

            int protectedCount;
            lock (_lock) protectedCount = sessions.RemoveAll(file => IsInUseLocked(file.Name));
            var stale = sessions
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(Math.Max(0, MaxSessionLogs - protectedCount))
                .ToList();

            foreach (var file in stale)
            {
                try
                {
                    lock (_lock)
                    {
                        if (!IsInUseLocked(file.Name)) file.Delete();
                    }
                }
                catch (Exception error) { FailureLog.Write("file-logger.prune-file", error); }
            }
        }
        catch (Exception error) { FailureLog.Write("file-logger.prune-directory", error); }
    }

    private bool IsInUseLocked(string name) => string.Equals(name, _session?.Name, StringComparison.OrdinalIgnoreCase) ||
        _waitingForBind.ContainsKey(name);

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
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.file-logger.claim-session-file.cf342b2b", handledRoute: true);
                // 已被其他实例或同日早先会话原子占用，顺延下一个序号
            }
        }

        throw new IOException("Unable to reserve a unique session log file.");
    }
}
