using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace Yomori.Services;

/// <summary>Records handled failures even before the UI and its business logger are ready.</summary>
internal static class FailureLog
{
    internal enum Level { Error, Warning, Info }

    /// <summary>
    /// 遥测计数器钩子：由主程序在启动时注册。测试工程只链接本文件，
    /// 不包含遥测服务，因此不能直接引用 <c>TelemetryService</c>。
    /// </summary>
    internal static Action<string, Level, int?>? FailureObserver { get; set; }
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private const int MaxStackChars = 8192;
    private const int MaxPendingFailures = 128;
    private const int MaxPendingBusinessLines = 128;
    private const int MaxPendingBusinessChars = 8192;
    private static readonly object Gate = new();
    private static readonly BurstWindow Bursts = new(128, TimeSpan.FromSeconds(10));
    private const int HandledRouteTraceCapacity = 512;
    private static readonly HandledRouteBuffer? HandledRoutes =
        Environment.GetEnvironmentVariable("YOMORI_TRACE_HANDLED_ROUTES") == "1" ? new(HandledRouteTraceCapacity) : null;
    internal static bool HandledRouteTraceEnabled => HandledRoutes is not null;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Queue<PendingFailure> Pending = new();
    private static readonly Queue<PendingBusinessLine> PendingBusiness = new();
    private static string? _primaryDirectory;
    private static string? _businessDirectory;
    private static string? _emergencyDirectoryOverride;
    private static Guid _runId;
    private static DateOnly _lastPrunedDay;
    private static int _droppedPending;
    private static int _droppedBusiness;
    private static int _truncatedBusiness;
    private static int _hasPending;
    private static long _lastPendingRetry;
    [ThreadStatic] private static bool _writingLastResort;
    [ThreadStatic] private static bool _notifyingObserver;

    private readonly record struct PendingFailure(string Name, string Record);
    private readonly record struct PendingBusinessLine(string Name, string Line);
    internal sealed record PendingSnapshot(string[] Headers, int Dropped, int BusinessPending = 0, int BusinessDropped = 0,
        int BusinessTruncated = 0);

    internal static string? EmergencyDirectory
    {
        get
        {
            if (_emergencyDirectoryOverride is { } directory) return directory;
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrEmpty(local) ? null : Path.Combine(local, "Yomori", "diagnostics");
        }
    }

    internal static void Configure(string? logDirectory, string? emergencyDirectory = null)
    {
        lock (Gate)
        {
            _primaryDirectory = logDirectory is null ? null : Path.Combine(logDirectory, "failures");
            _businessDirectory = logDirectory;
            _emergencyDirectoryOverride = emergencyDirectory;
            _lastPrunedDay = default;
            _lastPendingRetry = 0;
        }
    }

    internal static void SetRun(Guid runId)
    {
        lock (Gate) _runId = runId;
    }

    internal static void Write(string operation, Exception? error = null, string? correlation = null, int? code = null,
        Level level = Level.Error, int? observations = null, long? elapsedMs = null, bool localOnly = false,
        bool coalesce = false, bool handledRoute = false) =>
        WriteAt(DateTimeOffset.Now, operation, error, correlation, code, level, observations, elapsedMs, localOnly,
            coalesce, handledRoute);

