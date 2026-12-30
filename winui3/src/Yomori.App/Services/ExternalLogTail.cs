// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 构造时建立文件 baseline；每个文件保留独立字节位置与未完成行。
/// 所有读取与释放串行化，日志文件可以在脚本启动后才出现。
/// </summary>
public sealed class ExternalLogTail : IDisposable
{
    private sealed class Cursor(string path)
    {
        public string FileName { get; } = Path.GetFileName(path);
        public long Offset;
        public long Creation;
        public long ErrorBaseline;
        public long PendingStart;
        // Pending 前缀里已经排除换行的字节数；未完整的码元及末尾 CR 不能跨过。
        public int ScanStart;
        public long ProgressStart;
        public long DiscardedBytes;
        public byte[] Anchor = Array.Empty<byte>();
        public readonly List<byte> Pending = new();
        public readonly List<byte> DiscardProbe = new();

        /// <summary>
        /// 用 <c>\r</c> 刷新同一行的进度条内容（<c>10%\r20%\r…</c>）。
        ///
        /// <para>为什么不直接当普通行发出去：pip / uv / 解压器每几百毫秒刷一次，
        /// 一次下载就是上千行；面板只有 200 行、归档又会全留（Unknown 级别不丢）。
        /// 这里只保留**最后一段**，遇到换行或收尾时才输出一次，语义与终端里看到的一致。</para>
        /// </summary>
        public readonly List<byte> Progress = new();

        public Encoding? BomEncoding;
        public bool HeaderChecked;
        public bool DiscardingOversizeLine;
    }

    private readonly object _sync = new();
    private readonly string _rootPath;
    private readonly List<string> _patterns;
    private readonly bool _recursive;
    private readonly string _encodingMode;
    private readonly Dictionary<string, Cursor> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly long _errorWatchStart;
    internal string RawErrorCaptureId { get; private set; } = string.Empty;
    internal string? ModelTaskName { get; init; }
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private const int MaxReadBytesPerPoll = 256 * 1024;
    private const int MaxOutputLinesPerPoll = 200;
    private const int MaxPendingBytes = 64 * 1024;

    /// <summary>递归时最多进几层子目录（LALC 的 logs/&lt;run_id&gt;/ 只有一层）。</summary>
    private const int MaxRecursiveDepth = 3;

    /// <summary>递归时最多收多少个匹配文件；超了只留前 N 个并在诊断里说明。</summary>
    private const int MaxRecursiveFiles = 500;

    /// <summary>内容探针最多看多少行；到量仍未命中就放弃（显式线索缺失时才会走到这里）。</summary>
    private const int AdapterProbeLimit = ExternalLogPipeline.AdapterProbeLimit;

    /// <summary>
    /// 行投影链路（P7 抽成 <see cref="ExternalLogPipeline"/>）。
    ///
    /// <para>抽出去的理由：主控侧要对 Rust 代理发来的原始行再投一次，
    /// 两份实现迟早分叉（协议缺口 #5）。这里只保留"读文件 → 解出整行"的部分。</para>
    /// </summary>
    private readonly ExternalLogPipeline _pipeline;
    private readonly TaskLogQueue<bool> _panelQueue = new();

    private readonly string _view;
    private readonly TaskLogModel.Usage? _modelUsage;

    private int _labelsLoading;
    private string? _currentFile;
    private string _lastError = string.Empty;
    private readonly string _diagnosticId = Guid.NewGuid().ToString("N")[..12];
    private readonly FailureLog.RepeatedFailure _readFailure;
    private readonly FailureLog.RepeatedFailure _enumerationFailure;
    private readonly FailureLog.RepeatedFailure _unreadProbeFailure;
    private string _note = string.Empty;
    private bool _disposed;
    private readonly LocalRawWorker? _rawCapture;
    private bool _baselineEnumerationIncomplete;

