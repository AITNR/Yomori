// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 「一行原始日志 → 要上屏的行」这条流水线的核心，从 <see cref="ExternalLogTail"/> 抽出来。
///
/// <para>【为什么抽】P7 的主控侧要再投一次：Rust 代理只发**原始行 + 级别**
/// （它没有逐脚本适配器，也没有中文任务名表），投影必须由主控做，
/// 否则面板上看到的是脚本原话而不是"正在干什么"（协议缺口 #5）。
/// 如果主控侧另写一份投影逻辑，两份一定会在某次改动后分叉 ——
/// 同一份脚本日志，本机执行与通道执行显示不一样，这种差异没人查得出来。
/// 所以 Tail 与主控侧共用这一份。</para>
///
/// <para>【边界】这里只做"文本 → 行"的变换与节拍心跳，<b>不碰文件、不碰编码</b>：
/// 增量读取、字节切分、BOM 与 GBK 判定仍归 <see cref="ExternalLogTail"/>。
/// 主控侧拿到的是已经解好码的整行，正好只需要这一层。</para>
/// </summary>
public sealed class ExternalLogPipeline
{
    /// <summary>内容探针最多看多少行；到量仍未命中就放弃（显式线索缺失时才会走到这里）。</summary>
    public const int AdapterProbeLimit = 32;

    /// <summary>一拍最多产出多少行（适配器内部会积压，一次排空但要有上限）。</summary>
    public const int MaxOutputLinesPerPoll = 200;

    private readonly ExternalLogProjector _projector;
    private readonly string _view;
    private readonly ExternalLogPipeline? _analysisPipeline;
    private readonly IReadOnlyList<LogDisplayRule>? _displayRules;
    private readonly string? _remoteLogPattern;
    private bool _otherViewAnalysisActive;
    private readonly bool _captureModelErrors;
    private readonly string? _correlation;
    private readonly FailureLog.RepeatedFailure _projectionFailure;
    private readonly FailureLog.RepeatedFailure _displayRuleFailure;
    private readonly FailureLog.RepeatedFailure _analysisPrepareFailure;
    private readonly FailureLog.RepeatedFailure _tickFailure;
    private readonly FailureLog.RepeatedStatus _emptyTickLimit;
    private bool AnalyzeOtherViews => _captureModelErrors || TaskLogModel.ErrorsEnabled;
    private TaskLogModel.Session? _modelSession;
    private TaskLogPanel? _modelPanel;
    private readonly IExternalLogAdapter? _initialAdapter;
    private LogLabelMap _labels = LogLabelMap.Empty;

    /// <summary>
    /// 逐脚本深度适配器；为 <c>null</c> 时整条链路与改造前逐行等价。
    ///
    /// <para>识别只在构造时做一次（显式线索），或在头 32 行内容探针命中时绑定一次；
    /// 绑定后整份文件生命周期内不再切换 —— 通道里前后两种日志形态混着出现比不精简更难读。</para>
    /// </summary>
    private IExternalLogAdapter? _adapter;
    private ExternalLogAdapterDiagnostics? _adapterDiagnostics;

    /// <summary>内容探针累积的原始行（最多 <see cref="AdapterProbeLimit"/> 条）。</summary>
    private readonly List<string> _adapterProbeLines = new();

    /// <summary>探针已结束（命中或到量）：不再累积行，也不再反复尝试识别。</summary>
    private bool _adapterProbeDone;

    /// <param name="view">显示视图（panel / node / raw）。raw 视图直接跳过投影。</param>
    /// <param name="maafw">是否 MaaFramework 内核日志；<c>null</c> = 还不知道（交给逐行判定）。</param>
    /// <param name="adapter">显式线索命中的适配器；<c>null</c> 时靠内容探针。</param>
    public ExternalLogPipeline(string? view, bool? maafw, IExternalLogAdapter? adapter,
        bool analyzeOtherViews = false, ExternalLogAdapterHint? hint = null,
        IReadOnlyList<LogDisplayRule>? displayRules = null, string? remoteLogPattern = null, bool captureModelErrors = false,
        string? correlation = null)
    {
        _correlation = correlation;
        _projectionFailure = new("external-log-pipeline.append", correlation: correlation);
        _displayRuleFailure = new("external-log-pipeline.display-rule", correlation: correlation);
        _analysisPrepareFailure = new("external-log-pipeline.prepare-analysis", correlation: correlation);
        _tickFailure = new("external-log-pipeline.tick", correlation: correlation);
        _emptyTickLimit = new("external-log-pipeline.tick-empty-limit", correlation);
        _view = ExternalLogViews.Normalize(view);
        _adapter = adapter;
        _initialAdapter = adapter;
        _adapterProbeDone = adapter is not null;
        _projector = new ExternalLogProjector(LogLabelMap.Empty, maafw, correlation) { View = _view };
        BindAdapterDiagnostics();
        _displayRules = _view == ExternalLogViews.Panel ? displayRules : null;
        _remoteLogPattern = remoteLogPattern;
        _captureModelErrors = captureModelErrors;
        if (analyzeOtherViews && _view != ExternalLogViews.Panel)
            _analysisPipeline = new ExternalLogPipeline(ExternalLogViews.Panel, maafw, ExternalLogAdapterRegistry.Select(hint), correlation: correlation);
    }

