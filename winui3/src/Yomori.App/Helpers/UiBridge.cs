// -*- coding: utf-8 -*-
using System;

namespace Yomori.Helpers;

/// <summary>命令通过此接口投递 UI 动作和通知，应用启动时绑定实际处理程序。</summary>
internal static class UiBridge
{
    /// <summary>把动作送到界面线程。默认就地执行（无界面线程时这就是正确的行为）。</summary>
    public static Action<Action> Post { get; set; } = static action => action();

    /// <summary>给用户一条可见提示。默认丢弃。</summary>
    public static Action<string, string> Notify { get; set; } = static (_, _) => { };
}
