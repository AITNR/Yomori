// -*- coding: utf-8 -*-
using System;
using System.Threading;

namespace Yomori.Services;

/// <summary>
/// 配置所有者线程上的编辑版本和待保存状态。宿主负责计时和同步写盘。
/// 保存内核重排 Order、设置 Tasks 和 Sanitize 产生的通知由 MarkDirty 抑制。
/// 已确认属于后续编辑的通知可单独登记，不会被旧版本的完成回调清除。
/// </summary>
public sealed class ConfigAutoSaver
{
    /// <summary>
    /// 去抖窗口（毫秒）。取值理由：任务字段大多是失焦才写回，一次性连改几个框的间隔
    /// 通常在此之内；再长会让"改完马上关程序"的窗口变大，再短会把一次编辑拆成多次写盘。
    /// </summary>
    public const int DefaultDelayMs = 600;

    // 同一版本可能重试多次。每次开始都创建独立对象，完成时同时核对尝试身份和版本。
    internal sealed record SaveAttempt(long Version, string Correlation);

    private long _version;
    private SaveAttempt? _pending;
    private SaveAttempt? _active;
    private int _deferredEdit;

    public ConfigAutoSaver(int delayMs = DefaultDelayMs)
    {
        DelayMs = Math.Max(1, delayMs);
    }

    /// <summary>去抖窗口长度（毫秒），宿主按它设置计时器间隔。</summary>
    public int DelayMs { get; }

    /// <summary>有没有尚未落盘的改动。</summary>
    public bool HasPending => _pending is not null && (_active is null || _pending.Version > _active.Version);

    internal string? Correlation => _pending?.Correlation ?? _active?.Correlation;
    internal long SavedVersion { get; private set; }

    /// <summary>是否正处在落盘过程中。</summary>
    public bool IsApplying => _active is not null;

    /// <summary>
    /// 标记一次改动。
    /// </summary>
    /// <returns>
    /// 每次有效标记都返回 true，通知宿主重新计时。保存内核的通知返回 false。
    /// </returns>
    public bool MarkDirty() => MarkDirty(correlation: null);

    internal bool MarkDirty(string? correlation) => !IsApplying && MarkEdited(correlation);

    // 只有这个标记跨线程。编辑版本、诊断号和计时器始终由配置所有者线程处理。
    internal void DeferEdit() => Interlocked.Exchange(ref _deferredEdit, 1);

    internal bool AcceptDeferredEdit() => Interlocked.Exchange(ref _deferredEdit, 0) != 0 && MarkEdited();

    internal bool MarkEdited(string? correlation = null)
    {
        var id = HasPending ? _pending!.Correlation : correlation ?? Guid.NewGuid().ToString("N");
        _pending = new SaveAttempt(++_version, id);
        return true;
    }

    /// <summary>
    /// 进入落盘。已经在落盘中、或根本没有待存改动时返回 false（调用方直接返回即可）。
    /// 返回值只表示"这次轮到你写了"，落盘本身成功与否由宿主处理。
    /// </summary>
    public bool BeginApply() => BeginPending() is not null;

    internal SaveAttempt? BeginPending()
    {
        if (IsApplying || _pending is null) return null;
        return _active = new SaveAttempt(_pending.Version, _pending.Correlation);
    }

    internal SaveAttempt BeginExplicit(string? correlation, bool retryOnFailure)
    {
        if (IsApplying) throw new InvalidOperationException("配置正在保存。");
        var id = correlation ?? Correlation ?? Guid.NewGuid().ToString("N");
        _active = new SaveAttempt(++_version, id);
        // 可回滚的编辑失败后只重试之前积累的改动。手动保存失败则保留本次完整配置。
        if (retryOnFailure) _pending = new SaveAttempt(_version, _pending?.Correlation ?? id);
        return _active;
    }

    /// <summary>退出落盘。写入失败时保留待存标记，下一次编辑或显式刷新可以重试。</summary>
    public void EndApply(bool succeeded = true)
    {
        if (_active is { } attempt) EndApply(attempt, succeeded);
    }

    internal void EndApply(SaveAttempt attempt, bool succeeded)
    {
        if (!ReferenceEquals(_active, attempt)) return;
        _active = null;
        if (!succeeded) return;

        SavedVersion = attempt.Version;
        if (_pending is not null && _pending.Version <= attempt.Version) _pending = null;
    }

    /// <summary>丢弃待存标记（不落盘）。只在明确知道改动不该保存时用。</summary>
    public void Clear()
    {
        Interlocked.Exchange(ref _deferredEdit, 0);
        _pending = null;
        _active = null;
    }
}
