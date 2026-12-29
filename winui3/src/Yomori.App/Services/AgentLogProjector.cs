// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 主控侧对**代理发来的原始日志行**再投一次影（协议缺口 #5 / #6）。
///
/// <para>【为什么投影不在代理里做】Rust 代理只保留"原始行 + 级别"：逐脚本适配器有两千行，
/// 里面绑着中文任务名表（`LogLabelMap`，5 MB 级 JSON）与各脚本行文习惯；
/// 把它搬进代理等于把一份会持续变动的展示逻辑固化进常驻进程，而且每个目标账户都要
/// 各装一份标签表。主控本来就有一整套现成实现，代理只发原始行、由主控在收到时投一次，
/// 展示口径与本机执行完全相同（协议 §3.11 决策 10）。</para>
///
/// <para>【心跳与"日志中断"】也在这里补（缺口 #6）：长时间没有新行时，
/// 面板上会补一条「⋯ 进行中」或「⋯ 日志中断」，否则一个安静的长任务看起来就是卡死。
/// 这件事必须由**正在收日志的那一侧**做 —— 代理不知道主控面板上已经多久没刷新了。</para>
/// </summary>
public sealed class AgentLogProjector
{
    private readonly ExternalLogPipeline _pipeline;
    private readonly Dictionary<string, (ExternalLogPipeline Pipeline, IReadOnlyList<string>? Keywords)> _taskPipelines = new(StringComparer.Ordinal);
    private readonly TaskLogQueue<LogFrame> _pending = new();
    private readonly HashSet<string> _activeTasks = new(StringComparer.Ordinal);
    // 同一原始帧的多条投影共享一个捕获身份；待处理队列持有帧期间标记有效。
    // 弱键不把已投影的原始日志正文强留到整次长任务结束；值不持有源帧。
    private static readonly object CapturedSourceMarker = new();
    private readonly ConditionalWeakTable<LogFrame, object> _capturedSources = new();

    internal TaskLogModel.Usage? ModelUsage { get; set; }

    /// <param name="view">显示视图；默认面板档。</param>
    /// <param name="baseDirectory">项目资源目录（取中文任务名用）；<c>null</c> = 默认。</param>
    /// <param name="keywords">
    /// 任务配置里的关键字。代理侧已经按关键字判过一次并给了 <c>isAbnormal</c>，
    /// 这里只为"关键字命中但被适配器降噪吞掉"的那条补一句提示，所以传原列表即可。
    /// </param>
    public AgentLogProjector(string? view = null, string? baseDirectory = null,
        IReadOnlyList<string>? keywords = null, string? correlation = null)
    {
        _pipeline = new ExternalLogPipeline(view, null, null, correlation: correlation);
        _keywords = keywords;
        BeginLoadLabels(baseDirectory, correlation);
    }

    /// <summary>任务配置里的关键字（见构造参数）。每轮指令下发时刷新。</summary>
    public IReadOnlyList<string>? Keywords => Volatile.Read(ref _keywords);

    private IReadOnlyList<string>? _keywords;

    internal void ConfigureTasks(IEnumerable<TaskConfig> tasks, bool captureModelErrors, string correlation)
    {
        var library = LaunchPresetStore.Library;
        Reset();
        _taskPipelines.Clear();
        var duplicateNames = 0;
        foreach (var task in tasks)
        {
            if (_taskPipelines.ContainsKey(task.DisplayName))
            {
                duplicateNames++;
                continue;
            }
            var hint = new ExternalLogAdapterHint
            {
                PresetId = task.LaunchPresetId, LogPath = task.ExternalLogPath,
                LogPattern = task.ExternalLogPattern,
            };
            var pipeline = new ExternalLogPipeline(task.ExternalLogView, null, ExternalLogAdapterRegistry.Select(hint),
                analyzeOtherViews: true, hint: hint, displayRules: LaunchPresetStore.FindLogRules(library, task),
                remoteLogPattern: task.ExternalLogPattern, captureModelErrors: captureModelErrors, correlation: correlation);
            _taskPipelines.Add(task.DisplayName, (pipeline, task.ExternalLogKeywords?.ToArray()));
            var path = task.ScriptPath;
            _ = Task.Run(() =>
            {
                try { pipeline.SetLabels(LogLabelStore.Get(Path.IsPathFullyQualified(path) ? Path.GetDirectoryName(path) : null)); }
                catch (Exception error) { FailureLog.Write("agent-log-projector.load-task-labels", error, correlation); }
            });
        }
        if (duplicateNames > 0)
            FailureLog.Write("agent-log-projector.duplicate-task-name", correlation: correlation,
                observations: duplicateNames, level: FailureLog.Level.Warning);
    }

    internal void Reset()
    {
        _pending.Clear();
        _capturedSources.Clear();
        _pipeline.Reset();
        _activeTasks.Clear();
        foreach (var entry in _taskPipelines.Values) entry.Pipeline.Reset();
    }

    internal void EndDiagnostics()
    {
        _pending.Clear();
        _pipeline.EndDiagnostics();
        foreach (var entry in _taskPipelines.Values) entry.Pipeline.EndDiagnostics();
    }

    /// <summary>
    /// 换一批关键字。<b>每轮指令都要重设</b> —— 关键字是任务级的，
    /// 上一轮的关键字留在投影器里会让这一轮的「关键字命中」标记张冠李戴。
    /// </summary>
    public void SetKeywords(IReadOnlyList<string>? keywords) => Volatile.Write(ref _keywords, keywords);

    /// <summary>当前绑定的适配器（排障用；<c>null</c> = 走粗略链路）。</summary>
    public string AdapterName => _pipeline.Adapter?.GetType().Name ?? string.Empty;