    internal Task<ExternalLogLine> ClassifyPanel(ExternalLogLine line, string? taskName,
        TaskLogModel.Session? session, string? sourceFile = null)
    {
        try
        {
            var result = PrepareClassification(line, taskName, session, sourceFile);
            if (session is not null) _analysisPrepareFailure.End(recovered: true);
            return result;
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.external-log-pipeline.classify-panel.6ad84908", handledRoute: true);
            _analysisPrepareFailure.Report(error);
            return Task.FromResult(line);
        }
    }

    private Task<ExternalLogLine> PrepareClassification(ExternalLogLine line, string? taskName,
        TaskLogModel.Session? session, string? sourceFile)
    {
        if (_view != ExternalLogViews.Panel)
            return AnalyzeOtherViews && _analysisPipeline is not null && session is not null && line.AnalysisInputs is { } inputs
                ? AnalyzeOtherViewAsync(line, inputs, taskName, session, sourceFile)
                : Task.FromResult(line);

        if (_modelSession != session)
        {
            _modelSession = session;
            _modelPanel = session is null ? null : new TaskLogPanel(input => session.ClassifyAsync(input), _correlation);
        }

        return _modelPanel is { } panel && session is not null
            ? ObservePanelAsync(panel.Prepare(line, taskName, sourceFile), session)
            : Task.FromResult(line);
    }

    private static async Task<ExternalLogLine> ObservePanelAsync(Task<ExternalLogLine> pending, TaskLogModel.Session session)
    {
        var output = await pending.ConfigureAwait(false);
        if (output.AnalysisComplete)
        {
            output.AnalysisModelIdentity = session.Identity;
            output.AnalysisModelGeneration = session.Generation;
        }
        return output;
    }

    private async Task<ExternalLogLine> AnalyzeOtherViewAsync(ExternalLogLine line, IReadOnlyList<ExternalLogLine> inputs,
        string? taskName, TaskLogModel.Session session, string? sourceFile)
    {
        // Start in order, so the panel sees the same context even when GPU responses finish later.
        var analyzed = await Task.WhenAll(inputs.Select(input =>
            _analysisPipeline!.ClassifyPanel(input, taskName, session, sourceFile))).ConfigureAwait(false);
        return new ExternalLogLine
        {
            Text = line.Text, NodeText = line.NodeText, Raw = line.Raw, Level = line.Level,
            Kind = line.Kind, KeywordHit = line.KeywordHit, SourceTime = line.SourceTime, Compact = line.Compact,
            AnalysisErrors = analyzed.SelectMany(item => item.AnalysisErrors).ToArray(),
            AnalysisComplete = analyzed.All(item => item.AnalysisComplete),
            AnalysisModelIdentity = session.Identity,
            AnalysisModelGeneration = session.Generation,
            CanCaptureError = line.CanCaptureError, ErrorCaptureId = line.ErrorCaptureId,
        };
    }

    internal void Reset()
    {
        EndDiagnostics();
        _modelPanel?.Reset();
        _analysisPipeline?.Reset();
        _otherViewAnalysisActive = false;
        _projector.Reset();
        var nextAdapter = _initialAdapter;
        try { _adapter?.Reset(); }
        catch (Exception error)
        {
            FailureLog.Write("external-log-pipeline.reset-adapter", error, _correlation);
            if (ReferenceEquals(_adapter, nextAdapter)) nextAdapter = null;
        }
        _adapter = nextAdapter;
        BindAdapterDiagnostics();
        _adapterProbeDone = _adapter is not null;
        _adapterProbeLines.Clear();
    }

    internal void EndDiagnostics()
    {
        _projectionFailure.End(recovered: false);
        _displayRuleFailure.End(recovered: false);
        _analysisPrepareFailure.End(recovered: false);
        _tickFailure.End(recovered: false);
        _emptyTickLimit.End();
        _projector.EndDiagnostics();
        _adapterDiagnostics?.End();
        _analysisPipeline?.EndDiagnostics();
    }