    internal static void WriteAt(DateTimeOffset now, string operation, Exception? error = null, string? correlation = null,
        int? code = null, Level level = Level.Error, int? observations = null, long? elapsedMs = null,
        bool localOnly = false, bool coalesce = false, bool handledRoute = false)
    {
        // Operation names are source-defined. Correlation IDs accept only hexadecimal identifiers.
        // Exception messages can contain passwords, command lines, HTTP bodies or other user data.
        if (!IsOperation(operation)) return;
        try
        {
            if (handledRoute)
            {
                // On a catch thread, only reserve the source-defined stage. No exception object or I/O travels
                // through the queue. Reserving once per handler also bounds work under a persistent failure.
                if (operation.StartsWith("catch-route.", StringComparison.Ordinal) && HandledRoutes is { } routes &&
                    routes.Enqueue(now, operation) &&
                    !ThreadPool.UnsafeQueueUserWorkItem(static buffer => buffer.Drain(WriteHandledRoute), routes, preferLocal: false))
                    routes.ResetSchedule();
                return;
            }
            var id = SafeCorrelation(correlation);
            var effectiveCode = code ?? (error is HttpRequestException { StatusCode: { } status } ? (int)status : error?.HResult);
            if (coalesce)
            {
                var occurrences = Bursts.Observe(operation, id, effectiveCode, Stopwatch.GetTimestamp());
                if (occurrences == 0) return;
                if (observations is null && occurrences > 1) observations = occurrences;
            }
            // 本地诊断不回流到统计队列。观察器同步重入时仍写原始日志，但不再次调用观察器。
            if (!localOnly && !_notifyingObserver && FailureObserver is { } observer)
            {
                _notifyingObserver = true;
                try { observer(operation, level, code); }
                catch (Exception observerError)
                {
                    WriteAt(now, "failure-log.notify-observer", observerError, level: Level.Warning, localOnly: true);
                }
                finally { _notifyingObserver = false; }
            }
            var details = error is null ? null : DescribeSafely(error);
            var nativeCode = FindNativeCode(error);
            code = effectiveCode;
            var severity = level switch { Level.Warning => "warning", Level.Info => "info", _ => "error" };
            string? failedRecord = null;
            string? prunePrimary = null;
            string? pruneEmergency = null;
            string? pruneBusiness = null;
            lock (Gate)
            {
                var day = DateOnly.FromDateTime(now.LocalDateTime);
                var name = FormattableString.Invariant($"failures-{day:yyyy-MM-dd}-{Environment.ProcessId}.log");
                var header = Header(now, operation, id, code, severity);
                if (error is not null) header += $" hresult=0x{error.HResult:X8}";
                if (nativeCode is { } native) header += FormattableString.Invariant($" native={native}");
                if (observations is { } count) header += FormattableString.Invariant($" count={count}");
                if (elapsedMs is { } ms) header += FormattableString.Invariant($" elapsed_ms={ms}");
                var record = details is null ? header : header + Environment.NewLine + details;
                var emergency = EmergencyDirectory;
                if (_lastPrunedDay != day)
                {
                    _lastPrunedDay = day;
                    prunePrimary = Prune(_primaryDirectory, day);
                    pruneEmergency = Prune(emergency, day);
                    pruneBusiness = Prune(_businessDirectory, day);
                }

                if (TryWriteFailure(name, record, emergency, out var attemptedRecord))
                {
                    FlushPendingLocked(emergency, force: false);
                }
                else
                {
                    failedRecord = attemptedRecord;
                    if (Pending.Count >= MaxPendingFailures)
                    {
                        Pending.Dequeue();
                        if (_droppedPending < int.MaxValue) _droppedPending++;
                    }
                    Pending.Enqueue(new PendingFailure(name, failedRecord));
                    Volatile.Write(ref _hasPending, 1);
                }
            }
            // Console and Trace listeners can block when stderr is redirected. They must not
            // hold up other journal writers, or stop a support export from reading the queue.
            if (prunePrimary is not null) WriteLastResort(prunePrimary);
            if (pruneEmergency is not null) WriteLastResort(pruneEmergency);
            if (pruneBusiness is not null) WriteLastResort(pruneBusiness);
            if (failedRecord is not null) WriteLastResort(failedRecord);
        }
        catch (Exception loggingError)
        {
            WriteLastResort($"{operation} (PID {Environment.ProcessId}): {error?.GetType().Name}, logging failed 0x{loggingError.HResult:X8}");
        }
    }

    internal static void FlushPending(bool force = false, bool waitForWriter = true)
    {
        if (Volatile.Read(ref _hasPending) == 0) return;
        try
        {
            if (waitForWriter) Monitor.Enter(Gate);
            else if (!Monitor.TryEnter(Gate)) return;
            try
            {
                FlushPendingLocked(EmergencyDirectory, force);
            }
            finally { Monitor.Exit(Gate); }
        }
        catch (Exception error) { WriteLastResort($"failure-log.flush-pending: 0x{error.HResult:X8}"); }
    }

