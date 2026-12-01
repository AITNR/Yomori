// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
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
    private int _labelsLoading;

    /// <param name="view">显示视图；默认面板档。</param>
    /// <param name="baseDirectory">项目资源目录（取中文任务名用）；<c>null</c> = 默认。</param>
    /// <param name="keywords">
    /// 任务配置里的关键字。代理侧已经按关键字判过一次并给了 <c>isAbnormal</c>，
    /// 这里只为"关键字命中但被适配器降噪吞掉"的那条补一句提示，所以传原列表即可。
    /// </param>
    public AgentLogProjector(string? view = null, string? baseDirectory = null,
        IReadOnlyList<string>? keywords = null)
    {
        _pipeline = new ExternalLogPipeline(view, null, null);
        _keywords = keywords;
        BeginLoadLabels(baseDirectory);
    }

    /// <summary>任务配置里的关键字（见构造参数）。每轮指令下发时刷新。</summary>
    public IReadOnlyList<string>? Keywords => Volatile.Read(ref _keywords);

    private IReadOnlyList<string>? _keywords;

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
    /// <para>返回的帧保留原帧的 <c>id</c> / <c>seq</c> / <c>time</c> / <c>taskName</c>，
    /// 只替换 <c>message</c> / <c>compact</c> / <c>kind</c> / <c>level</c> ——
    /// 排序与去重靠 <c>seq</c>，重编号会让会话层的 Seq 游标错乱。</para>
    /// </summary>
    public IReadOnlyList<LogFrame> Project(LogFrame frame)
    {
        var result = new List<LogFrame>();
        var raw = frame.Message ?? string.Empty;
        if (raw.Length == 0)
        {
            return result;
        }

        var parsed = ExternalLogFilter.Parse(raw, Keywords, wasTruncated: false);
        if (parsed.Text.Length == 0)
        {
            return result;
        }

        var lines = new List<ExternalLogLine>();
        _pipeline.Append(parsed, raw, Keywords, lines);

        foreach (var line in lines)
        {
            result.Add(Shape(frame, line, raw));
        }

        return result;
    }

    /// <summary>
    /// 一拍：适配器积压 / 心跳 / 日志中断。由 1 Hz 的状态轮询调用（见
    /// <see cref="AgentSessionGateway.TryReadLiveLogs"/>）。
    /// </summary>
    /// <param name="template">取 <c>id</c> / <c>taskName</c> 的样本帧；<c>null</c> 时用空值。</param>
    /// <param name="nextSeq">心跳帧的 seq（必须比已有的都大，否则面板按 seq 去重会把它丢掉）。</param>
    public IReadOnlyList<LogFrame> Tick(LogFrame? template, long nextSeq)
    {
        var result = new List<LogFrame>();
        var ticks = _pipeline.Tick();
        if (ticks.Count == 0)
        {
            return result;
        }

        foreach (var line in ticks)
        {
            var frame = Shape(template, line, raw: line.NodeText ?? string.Empty);
            frame.Seq = nextSeq++;
            frame.Time = DateTimeOffset.Now.ToString("HH:mm:ss");
            result.Add(frame);
        }

        return result;
    }

    /// <summary>把投影结果套回协议帧。</summary>
    private static LogFrame Shape(LogFrame? template, ExternalLogLine line, string raw)
    {
        return new LogFrame
        {
            Id = template?.Id ?? string.Empty,
            Seq = template?.Seq ?? 0,
            Time = template?.Time ?? string.Empty,
            TaskName = template?.TaskName ?? string.Empty,
            Message = line.Text ?? string.Empty,
            Level = line.Level.ToString().ToLowerInvariant(),
            // 异常标记以"投影后的级别"为准：原始行里的 error 字样可能只是正文里提到它，
            // 而适配器已经按真实字段判过一遍（`SaveError` 之类不会被当错误）。
            IsAbnormal = line.Level is ExternalLogLevel.Error,
            Compact = line.Compact,
            // 界面与归档都用枚举名（`Plain` / `TaskStart` / `Heartbeat`…）而不是小写字面量：
            // 主控侧 `RdpLiveLog.Kind` 一直是 `ExternalLogKind.ToString()`，
            // 换成小写会让两套日志在归档里出现两种写法。
            Kind = line.Kind.ToString(),
        };
    }

    /// <summary>
    /// 后台装项目资源（entry → 中文任务名）。5 MB 级 JSON，绝不挡在收日志的路径上；
    /// 装好之前任务名显示 entry 原文。
    /// </summary>
    private void BeginLoadLabels(string? baseDirectory)
    {
        if (Interlocked.Exchange(ref _labelsLoading, 1) == 1) { return; }

        _ = Task.Run(() =>
        {
            try
            {
                _pipeline.SetLabels(LogLabelStore.Get(baseDirectory));
            }
            catch
            {
                // 读不到项目资源只是"任务名显示英文"，不该影响日志投影本身。
            }
        });
    }
}