    static ExternalLogTail() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <param name="recursive">
    /// 目录模式是否递归子目录。默认 false —— 只在预设明确要求时打开（LALC 每次运行一个
    /// <c>logs\&lt;run_id&gt;\</c>、ok-Onmyoji 多开按实例分目录）。打开时受深度与文件数两道闸限制。
    /// </param>
    /// <param name="view">
    /// 显示视图（<c>panel</c> / <c>node</c> / <c>raw</c>）。原文视图直接跳过投影 ——
    /// 用户要看原文时再套一层"重写"就自相矛盾了。
    /// </param>
    /// <param name="adapterHint">
    /// 深度适配的识别线索（预设 id / 入口名 / 日志路径与模式）。命中就整份文件走适配器；
    /// 为 <c>null</c> 或都没命中时按原样走粗略链路，行为与改造前完全一致。
    /// </param>
    public ExternalLogTail(string path, string? pattern, string? encodingName, bool followTail,
        string? baseDirectory = null, bool recursive = false, string? view = null,
        ExternalLogAdapterHint? adapterHint = null, bool trackCaptureBaseline = false, bool analyzePanel = false,
        IReadOnlyList<LogDisplayRule>? displayRules = null, bool captureModelErrors = false,
        string? rawArchiveRoot = null, string? rawArchiveTag = null, string? rawCommand = null)
    {
        _readFailure = new("external-log-tail.read", correlation: _diagnosticId);
        _enumerationFailure = new("external-log-tail.enumerate", correlation: _diagnosticId);
        _unreadProbeFailure = new("external-log-tail.probe-unread", correlation: _diagnosticId);
        _errorWatchStart = trackCaptureBaseline ? DateTime.UtcNow.Ticks : 0;
        var expanded = Environment.ExpandEnvironmentVariables((path ?? string.Empty).Trim());
        _rootPath = expanded.Length == 0 ? string.Empty : Path.GetFullPath(expanded,
            Path.GetFullPath(baseDirectory ?? Environment.CurrentDirectory));
        _patterns = ParsePatterns(pattern);
        _recursive = recursive;
        _view = ExternalLogViews.Normalize(view);
        _encodingMode = ExternalLogEncodings.Normalize(encodingName);
        // 显式线索命中就直接绑定，不再做内容探针（探针只是线索缺失时的兜底）。
        // 族判定在"打开文件之前"做一次：MaaFW 归档的头几十行往往是外壳启动日志
        // （`[INFO][mxu_lib::commands::…]`），只在逐行流里判会把这些行当"不认识"原样放出来。
        _pipeline = new ExternalLogPipeline(
            _view, ProbeMaafw(), ExternalLogAdapterRegistry.Select(adapterHint), analyzePanel, adapterHint, displayRules,
            captureModelErrors: captureModelErrors, correlation: _diagnosticId);
        BeginLoadLabels(baseDirectory);
        try
        {
            foreach (var file in Candidates())
            {
                using var stream = Open(file);
                var cursor = new Cursor(file) { Creation = File.GetCreationTimeUtc(file).Ticks };
                cursor.Offset = followTail ? stream.Length : 0;
                cursor.Anchor = ReadAnchor(stream, cursor.Offset);
                DetectExistingBom(stream, cursor);
                SetErrorBaseline(cursor, stream);
                _files[file] = cursor;
            }
        }
        catch (Exception ex) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.external-log-tail.external-log-tail.b3ccb3fe", handledRoute: true);
            SetError(ex);
        }
        if (analyzePanel) _modelUsage = TaskLogModel.Acquire();
        if (rawArchiveRoot is not null && rawArchiveTag is not null && rawCommand is not null)
        {
            try
            {
                var baseline = _files.ToDictionary(pair => pair.Key,
                    pair => new LocalRawBaseline(pair.Value.Creation, pair.Value.Offset, pair.Value.Anchor.ToArray()),
                    StringComparer.OrdinalIgnoreCase);
                _rawCapture = new(_rootPath, _patterns.ToArray(), _recursive, baseline,
                    !_baselineEnumerationIncomplete && _lastError.Length == 0 && _note.Length == 0,
                    rawArchiveRoot, rawArchiveTag, rawCommand);
            }
            catch (Exception) { FailureLog.Write("raw-log-archive.local-start", correlation: _diagnosticId, localOnly: true); }
        }
    }

    /// <summary>
    /// 读文件开头 512 KB 判断是不是 MaaFramework 内核日志。
    ///
    /// <para>按 **ASCII 字节**找标记（`!!!OnEventNotify!!!` / `[msg=Tasker.` / `MaaNS::`），
    /// 因此不受编码影响 —— GBK 日志里这些标记同样是单字节。找不到任何标记但文件有内容时，
    /// 判定为"不是内核日志"（原样放行）；文件还不存在时返回 <c>null</c>，交给逐行判定兜底。</para>
    /// </summary>
    private bool? ProbeMaafw()
    {
        try
        {
            foreach (var file in Candidates())
            {
                using var stream = Open(file);
                var detected = ExternalLogGrammar.ProbeMaafw(stream);
                if (detected is not null) { return detected; }
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.external-log-tail.probe-maafw.d6a18ad2", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("external-log-tail.probe-format", error, _diagnosticId, level: FailureLog.Level.Warning);
        }

        return null;
    }

    public string? CurrentFile { get { lock (_sync) { return _currentFile; } } }
    /// <summary>最近一次诊断；成功读取后清空。由 worker 在变化/恢复时报告。</summary>
    /// <summary>最近一次诊断。读取成功后清空；构造期的提示（<see cref="_note"/>）常驻。</summary>
    public string LastError { get { lock (_sync) { return _lastError.Length > 0 ? _lastError : _note; } } }

    /// <summary>是否仍有已缓存或尚未读取的日志字节；用于有界的收尾 drain 循环。</summary>
    public bool HasUnreadData
    {
        get
        {
            lock (_sync)
            {
                if (_disposed) { return false; }
                if (_files.Values.Any(cursor => cursor.Pending.Count > 0 || cursor.DiscardProbe.Count > 0 ||
                                                 cursor.DiscardingOversizeLine))
                {
                    return true;
                }

                try
                {
                    var unread = ProbeUnreadData();
                    _unreadProbeFailure.End(recovered: true);
                    return unread;
                }
                catch (Exception error)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.external-log-tail.has-unread-data.6b0aceac", handledRoute: true);
                    // Rotation can remove a file between listing and opening it.
                    if (error is not FileNotFoundException) _unreadProbeFailure.Report(error);
                    // 无法可靠检查时保守地要求调用方再做一次有界 drain。
                    return true;
                }
            }
        }
    }

    private bool ProbeUnreadData()
    {
        foreach (var file in Candidates())
        {
            if (!_files.TryGetValue(file, out var cursor)) return true;
            using var stream = Open(file);
            if (stream.Length != cursor.Offset || !AnchorMatches(stream, cursor)) return true;
        }
        return false;
    }

    public IReadOnlyList<ExternalLogLine> Poll(IReadOnlyList<string>? keywords) => Read(keywords, false);

    /// <summary>停止时读取最后新增字节并发送最后一条未换行文本；应在 Dispose 前调用。</summary>
    public IReadOnlyList<ExternalLogLine> Drain(IReadOnlyList<string>? keywords) => Read(keywords, true);

    /// <summary>
    /// 已适配脚本的关键字预处理（实现见 <see cref="ExternalLogPipeline.EffectiveKeywords"/>）。
    /// </summary>
    private IReadOnlyList<string>? EffectiveKeywords(IReadOnlyList<string>? keywords) =>
        _pipeline.EffectiveKeywords(keywords);

    private IReadOnlyList<ExternalLogLine> Read(IReadOnlyList<string>? keywords, bool final)
    {
        lock (_sync)
        {
            RawErrorCaptureId = string.Empty;
            var result = new List<ExternalLogLine>();
            var queued = 0;
            if (_disposed) { return result; }
            var effective = EffectiveKeywords(keywords);
            try
            {
                var candidates = Candidates().OrderByDescending(File.GetLastWriteTimeUtc).ToList();
                if (candidates.Count == 0)
                {
                    // 不再有匹配文件时，所有现存 cursor 都属于已轮转或已删除的文件。
                    // 清理其 Pending，防止 final drain 因 HasUnreadData 重复空转。
                    _files.Clear();

                    _lastError = $"等待日志文件：{_rootPath}（匹配 {string.Join(";", _patterns)}）";
                }
                else
                {
                    _currentFile = candidates[0];
                    var candidateSet = new HashSet<string>(candidates, StringComparer.OrdinalIgnoreCase);
                    var retired = _files.Keys.Where(file => !candidateSet.Contains(file)).ToArray();
                    foreach (var file in _files.Keys.Where(file => !File.Exists(file)).ToArray())
                    {
                        _files.Remove(file);
                    }

                    var bytesRemaining = MaxReadBytesPerPoll;
                    foreach (var file in _files.Keys.Concat(new[] { _currentFile })
                                 .Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
                    {
                        if (bytesRemaining <= 0 || result.Count >= MaxOutputLinesPerPoll) { break; }
                        if (File.Exists(file))
                        {
                            ReadFile(file, result, effective, final, ref bytesRemaining);
                            for (; queued < result.Count; queued++)
                            {
                                var line = result[queued];
                                _panelQueue.Add(false, line, _pipeline.ClassifyPanel(line, ModelTaskName, _modelUsage?.ActiveSession, file), _diagnosticId);
                            }
                        }

                        // 重命名后不再匹配的旧文件最多再收一拍；删除文件则直接淘汰。
                        if (retired.Contains(file, StringComparer.OrdinalIgnoreCase) || !File.Exists(file))
                        {
                            _files.Remove(file);
                        }
                    }
                    _lastError = string.Empty;
                    _readFailure.End(recovered: true);
                }
            }
            catch (Exception ex) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.external-log-tail.read.2740ad0a", handledRoute: true);
                SetError(ex);
            }
            if (final)
            {
                RawErrorCaptureId = string.Empty;
            }
            // If a file read failed after yielding lines, return those lines in order.
            for (; queued < result.Count; queued++) _panelQueue.Add(false, result[queued], Task.FromResult(result[queued]));
            result.Clear();
            _panelQueue.Drain((_, line) => result.Add(line), final);
            return result;
        }
    }

    private IEnumerable<string> Candidates()
    {
        if (_rootPath.Length == 0) { throw new IOException("日志路径为空"); }
        if (RawLogArchive.IsManagedJournalPath(_rootPath)) return Array.Empty<string>();
        // GetAttributes 保留权限错误；File.Exists/Directory.Exists 会把它们掩盖为不存在。
        FileAttributes attributes;
        try { attributes = File.GetAttributes(_rootPath); }
        catch (FileNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.external-log-tail.candidates.ec337ae2", handledRoute: true);
            return Array.Empty<string>();
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.external-log-tail.candidates.68cc0c81", handledRoute: true);
            throw new DirectoryNotFoundException($"日志目录不存在：{_rootPath}");
        }
        if ((attributes & FileAttributes.Directory) == 0)
        {
            // 直接指定了文件：模式与递归都不参与（用户已经说清楚要哪一份）
            return new[] { _rootPath };
        }

        return EnumerateMatches();
    }

    /// <summary>
    /// 多模式 + 可选递归地列出匹配文件。
    ///
    /// <para>模式用 <c>;</c> 分隔（如 <c>maafw.log;maa.log</c> 覆盖两代内核的文件名）。
    /// 递归时加两道闸：深度 ≤ <see cref="MaxRecursiveDepth"/>、总数 ≤ <see cref="MaxRecursiveFiles"/>。
    /// 顺序上先按深度筛再计数，避免在 <c>logs\</c> 这种每天一个子目录的地方把枚举跑穿。</para>
    /// </summary>
    private List<string> EnumerateMatches()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        var option = _recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var overflow = false;
        Exception? firstError = null;

        foreach (var pattern in _patterns)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_rootPath, pattern, option))
                {
                    if (RawLogArchive.IsManagedJournalPath(file)) continue;
                    if (_recursive && DepthOf(file) > MaxRecursiveDepth) continue;
                    if (!seen.Add(file)) continue;
                    if (result.Count >= MaxRecursiveFiles) { overflow = true; break; }
                    result.Add(file);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.external-log-tail.enumerate-matches.6cbc22ad", handledRoute: true);
                firstError ??= error;
            }

            if (overflow) { break; }
        }

        if (firstError is not null || overflow) _baselineEnumerationIncomplete = true;
        if (firstError is not null) _enumerationFailure.Report(firstError);
        else if (!overflow) _enumerationFailure.End(recovered: true);

        if (overflow && _note.Length == 0)
        {
            _note = $"日志目录里的匹配文件超过 {MaxRecursiveFiles} 个，只跟了前 {MaxRecursiveFiles} 个：" +
                    $"{_rootPath}（建议缩小目录或模式）";
            FailureLog.Write("external-log-tail.enumeration-limit", correlation: _diagnosticId,
                code: MaxRecursiveFiles, level: FailureLog.Level.Warning);
        }

        return result;
    }

    /// <summary>文件相对日志根目录的层数（根下为 0，<c>run_id\run.log</c> 为 1）。</summary>
    private int DepthOf(string file)
    {
        var relative = Path.GetRelativePath(_rootPath, Path.GetDirectoryName(file) ?? _rootPath);
        return relative == "." ? 0 : relative.Count(ch => ch == Path.DirectorySeparatorChar) + 1;
    }

    /// <summary>把 <c>a.log;b.log</c> 拆成模式列表；空项丢弃，全空时回落默认 <c>*.log</c>。</summary>
    internal static List<string> ParsePatterns(string? pattern)
    {
        var result = new List<string>();
        foreach (var part in (pattern ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = part.Trim();
            if (text.Length > 0) { result.Add(text); }
        }

        if (result.Count == 0)
        {
            result.Add(ExternalLogDefaults.Pattern);
        }

        return result;
    }

    private void ReadFile(string path, List<ExternalLogLine> result, IReadOnlyList<string>? keywords, bool final,
        ref int bytesRemaining)
    {
        using var stream = Open(path);
        var creation = File.GetCreationTimeUtc(path).Ticks;
        if (!_files.TryGetValue(path, out var cursor))
        {
            cursor = new Cursor(path) { Creation = creation };
            if (_errorWatchStart != 0 && creation <= _errorWatchStart)
            {
                SetErrorBaseline(cursor, stream);
            }
            _files[path] = cursor;
        }
        else if (creation != cursor.Creation || stream.Length < cursor.Offset ||
                 !AnchorMatches(stream, cursor))
        {
            // baseline 之后的截断/重建也必须从零开始，不能 Math.Min(baseline, length)。
            cursor = new Cursor(path) { Creation = creation };
            _files[path] = cursor;
        }

        stream.Position = cursor.Offset;
        var end = stream.Length; // 本拍快照，持续写入不应阻塞取消。
        // 上一拍可能在输出上限处停止，但完整行已经在 Pending 中。
        // 必须先消费这些字节，否则文件 EOF 时不会进入下面的读取循环。
        ExtractLines(cursor, result, keywords, false);
        var before = cursor.Offset;
        Span<byte> buffer = before < end ? stackalloc byte[4096] : Span<byte>.Empty;
        while (stream.Position < end && bytesRemaining > 0 && result.Count < MaxOutputLinesPerPoll)
        {
            var count = (int)Math.Min(Math.Min(buffer.Length, bytesRemaining), end - stream.Position);
            var read = stream.Read(buffer[..count]);
            if (read == 0) { break; }
            var consumed = AppendBytes(cursor, buffer[..read], result, keywords);
            // 只有已保存到 cursor 或已转换为输出的字节才提交 offset。若行数上限
            // 截断了本次 buffer，下一拍会从这个 offset 重新读取未提交的尾部。
            cursor.Offset += consumed;
            bytesRemaining -= consumed;
            if (consumed < read) { break; }
        }
        if (cursor.Offset != before) cursor.Anchor = ReadAnchor(stream, cursor.Offset);
        if (final && cursor.Offset >= end && result.Count < MaxOutputLinesPerPoll)
        {
            FlushFinal(cursor, result, keywords);
        }
    }

    private void SetErrorBaseline(Cursor cursor, FileStream stream)
    {
        cursor.PendingStart = cursor.Offset;
        if (_errorWatchStart == 0) { return; }
        cursor.ErrorBaseline = stream.Length;
        if (cursor.Offset == 0) { return; }
        var width = GetEncodingWidth(cursor);
        var anchor = cursor.Anchor;
        // 跟尾位置若在旧半行中间，随后读到的第一段仍属于历史。
        if (cursor.Offset != FindBom(anchor, out _) && (anchor.Length < width ||
            !IsLineFeed(anchor, anchor.Length - width, width, IsBigEndian(cursor))))
        {
            cursor.ErrorBaseline++;
        }
    }

    private int AppendBytes(Cursor cursor, ReadOnlySpan<byte> buffer, List<ExternalLogLine> result,
        IReadOnlyList<string>? keywords)
    {
        if (!cursor.DiscardingOversizeLine && cursor.Pending.Count >= MaxPendingBytes &&
            result.Count < MaxOutputLinesPerPoll)
        {
            ExtractLines(cursor, result, keywords, false);
            if (cursor.Pending.Count >= MaxPendingBytes && result.Count < MaxOutputLinesPerPoll)
            {
                cursor.DiscardingOversizeLine = true;
                cursor.DiscardProbe.Clear();
            }
        }

        var i = 0;
        while (i < buffer.Length && result.Count < MaxOutputLinesPerPoll)
        {
            if (cursor.DiscardingOversizeLine)
            {
                ConsumeDiscardedByte(cursor, buffer[i++], result, keywords);
                continue;
            }

            var take = Math.Min(buffer.Length - i, MaxPendingBytes - cursor.Pending.Count);
            AppendSpan(cursor.Pending, buffer.Slice(i, take));
            i += take;
            if (cursor.Pending.Count < MaxPendingBytes || result.Count >= MaxOutputLinesPerPoll) { continue; }

            ExtractLines(cursor, result, keywords, false);
            if (result.Count < MaxOutputLinesPerPoll && cursor.Pending.Count >= MaxPendingBytes)
            {
                // 没有换行的行只保留固定大小前缀；后续字节只扫描行结束符。
                cursor.DiscardingOversizeLine = true;
                cursor.DiscardProbe.Clear();
            }
        }

        if (!cursor.DiscardingOversizeLine && result.Count < MaxOutputLinesPerPoll)
        {
            ExtractLines(cursor, result, keywords, false);
        }

        return i;
    }

    // 只在 _sync 锁下同步复制；任何调用层都不持有跨修改、跨回调的 Span。
    private static void AppendSpan(List<byte> target, ReadOnlySpan<byte> source)
    {
        var previous = target.Count;
        CollectionsMarshal.SetCount(target, previous + source.Length);
        source.CopyTo(CollectionsMarshal.AsSpan(target)[previous..]);
    }

    private void ExtractLines(Cursor cursor, List<ExternalLogLine> result,
        IReadOnlyList<string>? keywords, bool final)
    {
        if (!cursor.HeaderChecked)
        {
            // 跨 Poll 的 BOM 和多字节字符暂存原始字节，完整行到达后才解码。
            // \r 也算行界：只有进度条的程序可能整段都没有 \n。
            if (!final && cursor.Pending.Count < 4 && !HasLineBreak(cursor.Pending)) { return; }
            var bomLength = FindBom(CollectionsMarshal.AsSpan(cursor.Pending), out var encoding);
            cursor.BomEncoding = encoding;
            cursor.HeaderChecked = true;
            if (bomLength > 0)
            {
                cursor.Pending.RemoveRange(0, bomLength);
                cursor.PendingStart += bomLength;
            }
        }
        var width = GetEncodingWidth(cursor);
        var bigEndian = IsBigEndian(cursor);
        var start = 0;
        var i = cursor.ScanStart;
        while (i + width <= cursor.Pending.Count)
        {
            if (width == 1)
            {
                var distance = CollectionsMarshal.AsSpan(cursor.Pending)[i..].IndexOfAny((byte)10, (byte)13);
                if (distance < 0) { i = cursor.Pending.Count; break; }
                i += distance;
            }
            if (IsLineFeed(cursor.Pending, i, width, bigEndian))
            {
                EmitSegment(cursor, start, i - start, result, keywords);
                start = i + width;
                i = start;
                if (result.Count >= MaxOutputLinesPerPoll) { break; }
                continue;
            }

            if (IsCarriageReturn(cursor.Pending, i, width, bigEndian))
            {
                var next = i + width;
                if (next + width <= cursor.Pending.Count && IsLineFeed(cursor.Pending, next, width, bigEndian))
                {
                    // \r\n：先把进度段补出来，再当一次普通换行（Windows 文本 / 带 \r 的日志）
                    EmitSegment(cursor, start, i - start, result, keywords);
                    start = next + width;
                    i = start;
                    if (result.Count >= MaxOutputLinesPerPoll) { break; }
                    continue;
                }

                if (next + width > cursor.Pending.Count && !final)
                {
                    // 末字节可能是 \r\n 的前半：等下一拍再判，别把 \r\n 切成两行
                    break;
                }

                // 孤立的 \r：进度刷新，整段覆盖进 Progress，不直接产出
                cursor.Progress.Clear();
                cursor.ProgressStart = cursor.PendingStart + start;
                if (i > start) AppendSpan(cursor.Progress, CollectionsMarshal.AsSpan(cursor.Pending)[start..i]);
                start = next;
                i = start;
                continue;
            }

            i += width;
        }

        cursor.ScanStart = i - start;
        if (start > 0)
        {
            cursor.Pending.RemoveRange(0, start);
            cursor.PendingStart += start;
        }

        // 达到批次行数上限时保留完整尾行给下一轮 Drain，不能把它们合并成一行。
        if (final && result.Count < MaxOutputLinesPerPoll)
        {
            if (cursor.Pending.Count > 0)
            {
                // 收尾时还有半行：它同样覆盖了之前那一段进度，直接发它
                cursor.Progress.Clear();
                AddLine(cursor, CollectionsMarshal.AsSpan(cursor.Pending), result, keywords);
                cursor.Pending.Clear();
                cursor.ScanStart = 0;
            }
            else
            {
                FlushProgress(cursor, result, keywords);
            }
        }
    }

    /// <summary>
    /// 输出一段到换行为止的内容。
    ///
    /// <para>与挂起的进度段的关系按终端语义处理：<c>\r</c> 只是回到行首，
    /// 之后写进来的字符会把旧内容覆盖掉。所以本段非空时直接丢弃进度段（旧的那一行在
    /// 屏幕上已经看不见了），只有本段为空（<c>\r\n</c> 或末拍）才把进度段补出来。</para>
    /// </summary>
    private void EmitSegment(Cursor cursor, int start, int count, List<ExternalLogLine> result,
        IReadOnlyList<string>? keywords)
    {
        if (count > 0)
        {
            cursor.Progress.Clear();
            AddLine(cursor, CollectionsMarshal.AsSpan(cursor.Pending).Slice(start, count), result, keywords,
                lineStart: cursor.PendingStart + start);
            return;
        }

        FlushProgress(cursor, result, keywords);
    }

    /// <summary>
    /// 输出进度条的最后一段。批次数满时不输出也不清空 —— 这些字节已经出了 Pending，
    /// 清掉就真丢了，留给下一拍。
    /// </summary>
    private void FlushProgress(Cursor cursor, List<ExternalLogLine> result, IReadOnlyList<string>? keywords)
    {
        if (cursor.Progress.Count == 0 || result.Count >= MaxOutputLinesPerPoll) { return; }
        AddLine(cursor, CollectionsMarshal.AsSpan(cursor.Progress), result, keywords, lineStart: cursor.ProgressStart);
        cursor.Progress.Clear();
    }

    private void ConsumeDiscardedByte(Cursor cursor, byte value, List<ExternalLogLine> result,
        IReadOnlyList<string>? keywords)
    {
        var width = GetEncodingWidth(cursor);
        cursor.DiscardedBytes++;
        cursor.DiscardProbe.Add(value);
        if (cursor.DiscardProbe.Count < width) { return; }

        var bigEndian = IsBigEndian(cursor);
        if (IsLineFeed(cursor.DiscardProbe, 0, width, bigEndian) ||
            IsCarriageReturn(cursor.DiscardProbe, 0, width, bigEndian))
        {
            AddLine(cursor, CollectionsMarshal.AsSpan(cursor.Pending), result, keywords, wasTruncated: true);
            cursor.PendingStart += cursor.Pending.Count + cursor.DiscardedBytes;
            cursor.DiscardedBytes = 0;
            cursor.Pending.Clear();
            cursor.ScanStart = 0;
            cursor.DiscardingOversizeLine = false;
        }

        cursor.DiscardProbe.Clear();
    }

    private void FlushFinal(Cursor cursor, List<ExternalLogLine> result, IReadOnlyList<string>? keywords)
    {
        if (cursor.DiscardingOversizeLine)
        {
            AddLine(cursor, CollectionsMarshal.AsSpan(cursor.Pending), result, keywords, wasTruncated: true);
            cursor.Pending.Clear();
            cursor.ScanStart = 0;
            cursor.DiscardProbe.Clear();
            cursor.DiscardingOversizeLine = false;
            return;
        }

        ExtractLines(cursor, result, keywords, true);
    }

    private void AddLine(Cursor cursor, ReadOnlySpan<byte> bytes, List<ExternalLogLine> result, IReadOnlyList<string>? keywords,
        bool wasTruncated = false, long? lineStart = null)
    {
        if (wasTruncated)
        {
            FailureLog.Write("external-log-tail.line-truncated", correlation: _diagnosticId,
                level: FailureLog.Level.Warning, observations: (int)Math.Min(cursor.DiscardedBytes, int.MaxValue));
        }

        string text;
        if (cursor.BomEncoding is not null) { text = cursor.BomEncoding.GetString(bytes); }
        else if (_encodingMode == ExternalLogEncodings.Gbk) { text = Encoding.GetEncoding(936).GetString(bytes); }
        else if (_encodingMode == ExternalLogEncodings.Utf8) { text = Encoding.UTF8.GetString(bytes); }
        else
        {
            try { text = StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.external-log-tail.add-line.7ede6a9a", handledRoute: true);
                text = Encoding.GetEncoding(936).GetString(bytes);
            }
        }

        var raw = text.TrimEnd('\r');
        var fresh = _errorWatchStart != 0 && (lineStart ?? cursor.PendingStart) >= cursor.ErrorBaseline;
        var captureId = fresh && RawErrorCaptureId.Length == 0 && ExternalLogFilter.IsScreenshotError(raw)
            ? Guid.NewGuid().ToString("N")[..12] : string.Empty;
        if (captureId.Length > 0) RawErrorCaptureId = captureId;
        var line = ExternalLogFilter.Parse(raw, keywords, wasTruncated);
        if (line.Text.Length == 0) { return; }

        // 投影与适配在 ExternalLogPipeline 里（P7 抽出，主控侧共用同一份）。
        var first = result.Count;
        _pipeline.Append(line, raw, keywords, result, cursor.FileName);
        // 一条原始行可能投影出多行。规则捕获标识只落在其中一条可归档的 canonical
        // 记录上；重复写出会让同一张 PNG 对应多条 finding，后续归属只能被放弃。
        var claimed = false;
        for (var index = first; index < result.Count; index++)
        {
            var projected = result[index];
            var canonical = !claimed && captureId.Length > 0 && ExternalLogFilter.ShouldArchive(projected.Level) &&
                (projected.Text.Length > 0 || projected.ArchiveText.Length > 0);
            projected.CanCaptureError = canonical;
            projected.ErrorCaptureId = canonical ? captureId : string.Empty;
            if (canonical) claimed = true;
        }
    }

    /// <summary>
    /// 采集节拍上的一次检查：任务在跑却没有输出时补心跳，长时间空档补一条"日志中断"。
    ///
    /// <para>必须由采集循环调用 —— 没有新行的时候才更需要它，否则长任务在面板上看起来就是卡死。</para>
    ///
    /// <para>返回**一批**而不是一条：适配器内部会积压（一行产两条、合并组收尾、节流窗口到期），
    /// 每拍只取一条会让队列越堆越长，用户看到的日志越来越滞后。这里一次排空，
    /// 但受 <see cref="MaxOutputLinesPerPoll"/> 约束，排不完的留到下一拍。</para>
    /// </summary>
    public IReadOnlyList<ExternalLogLine> Tick()
    {
        lock (_sync)
        {
            if (_disposed) return Array.Empty<ExternalLogLine>();
            foreach (var line in _pipeline.Tick())
                _panelQueue.Add(false, line, _pipeline.ClassifyPanel(line, ModelTaskName, _modelUsage?.ActiveSession), _diagnosticId);
            var lines = new List<ExternalLogLine>();
            _panelQueue.Drain((_, line) => lines.Add(line));
            return lines;
        }
    }

    /// <summary>投影器的会话状态（顶部状态条：当前任务 / 已进节点数 / 失败数）。</summary>
    public ExternalLogProjector Projector => _pipeline.Projector;

    /// <summary>
    /// 后台装项目资源（entry → 中文任务名）：5 MB 级 JSON，绝不能挡在采集线程的启动路径上。
    /// 装好之前任务名显示 entry 原文，装好后从下一行开始生效。
    /// </summary>
    private void BeginLoadLabels(string? baseDirectory)
    {
        if (Interlocked.Exchange(ref _labelsLoading, 1) == 1) { return; }
        var directory = baseDirectory;
        _ = Task.Run(() =>
        {
            try
            {
                // 投影器与已识别适配器各要一份（MaaEnd 这类不走投影器，只给投影器
                // 会让界面上只剩英文 entry）—— 这件事由 pipeline 统一做。
                _pipeline.SetLabels(LogLabelStore.Get(directory));
            }
            catch (Exception ex)
            {
                // 读不到项目资源只是"任务名显示英文"，不该影响日志采集本身。
                FailureLog.Write("external-log-tail.load-labels", ex, _diagnosticId);
            }
        });
    }

    private static int GetEncodingWidth(Cursor cursor) => cursor.BomEncoding?.CodePage is 1200 or 1201 ? 2 :
        cursor.BomEncoding?.CodePage is 12000 or 12001 ? 4 : 1;

    private static bool IsBigEndian(Cursor cursor) => cursor.BomEncoding?.CodePage is 1201 or 12001;

    /// <summary>从 <paramref name="offset"/> 起是否是一个换行符（按编码宽度对齐）。</summary>
    private static bool IsLineFeed(IReadOnlyList<byte> bytes, int offset, int width, bool bigEndian) =>
        MatchesCodeUnit(bytes, offset, width, bigEndian, 10);

    /// <summary>从 <paramref name="offset"/> 起是否是一个回车符。</summary>
    private static bool IsCarriageReturn(IReadOnlyList<byte> bytes, int offset, int width, bool bigEndian) =>
        MatchesCodeUnit(bytes, offset, width, bigEndian, 13);

    /// <summary>
    /// 比较一个码元。UTF-16 / UTF-32 下有效字节在低位，高位补 0；
    /// UTF-8 与 GBK 下 0x0A / 0x0D 不可能出现在多字节字符的后续字节里，按字节比对即可。
    /// </summary>
    private static bool MatchesCodeUnit(IReadOnlyList<byte> bytes, int offset, int width, bool bigEndian, byte value)
    {
        if (offset < 0 || offset + width > bytes.Count) { return false; }
        for (var i = 0; i < width; i++)
        {
            var expected = i == (bigEndian ? width - 1 : 0) ? value : (byte)0;
            if (bytes[offset + i] != expected) { return false; }
        }

        return true;
    }

    /// <summary>这段待解码字节里有没有行界（<c>\n</c> 或 <c>\r</c>）。</summary>
    private static bool HasLineBreak(List<byte> bytes)
    {
        for (var i = 0; i < bytes.Count; i++)
        {
            if (bytes[i] is 10 or 13) { return true; }
        }

        return false;
    }

    private static void DetectExistingBom(FileStream stream, Cursor cursor)
    {
        var prefix = new byte[(int)Math.Min(4, stream.Length)];
        stream.Position = 0;
        var read = stream.Read(prefix, 0, prefix.Length);
        if (read != prefix.Length) { Array.Resize(ref prefix, read); }
        FindBom(prefix, out var encoding);
        cursor.BomEncoding = encoding;
        cursor.HeaderChecked = cursor.Offset > 0;
    }

    private static int FindBom(ReadOnlySpan<byte> b, out Encoding? encoding)
    {
        encoding = null;
        if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xFE && b[2] == 0 && b[3] == 0)
        { encoding = new UTF32Encoding(false, false); return 4; }
        if (b.Length >= 4 && b[0] == 0 && b[1] == 0 && b[2] == 0xFE && b[3] == 0xFF)
        { encoding = new UTF32Encoding(true, false); return 4; }
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
        { encoding = Encoding.UTF8; return 3; }
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE)
        { encoding = Encoding.Unicode; return 2; }
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
        { encoding = Encoding.BigEndianUnicode; return 2; }
        return 0;
    }

    // 即使长度相同也必须核对旧尾部，避免替换或截断后重写时沿用错误光标。
    private static bool AnchorMatches(FileStream stream, Cursor cursor)
    {
        var length = (int)Math.Min(64, cursor.Offset);
        if (length != cursor.Anchor.Length) return false;
        if (length == 0) return true;
        Span<byte> current = stackalloc byte[length];
        stream.Position = cursor.Offset - length;
        return stream.ReadAtLeast(current, length, throwOnEndOfStream: false) == length
            && current.SequenceEqual(cursor.Anchor);
    }

    private static byte[] ReadAnchor(FileStream stream, long offset)
    {
        if (offset == 0 || offset > stream.Length) { return Array.Empty<byte>(); }
        var bytes = new byte[(int)Math.Min(64, offset)];
        stream.Position = offset - bytes.Length;
        var read = stream.Read(bytes, 0, bytes.Length);
        if (read != bytes.Length) { Array.Resize(ref bytes, read); }
        return bytes;
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);

    private void SetError(Exception ex)
    {
        _readFailure.Report(ex);
        _lastError = $"日志读取失败：{_rootPath}：{ex.Message.Replace("异常", "错误", StringComparison.Ordinal)}";
    }

    // Called when task stop is requested, before the display worker's independent drain.
    // Does not take _sync or wait for source file I/O.
    internal void StopRawCapture()
    {
        try { _rawCapture?.Dispose(); }
        catch (Exception) { FailureLog.Write("raw-log-archive.local-close", correlation: _diagnosticId, localOnly: true); }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            StopRawCapture();
            _readFailure.End(recovered: false);
            _enumerationFailure.End(recovered: false);
            _unreadProbeFailure.End(recovered: false);
            _pipeline.EndDiagnostics();
            _panelQueue.Clear();
            _files.Clear(); // FileStream 只在每拍读取期间持有，均由 using 释放。
            _modelUsage?.Dispose();
        }
    }
}