    private void BindAdapterDiagnostics()
    {
        _adapterDiagnostics = null;
        if (_adapter is IExternalLogDiagnosticSource source)
            source.Diagnostics = _adapterDiagnostics = new(_adapter.Id, _correlation);
    }

    /// <summary>当前绑定的适配器（<c>null</c> = 走粗略链路）。</summary>
    public IExternalLogAdapter? Adapter => _adapter;

    /// <summary>投影器的会话状态（顶部状态条：当前任务 / 已进节点数 / 失败数）。</summary>
    public ExternalLogProjector Projector => _projector;

    /// <summary>
    /// 已适配脚本的关键字预处理：剔除**恰好是级别词**的关键字。
    ///
    /// <para>第三期实测：MaaFW 原始内核行里 `save_on_error` / `CloseErrorDialog` 会命中
    /// 裸 `ERROR`，而「关键字命中绝不吞」会把整条英文长行以两行旧形态推上屏。
    /// 已适配脚本的 ERR / WRN 由适配器自己必出，不依赖关键字；用户自定义的业务关键字
    /// （`TaskChainError` / `SubTaskError` 等）一律保留。未适配族不受影响。</para>
    /// </summary>
    public IReadOnlyList<string>? EffectiveKeywords(IReadOnlyList<string>? keywords)
    {
        if (_adapter is null || keywords is null || keywords.Count == 0) { return keywords; }
        var kept = new List<string>(keywords.Count);
        foreach (var keyword in keywords)
        {
            var word = (keyword ?? string.Empty).Trim();
            if (word.Length == 0 || ExternalLogFilter.IsBareLevelWord(word)) { continue; }
            kept.Add(keyword ?? string.Empty);
        }

        return kept;
    }

    /// <summary>
    /// 投影一行。<paramref name="line"/> 是 <see cref="ExternalLogFilter.Parse"/> 的结果
    /// （级别与关键字都判过了），<paramref name="raw"/> 是它的原文。
    ///
    /// <para>产出写进 <paramref name="result"/>：可能 0 条（丢弃）、1 条，也可能多条
    /// （适配器跨行合成时会把前面攒的行一起放出来）。</para>
    /// </summary>
    public void Append(
        ExternalLogLine line, string raw, IReadOnlyList<string>? keywords, List<ExternalLogLine> result,
        string? fileName = null)
    {
        var first = result.Count;
        AppendCore(line, raw, keywords, result);
        if (_displayRules is { Count: > 0 } && result.Count == first + 1)
        {
            var projected = result[first];
            // 多行输出、关键字告警和其他记录继续由原有投影处理。
            if (!projected.KeywordHit && (projected.Raw.Length == 0 || projected.Raw == raw))
            {
                try
                {
                    foreach (var rule in _displayRules)
                    {
                        var display = rule.Match(raw, fileName, _remoteLogPattern);
                        if (display is null) continue;
                        if (projected.Level is not (ExternalLogLevel.Error or ExternalLogLevel.Warn)
                            || display.Kind is ExternalLogKind.TaskFail or ExternalLogKind.Warn)
                            projected.DisplayOverride = display;
                        break;
                    }
                    _displayRuleFailure.End(recovered: true);
                }
                catch (Exception error) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.external-log-pipeline.append.b7e8e6d8", handledRoute: true);
                    _displayRuleFailure.Report(error);
                }
            }
        }
        if (_analysisPipeline is null) return;
        if (!AnalyzeOtherViews)
        {
            if (_otherViewAnalysisActive) _analysisPipeline.Reset();
            _otherViewAnalysisActive = false;
            return;
        }