    internal static PendingSnapshot ReadPendingSnapshot()
    {
        if (Volatile.Read(ref _hasPending) == 0) return new PendingSnapshot([], 0);
        lock (Gate)
        {
            var headers = new string[Pending.Count];
            var index = 0;
            foreach (var pending in Pending)
            {
                var newline = pending.Record.IndexOf('\n');
                headers[index++] = newline < 0 ? pending.Record : pending.Record[..newline].TrimEnd('\r');
            }
            return new PendingSnapshot(headers, _droppedPending, PendingBusiness.Count, _droppedBusiness, _truncatedBusiness);
        }
    }

    private static void FlushPendingLocked(string? emergency, bool force)
    {
        if (_hasPending == 0 || (!force && _lastPendingRetry != 0 &&
            Stopwatch.GetElapsedTime(_lastPendingRetry) < TimeSpan.FromSeconds(1))) return;
        _lastPendingRetry = Stopwatch.GetTimestamp();

        ReportCount("failure-log.pending-overflow", ref _droppedPending, emergency);
        ReportCount("file-logger.pending-business-overflow", ref _droppedBusiness, emergency);
        ReportCount("file-logger.pending-business-truncated", ref _truncatedBusiness, emergency);

        // Each day has its own log file. Leave failed writes in their original order and
        // let records for other writable files finish during the same pass.
        for (var remaining = Pending.Count; remaining > 0; remaining--)
        {
            var entry = Pending.Peek();
            var written = TryWriteFailure(entry.Name, entry.Record, emergency, out _);
            Pending.Dequeue();
            if (!written) Pending.Enqueue(entry);
        }
        for (var remaining = PendingBusiness.Count; remaining > 0; remaining--)
        {
            var entry = PendingBusiness.Peek();
            var written = TryWriteBusiness(entry.Name, entry.Line, emergency, out _);
            PendingBusiness.Dequeue();
            if (!written) PendingBusiness.Enqueue(entry);
        }
        if (Pending.Count != 0 || PendingBusiness.Count != 0 || _droppedPending != 0 ||
            _droppedBusiness != 0 || _truncatedBusiness != 0) return;
        _lastPendingRetry = 0;
        Volatile.Write(ref _hasPending, 0);
    }

    private static void ReportCount(string operation, ref int count, string? emergency)
    {
        if (count == 0) return;
        var now = DateTimeOffset.Now;
        var name = FormattableString.Invariant($"failures-{now:yyyy-MM-dd}-{Environment.ProcessId}.log");
        var record = Header(now, operation, "-", null, "warning") + FormattableString.Invariant($" count={count}");
        if (TryWriteFailure(name, record, emergency, out _)) count = 0;
    }

    private static string Header(DateTimeOffset now, string operation, string id, int? code, string severity) =>
        FormattableString.Invariant($"[{now:O}] [failure-v1] {operation} {Environment.ProcessId} {Environment.CurrentManagedThreadId} {_runId:N} {id} {code?.ToString(CultureInfo.InvariantCulture) ?? "-"} {severity}");

    private static bool TryWriteFailure(string name, string record, string? emergency, out string failedRecord)
    {
        failedRecord = record;
        // Start on a fresh line even if an earlier failed append left a partial record.
        if (TryAppend(_primaryDirectory, name, Environment.NewLine + record, out var primaryError)) return true;
        if (primaryError is not null)
            failedRecord += Environment.NewLine + $"  primary-write: {primaryError.GetType().Name} (0x{primaryError.HResult:X8})";
        if (TryAppend(emergency, name, Environment.NewLine + failedRecord, out var emergencyError)) return true;
        if (emergencyError is not null)
            failedRecord += Environment.NewLine + $"  emergency-write: {emergencyError.GetType().Name} (0x{emergencyError.HResult:X8})";
        return false;
    }

