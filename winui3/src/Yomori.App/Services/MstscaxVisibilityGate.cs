// -*- coding: utf-8 -*-
using System;

namespace Yomori.Services;

/// <summary>
/// mstscax 画面的「弹窗遮挡闸门」。
///
/// <para><b>为什么必须有：</b>宿主窗口是原生子窗口，在合成层级上永远位于 XAML 之上 ——
/// ContentDialog 打开后会被画面整块压住（airspace 限制）。内嵌形态一直如此，
/// 换成独立宿主进程后约束不变。</para>
///
/// <para><b>做法：</b>对话框开合前后统一把所有画面藏起来 / 放回去。用引用计数支持嵌套
/// （对话框里再弹一个对话框时不能提前恢复）。</para>
///
/// <para><b>为什么放在 <see cref="Helpers.DialogHelper"/> 上：</b>那里是全项目唯一允许
/// 打开 ContentDialog 的入口，冒烟里有断言禁止源码出现裸 <c>.ShowAsync()</c>。</para>
/// </summary>
internal static class MstscaxVisibilityGate
{
    private static readonly object Sync = new();
    private static int _depth;

    /// <summary>需要隐藏所有画面。仅在 UI 线程触发。</summary>
    public static event Action? Suspended;

    /// <summary>可以恢复画面。仅在 UI 线程触发。</summary>
    public static event Action? Resumed;

    /// <summary>当前是否处于「因弹窗而隐藏」状态。</summary>
    public static bool IsSuspended
    {
        get { lock (Sync) { return _depth > 0; } }
    }

    public static void Enter(string? correlation = null)
    {
        lock (Sync)
        {
            if (_depth++ > 0)
            {
                return;
            }
        }

        Notify(Suspended, "dialog.suspend-rdp-host", correlation);
    }

    public static void Exit(string? correlation = null, bool canNotify = true)
    {
        lock (Sync)
        {
            if (_depth == 0) return;
            if (--_depth > 0) return;
        }

        if (canNotify) Notify(Resumed, "dialog.resume-rdp-host", correlation);
        else FailureLog.Write("dialog.resume-rdp-host-ui-unavailable", correlation: correlation, level: FailureLog.Level.Warning);
    }

    private static void Notify(Action? handlers, string operation, string? correlation)
    {
        if (handlers is null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception error) { FailureLog.Write(operation, error, correlation); }
        }
    }
}