        _otherViewAnalysisActive = true;
        var inputs = new List<ExternalLogLine>();
        _analysisPipeline.AppendCore(line, raw, keywords, inputs);
        if (inputs.Count == 0) return;
        if (result.Count == first) result.Add(new ExternalLogLine { NodeText = line.Text, Raw = raw, Level = line.Level });
        result[first].AnalysisInputs = inputs;
    }

    private void AppendCore(
        ExternalLogLine line, string raw, IReadOnlyList<string>? keywords, List<ExternalLogLine> result)
    {
        var count = result.Count;
        try
        {
            AppendProjected(line, raw, keywords, result);
            // Some adapters omit the row before the panel gets it. Give well-formed game
            // evidence a model-only input, not a new unconditional display rule.
            if (result.Count == count && _view == ExternalLogViews.Panel && TaskLogModel.Enabled &&
                line.Level is not (ExternalLogLevel.Trace or ExternalLogLevel.Debug) && TaskLogPanel.CanConsiderGameEvidence(raw))
                result.Add(new ExternalLogLine { Text = line.Text, Raw = raw, NodeText = line.ArchiveText,
                    Level = line.Level, SourceTime = line.SourceTime, ModelOnly = true });
            _projectionFailure.End(recovered: true);
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.external-log-pipeline.append-core.f3ee96c1", handledRoute: true);
            _projectionFailure.Report(error);
            result.RemoveRange(count, result.Count - count);
            result.Add(line);
        }
    }

    private void AppendProjected(
        ExternalLogLine line, string raw, IReadOnlyList<string>? keywords, List<ExternalLogLine> result)
    {
        // 原文视图不投影：用户要看原文时再套一层"重写"就自相矛盾了。
        if (_view == ExternalLogViews.Raw)
        {
            result.Add(line);
            return;
        }

        // 显式线索缺失时，用前 32 行做一次内容探针（字节时代就知道是哪家的日志最好，
        // 但预设缺省也得能用）。探针期间的行已按粗略链路上屏，不做回溯改写 ——
        // 前面那几行留在面板上不影响阅读，反倒是"重排历史"会让人找不到自己刚才看到的那条。
        if (_adapter is null && !_adapterProbeDone)
        {
            _adapterProbeLines.Add(raw);
            _adapter = ExternalLogAdapterRegistry.DetectByContent(_adapterProbeLines);
            if (_adapter is not null) BindAdapterDiagnostics();
            (_adapter as IExternalLogLabelAware)?.SetLabels(Volatile.Read(ref _labels));
            if (_adapter is not null || _adapterProbeLines.Count >= AdapterProbeLimit)
            {
                _adapterProbeDone = true;
            }
        }

        // 未识别脚本：**这条链路一个字符都不改**，保证改造前后逐行一致。
        if (_adapter is null)
        {
            // 投影必须发生在外部日志过滤器之后、截断之前 —— Parse 只做级别识别与规整，
            // 真正的截断在 NormalizeLine 里，而它作用在投影文本上（投影文本本来就很短）。
            var projection = _projector.Project(raw);
            if (!projection.Emit) { return; }
            if (projection.UseRaw)
            {
                result.Add(line);
                return;
            }

            if (projection.PanelText.Length == 0 && projection.NodeText.Length == 0) { return; }

            // Text 是"这个视图该显示的那一行"：节点视图下节点名才是内容，面板视图下 focus 才是内容。
            var display = _view == ExternalLogViews.Node
                ? (projection.NodeText.Length > 0 ? projection.NodeText : projection.PanelText)
                : projection.PanelText;
            result.Add(new ExternalLogLine
            {
                Text = display,
                NodeText = projection.NodeText,
                Kind = projection.Kind,
                Level = line.Level,
                KeywordHit = line.KeywordHit,
            });
            return;
        }

        // 已识别脚本：交给适配器决定这一行的形态。
        var adapted = _adapter.Project(raw, Environment.TickCount64);

        // fail-open：适配器不认识这一行，原样交给粗略链路（Compact 保持 false）。
        if (adapted.UseRaw)
        {
            result.Add(line);
            return;
        }

        if (!adapted.Emit)
        {
            // 关键字命中**绝不吞**，但已适配脚本不回到两行旧模板：MaaFW 内核原始行里
            // `save_on_error` / `CloseErrorDialog` 这类技术词会命中宽泛的 `ERROR` 关键字，
            // 第三期实测 124/124 条 Compact:false 行都含 error，整条英文长行以两行形态刷屏。
            // 改用一条单行短句承载命中事实，原始行仍逐字进归档。
            if (line.KeywordHit)
            {
                result.Add(new ExternalLogLine
                {
                    Text = "⚠ 关键字命中：" + ExternalLogFilter.FirstKeyword(raw, keywords),
                    NodeText = raw,
                    Raw = raw,
                    Kind = ExternalLogKind.Warn,
                    Level = line.Level is ExternalLogLevel.Warn or ExternalLogLevel.Error
                        ? line.Level : ExternalLogLevel.Warn,
                    KeywordHit = true,
                    Compact = true,
                    SourceTime = adapted.SourceTime,
                });
                return;
            }

            // 警告/错误行绝不吞：适配器的降噪规则针对的是过程噪声。
            // 例外：适配器明确标记 MetaOnly 的结构 / 元数据行（BetterGI 头行只有类名、
            // 没有消息体），它的语义已并入紧随的业务行，按级别强制放行只会推上一条空壳行。
            if ((line.Level is ExternalLogLevel.Warn or ExternalLogLevel.Error) && !adapted.MetaOnly)
            {
                result.Add(line);
            }

            return;
        }

        if (adapted.PanelText.Length == 0 && adapted.NodeText.Length == 0) { return; }

        // 面板档可能为空（节点档独有的行）：与现有投影链路保持一致，照样交出 ——
        // 上屏侧按"Text 为空"决定不显示，但归档仍要拿到 NodeText，不能在这里就把行丢掉。
        var adaptedDisplay = _view == ExternalLogViews.Node
            ? (adapted.NodeText.Length > 0 ? adapted.NodeText : adapted.PanelText)
            : adapted.PanelText;

        // 级别前缀（[错误] / [警告]）不在这里加：深度适配的正文已经自带 ✗ / ⚠ 符号，
        // 再加一层级别文字就重复了。NodeText 填原始行，归档因此仍与脚本自己的日志一致。
        result.Add(new ExternalLogLine
        {
            Text = adaptedDisplay,
            NodeText = adapted.NodeText,
            Raw = raw,
            Kind = adapted.Kind,
            // BetterGI 这类脚本把级别写在头行、正文在下一行：适配器跨行合成后，
            // 当前正文行的 Classify 恒为 Unknown。优先用适配器给出的真实级别，
            // 否则界面的「只看错误」筛选器与 TRACE/DEBUG 归档闸都会错配。
            Level = adapted.Level ?? line.Level,
            KeywordHit = line.KeywordHit,
            Compact = adapted.Compact,
            SourceTime = adapted.SourceTime,
        });
    }

    /// <summary>
    /// 一拍：适配器积压排空 / 内核日志心跳与"日志中断"。
    ///
    /// <para>必须由采集循环按固定节拍调用 —— 没有新行的时候才更需要它，
    /// 否则长任务在面板上看起来就是卡死。</para>
    ///
    /// <para>返回**一批**而不是一条：适配器内部会积压（一行产两条、合并组收尾、节流窗口到期），
    /// 每拍只取一条会让队列越堆越长，用户看到的日志越来越滞后。这里一次排空，
    /// 但受 <see cref="MaxOutputLinesPerPoll"/> 约束，排不完的留到下一拍。</para>
    /// </summary>
    public IReadOnlyList<ExternalLogLine> Tick()
    {
        var lines = TickCore();
        if (_otherViewAnalysisActive && AnalyzeOtherViews && _analysisPipeline?.TickCore() is { Count: > 0 } inputs)
        {
            if (lines.Count == 0) lines.Add(new ExternalLogLine { NodeText = inputs[0].ArchiveText });
            lines[0].AnalysisInputs = inputs;
        }
        return lines;
    }

    private List<ExternalLogLine> TickCore()
    {
        var result = new List<ExternalLogLine>();
        try
        {
            CollectTicks(result);
            _tickFailure.End(recovered: true);
        }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.external-log-pipeline.tick-core.ee662122", handledRoute: true);
            _tickFailure.Report(error);
        }
        return result;
    }

    private void CollectTicks(List<ExternalLogLine> result)
    {
        var now = Environment.TickCount64;

        if (_adapter is not null)
        {
            for (var i = 0; i < MaxOutputLinesPerPoll; i++)
            {
                var projection = _adapter.Tick(now);
                if (projection is null)
                {
                    _emptyTickLimit.Observe(0);
                    return;
                }
                if (projection.PanelText.Length == 0 && projection.NodeText.Length == 0) { continue; }

                result.Add(new ExternalLogLine
                {
                    Text = projection.PanelText,
                    NodeText = projection.NodeText,
                    Kind = projection.Kind,
                    Level = projection.Level ?? ExternalLogLevel.Info,
                    Compact = true,
                    SourceTime = projection.SourceTime,
                });
            }
            _emptyTickLimit.Observe(result.Count == 0 ? MaxOutputLinesPerPoll : 0);
            return;
        }

        var tick = _projector.Tick(now);
        if (tick is null) { return; }
        result.Add(new ExternalLogLine
        {
            Text = tick.PanelText,
            NodeText = tick.NodeText,
            Kind = tick.Kind,
            Level = ExternalLogLevel.Info,
        });
    }

    /// <summary>
    /// 装中文标签（entry → 中文任务名 / 节点名）。
    ///
    /// <para>投影器与适配器各要一份：已识别的适配器族（MaaEnd 等）不再走投影器，
    /// 只给它一份就会让界面上只剩英文 entry。</para>
    /// </summary>
    public void SetLabels(LogLabelMap labels)
    {
        Volatile.Write(ref _labels, labels);
        _projector.SetLabels(labels);
        _analysisPipeline?.SetLabels(labels);
        (_adapter as IExternalLogLabelAware)?.SetLabels(labels);
    }
}