    // Raw business lines keep their own format and dedicated file names, outside support export.
    internal static void WriteEmergencyBusinessLine(string line, bool reportLastResort = true)
    {
        try
        {
            Exception? failure;
            lock (Gate)
            {
                var name = FormattableString.Invariant($"business-fallback-{DateTime.Today:yyyy-MM-dd}-{Environment.ProcessId}.log");
                var emergency = EmergencyDirectory;
                if (TryWriteBusiness(name, line, emergency, out failure))
                {
                    FlushPendingLocked(emergency, force: false);
                    return;
                }

                if (PendingBusiness.Count >= MaxPendingBusinessLines)
                {
                    PendingBusiness.Dequeue();
                    if (_droppedBusiness < int.MaxValue) _droppedBusiness++;
                }
                if (line.Length > MaxPendingBusinessChars)
                {
                    var limit = char.IsHighSurrogate(line[MaxPendingBusinessChars - 1])
                        ? MaxPendingBusinessChars - 1 : MaxPendingBusinessChars;
                    line = line[..limit] + " [应急缓冲已截断此行]";
                    if (_truncatedBusiness < int.MaxValue) _truncatedBusiness++;
                }
                PendingBusiness.Enqueue(new PendingBusinessLine(name, line));
                Volatile.Write(ref _hasPending, 1);
            }
            if (reportLastResort && failure is not null) WriteLastResort($"file-logger.emergency-write: 0x{failure.HResult:X8}");
        }
        catch (Exception error)
        {
            if (reportLastResort) WriteLastResort($"file-logger.emergency-write: 0x{error.HResult:X8}");
        }
    }

    private static bool TryWriteBusiness(string name, string line, string? emergency, out Exception? error)
    {
        if (TryAppend(emergency, name, line, out var emergencyError) || TryAppend(_businessDirectory, name, line, out error))
        {
            error = null;
            return true;
        }
        error ??= emergencyError;
        return false;
    }

    internal static void FlushHandledRoutes() => HandledRoutes?.Drain(WriteHandledRoute);

    private static void WriteHandledRoute(DateTimeOffset at, string operation) =>
        WriteAt(at, operation, level: Level.Info, localOnly: true);

    internal sealed class HandledRouteBuffer(int maxRoutes)
    {
        private readonly object _gate = new();
        private readonly object _drainGate = new();
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly Queue<(DateTimeOffset At, string Operation)> _queue = new();
        private bool _scheduled;

        // True means this caller is responsible for scheduling a drain. Duplicates are never requeued.
        internal bool Enqueue(DateTimeOffset at, string operation)
        {
            lock (_gate)
            {
                if (_seen.Count < maxRoutes && _seen.Add(operation)) _queue.Enqueue((at, operation));
                if (_scheduled || _queue.Count == 0) return false;
                return _scheduled = true;
            }
        }

        internal void ResetSchedule()
        {
            lock (_gate) _scheduled = false;
        }

        internal void Drain(Action<DateTimeOffset, string> record)
        {
            lock (_drainGate)
            {
                while (TryTake(out var next)) record(next.At, next.Operation);
            }
        }

        private bool TryTake(out (DateTimeOffset At, string Operation) next)
        {
            lock (_gate)
            {
                if (_queue.TryDequeue(out next)) return true;
                _scheduled = false;
                return false;
            }
        }
    }

    private static string SafeCorrelation(string? value)
    {
        if (value is not { Length: 8 or 12 or 32 }) return "-";
        foreach (var character in value)
            if (!Uri.IsHexDigit(character)) return "-";
        return value;
    }

    // A bounded opt-in guard for hot catch sites. The first observation is immediate;
    // repeats do not walk exception stacks or touch disk until the next log window.
    internal sealed class BurstWindow(int capacity, TimeSpan minimumInterval)
    {
        private readonly object _gate = new();
        private readonly Dictionary<(string Stage, string Correlation, int? Code), (long Emitted, int Skipped)> _entries = new();