    /// <summary>
    /// 投影一帧日志。返回**零到多帧**：
    ///
    /// <para>· 0 帧 = 这一行被降噪吞掉（或只对节点档有意义而当前是面板档）；</para>
    /// <para>· 多帧 = 适配器跨行合成（BetterGI 的三行一组、MaaEnd 的合并组收尾）。</para>
    ///
    /// <para>保留指令归属与任务名。网关在 GPU 结果按顺序交付后为面板分配序号。</para>
    /// </summary>
    public IReadOnlyList<LogFrame> Project(LogFrame frame)
    {
        var result = new List<LogFrame>();
        var raw = frame.Message ?? string.Empty;
        if (raw.Length == 0)
        {
            return result;
        }

        var configured = _taskPipelines.TryGetValue(frame.TaskName, out var entry);
        var pipeline = configured ? entry.Pipeline : _pipeline;
        var keywords = pipeline.EffectiveKeywords(configured ? entry.Keywords : Keywords);
        var parsed = ExternalLogFilter.Parse(raw, keywords, wasTruncated: false);
        if (parsed.Text.Length == 0)
        {
            return result;
        }

        _activeTasks.Add(configured ? frame.TaskName : string.Empty);
        var lines = new List<ExternalLogLine>();
        pipeline.Append(parsed, raw, keywords, lines);

        foreach (var line in lines)
        {
            _pending.Add(frame, line, pipeline.ClassifyPanel(line, frame.TaskName, ModelUsage?.ActiveSession), frame.Id);
        }
        _pending.Drain((source, line) => result.Add(Shape(source, line)));

        return result;
    }

    /// <summary>
    /// 一拍：适配器积压 / 心跳 / 日志中断。由 1 Hz 的状态轮询调用（见
    /// <see cref="AgentSessionGateway.TryReadLiveLogs"/>）。
    /// </summary>
    /// <param name="template">取 <c>id</c> / <c>taskName</c> 的样本帧；<c>null</c> 时用空值。</param>
    /// <param name="nextSeq">心跳帧的 seq（必须比已有的都大，否则面板按 seq 去重会把它丢掉）。</param>
    public IReadOnlyList<LogFrame> Tick(LogFrame? template, long nextSeq, bool final = false)
    {
        var result = new List<LogFrame>();
        foreach (var name in _activeTasks)
        {
            var pipeline = _taskPipelines.TryGetValue(name, out var entry) ? entry.Pipeline : _pipeline;
            foreach (var line in pipeline.Tick())
            {
                var source = new LogFrame { Id = template?.Id ?? string.Empty, TaskName = name.Length == 0 ? template?.TaskName ?? string.Empty : name,
                    Time = DateTimeOffset.Now.ToString("HH:mm:ss"), Seq = nextSeq++ };
                _pending.Add(source, line, pipeline.ClassifyPanel(line, name, ModelUsage?.ActiveSession), source.Id);
            }
        }
        _pending.Drain((source, line) => result.Add(Shape(source, line)), final);

        return result;
    }

    /// <summary>把投影结果套回协议帧。</summary>
    private LogFrame Shape(LogFrame template, ExternalLogLine line)
    {
        var rawCaptureId = ClaimRuleCapture(template, line) ? template.RawCaptureId : string.Empty;
        return new LogFrame
        {
            Id = template.Id,
            Seq = template.Seq,
            Time = line.SourceTime.Length > 0 ? line.SourceTime : template.Time,
            TaskName = template.TaskName,
            Message = line.PanelText,
            ArchiveMessage = line.ArchiveText,
            AnalysisErrors = line.AnalysisErrors,
            AnalysisComplete = line.AnalysisComplete,
            AnalysisModelIdentity = line.AnalysisModelIdentity,
            AnalysisModelGeneration = line.AnalysisModelGeneration,
            CaptureTail = 0,
            CaptureConnectionGeneration = template.CaptureConnectionGeneration,
            RawCaptureId = rawCaptureId,
            Level = line.Level.ToString().ToLowerInvariant(),
            // 异常标记以"投影后的级别"为准：原始行里的 error 字样可能只是正文里提到它，
            // 而适配器已经按真实字段判过一遍（`SaveError` 之类不会被当错误）。
            IsAbnormal = line.Level is ExternalLogLevel.Error,
            Compact = line.PanelCompact,
            // 界面与归档都用枚举名（`Plain` / `TaskStart` / `Heartbeat`…）而不是小写字面量：
            // 主控侧 `RdpLiveLog.Kind` 一直是 `ExternalLogKind.ToString()`，
            // 换成小写会让两套日志在归档里出现两种写法。
            Kind = line.PanelKind.ToString(),
        };
    }

    private bool ClaimRuleCapture(LogFrame template, ExternalLogLine line)
    {
        if (template.RawCaptureId.Length == 0) return false;
        if (!ExternalLogFilter.ShouldArchive(line.Level) ||
            (line.PanelText.Length == 0 && line.ArchiveText.Length == 0)) return false;
        return _capturedSources.TryAdd(template, CapturedSourceMarker);
    }

    /// <summary>
    /// 后台装项目资源（entry → 中文任务名）。5 MB 级 JSON，绝不挡在收日志的路径上；
    /// 装好之前任务名显示 entry 原文。
    /// </summary>
    private void BeginLoadLabels(string? baseDirectory, string? correlation)
    {
        _ = Task.Run(() =>
        {
            try
            {
                _pipeline.SetLabels(LogLabelStore.Get(baseDirectory));
            }
            catch (Exception error)
            {
                FailureLog.Write("agent-log-projector.load-default-labels", error, correlation);
            }
        });
    }
}
