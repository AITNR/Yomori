// -*- coding: utf-8 -*-
using System;

namespace Yomori.Helpers;

/// <summary>
/// 界面动作的间接层 —— 刻意**不引用任何 WinUI 类型**。
///
/// <para>【为什么需要这一层】<see cref="RelayCommand"/> / <see cref="AsyncRelayCommand"/> 是
/// 主控端与会话代理**共用**的文件（<c>Yomori.Agent.csproj</c> 把 <c>Helpers/**</c> 整目录链接过去），
/// 而代理进程里没有 WinUI 运行时、没有 <c>App</c> 类、连 <c>NotificationService</c> 都被排除在
/// 编译范围之外。在共用文件里直接写 <c>App.MainWindow</c> / <c>NotificationService</c>，
/// 代理工程会 CS0103 直接编译失败（2026-12-04 CI 上栽过一次，发布步骤整条断掉）。</para>
///
/// <para>【怎么用】主控端启动时把真正的实现挂上来（见 <c>App.OnLaunched</c>）：
/// <list type="bullet">
/// <item><see cref="Post"/> 挂成"不在界面线程就 TryEnqueue"；</item>
/// <item><see cref="Notify"/> 挂成 <c>NotificationService.Show</c>。</item>
/// </list>
/// 代理里保持默认实现：<see cref="Post"/> 就地执行、<see cref="Notify"/> 丢弃 —— 代理本来就没有
/// 界面线程，也没有能弹提示的地方。</para>
/// </summary>
internal static class UiBridge
{
    /// <summary>把动作送到界面线程。默认就地执行（无界面线程时这就是正确的行为）。</summary>
    public static Action<Action> Post { get; set; } = static action => action();

    /// <summary>给用户一条可见提示。默认丢弃。</summary>
    public static Action<string, string> Notify { get; set; } = static (_, _) => { };
}