        internal int Observe(string stage, string correlation, int? code, long now)
        {
            lock (_gate)
            {
                var key = (stage, correlation, code);
                if (_entries.TryGetValue(key, out var entry))
                {
                    if (Stopwatch.GetElapsedTime(entry.Emitted, now) >= minimumInterval)
                    {
                        _entries[key] = (now, 0);
                        return entry.Skipped == int.MaxValue ? int.MaxValue : entry.Skipped + 1;
                    }
                    if (entry.Skipped < int.MaxValue) _entries[key] = (entry.Emitted, entry.Skipped + 1);
                    return 0;
                }

                if (_entries.Count >= capacity)
                {
                    (string Stage, string Correlation, int? Code) oldest = key;
                    var time = long.MaxValue;
                    foreach (var (candidate, value) in _entries)
                    {
                        if (value.Emitted >= time) continue;
                        oldest = candidate;
                        time = value.Emitted;
                    }
                    _entries.Remove(oldest);
                }
                _entries.Add(key, (now, 0));
                return 1;
            }
        }
    }

    internal static bool IsOperation(string value)
    {
        if (value.Length is < 3 or > 80) return false;
        foreach (var c in value)
            if (c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')) return false;
        return true;
    }

    private static string DescribeSafely(Exception exception)
    {
        var text = new StringBuilder();
        try { AppendException(text, exception, depth: 0); }
        catch (Exception error) { text.AppendLine($"  stack-unavailable: {error.GetType().Name} (0x{error.HResult:X8})"); }
        if (text.Length > MaxStackChars) text.Length = MaxStackChars;
        return text.ToString();
    }

    internal static int? FindNativeCode(Exception? error, int depth = 0)
    {
        if (error is null || depth >= 8) return null;
        if (error is Win32Exception native) return native.NativeErrorCode;
        if (error is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
                if (FindNativeCode(inner, depth + 1) is { } code) return code;
            return null;
        }
        return FindNativeCode(error.InnerException, depth + 1);
    }

    private static void AppendException(StringBuilder text, Exception exception, int depth)
    {
        if (depth >= 8 || text.Length >= MaxStackChars) return;
        text.Append("  ").Append(exception.GetType().FullName).Append($" (0x{exception.HResult:X8})");
        if (exception is Win32Exception win32) text.Append($" win32={win32.NativeErrorCode}");
        if (exception is HttpRequestException http)
            text.Append($" http={http.HttpRequestError} status={(int?)http.StatusCode}");
        if (exception is System.Text.Json.JsonException json)
            text.Append($" json-line={json.LineNumber} json-byte={json.BytePositionInLine}");
        if (exception is System.Xml.XmlException xml)
            text.Append($" xml-line={xml.LineNumber} xml-column={xml.LinePosition}");
        text.AppendLine();
        // Format frames without source paths, argument values or arbitrary text from Exception.StackTrace overrides.
        var stack = new StackTrace(exception, fNeedFileInfo: false);
        for (var i = 0; i < stack.FrameCount && text.Length < MaxStackChars; i++)
        {
            var method = stack.GetFrame(i)?.GetMethod();
            if (method is not null) text.Append("    at ").Append(method.DeclaringType?.FullName).Append('.').AppendLine(method.Name);
        }
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (text.Length >= MaxStackChars) break;
                AppendException(text, inner, depth + 1);
            }
        }
        else if (exception.InnerException is { } inner)
        {
            AppendException(text, inner, depth + 1);
        }
    }

    private static bool TryAppend(string? directory, string name, string record, out Exception? error)
    {
        error = null;
        if (directory is null) return false;
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, name);
            var info = new FileInfo(path);
            if (info.Exists && info.Length >= MaxFileBytes) File.Move(path, path + ".1", overwrite: true);
            File.AppendAllText(path, record + Environment.NewLine, Utf8);
            return true;
        }
        catch (Exception ex) { error = ex; return false; }
    }

    private static string? Prune(string? directory, DateOnly day)
    {
        if (directory is null || !Directory.Exists(directory)) return null;
        var failed = 0;
        Exception? firstError = null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.log*"))
            {
                var name = Path.GetFileName(file);
                var start = name.StartsWith("failures-", StringComparison.Ordinal) ? 9
                    : name.StartsWith("business-fallback-", StringComparison.Ordinal) ? 18 : 0;
                if (start == 0 || name.Length <= start + 11 || name[start + 10] != '-' ||
                    !DateOnly.TryParseExact(name.AsSpan(start, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDay) ||
                    fileDay >= day.AddDays(-7)) continue;
                var suffix = name.AsSpan(start + 11);
                var dot = suffix.IndexOf('.');
                if (dot < 1 || !int.TryParse(suffix[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                    !(suffix[dot..].SequenceEqual(".log") || suffix[dot..].SequenceEqual(".log.1"))) continue;
                try { File.Delete(file); }
                catch (Exception error)
                {
                    firstError ??= error;
                    failed++;
                }
            }
        }
        catch (Exception error) { return $"failure-log.prune-directory: 0x{error.HResult:X8} files-failed={failed}"; }
        return firstError is null ? null : $"failure-log.prune-file: 0x{firstError.HResult:X8} files-failed={failed}";
    }

    private static void WriteLastResort(string text)
    {
        if (_writingLastResort) return;
        _writingLastResort = true;
        try
        {
            try { Console.Error.WriteLine(text); }
            catch (Exception) { }
            try { Trace.WriteLine(text); }
            catch (Exception) { }
        }
        finally { _writingLastResort = false; }
    }

    /// <summary>Tracks repeated observations of the same failure by a single polling source.</summary>
    internal sealed class RepeatedStatus(string operation, string? correlation = null)
    {
        private readonly object _gate = new();
        private int _code;
        private int _count;
        private long _began;
        private string? _correlation;

        internal void Observe(int code, string? observationCorrelation = null, Exception? error = null)
        {
            if (code == 0 && Volatile.Read(ref _count) == 0) return;
            lock (_gate)
            {
                if (code == 0 || (_count != 0 && _code != code)) FinishLocked(code == 0);
                if (code == 0) return;
                if (_count == 0)
                {
                    _code = code;
                    _correlation = observationCorrelation ?? correlation;
                    _began = Stopwatch.GetTimestamp();
                    Volatile.Write(ref _count, 1);
                    Write(operation, error, _correlation, code, Level.Warning);
                }
                else if (_count < int.MaxValue) _count++;
            }
        }

        internal void End()
        {
            lock (_gate) FinishLocked(false);
        }

        private void FinishLocked(bool recovered)
        {
            if (_count == 0) return;
            Write(operation + (recovered ? "-recovered" : "-ended"), correlation: _correlation, code: _code,
                level: recovered ? Level.Info : Level.Warning, observations: _count,
                elapsedMs: (long)Stopwatch.GetElapsedTime(_began).TotalMilliseconds);
            Volatile.Write(ref _count, 0);
        }
    }

    internal sealed class RepeatedFailure(string operation, int? code = null, string? correlation = null)
    {
        private string? _id;
        private Exception? _lastError;
        private int? _nativeCode;
        private int _count;
        private long _startedAt;
        private long _lastReport;

        // The owner serializes this with its poll/teardown path.
        internal void Report(Exception error) => Report(error, null);

        internal void Report(Exception error, string? firstObservationId)
        {
            var nativeCode = FindNativeCode(error);
            if (_lastError is not { } previous || previous.GetType() != error.GetType() ||
                previous.HResult != error.HResult || _nativeCode != nativeCode)
            {
                End(recovered: false);
                _id = correlation ?? firstObservationId ?? Guid.NewGuid().ToString("N");
                _lastError = error;
                _nativeCode = nativeCode;
                _count = 1;
                _startedAt = _lastReport = Stopwatch.GetTimestamp();
                Write(operation, error, _id, code, level: Level.Warning);
                return;
            }
            _lastError = error;
            if (_count < int.MaxValue) _count++;
            if (Stopwatch.GetElapsedTime(_lastReport) >= TimeSpan.FromMinutes(1))
            {
                Write(operation + "-repeated", error, _id, code, level: Level.Warning,
                    observations: _count, elapsedMs: (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds);
                _lastReport = Stopwatch.GetTimestamp();
            }
        }

        internal void End(bool recovered)
        {
            if (_lastError is null) return;
            Write(operation + (recovered ? "-recovered" : "-ended"), _lastError, _id, code,
                level: recovered ? Level.Info : Level.Warning, observations: _count,
                elapsedMs: (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds);
            _lastError = null;
            _id = null;
            _count = 0;
        }
    }
}
