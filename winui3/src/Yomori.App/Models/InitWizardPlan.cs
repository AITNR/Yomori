// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;

namespace Yomori.Models;

/// <summary>
/// 首次启动初始化向导的<b>纯数据</b>：步骤 id、文案锚点、重试次数。
///
/// <para>纪律：本文件不得引用任何 <c>Microsoft.UI.Xaml</c> 类型 —— 冒烟工程直接链入本文件
/// 跑形状与文案断言，一引进 WinUI 就链不上。</para>
/// <para>文案改了要同步改冒烟里的锚点，按既有约定「换锚点、不删判据」。</para>
/// </summary>
public static class InitWizardPlan
{
    // ---- 步骤 id（顺序即 §1 状态机的顺序）----
    public const string WelcomeId = "welcome";
    public const string RdpConfirmId = "rdp-confirm";
    public const string DetectId = "detect";
    public const string IniId = "ini";
    public const string DoneId = "done";

    public static readonly IReadOnlyList<string> StepIds = new[]
    {
        WelcomeId, RdpConfirmId, DetectId, IniId, DoneId,
    };

    // ---- 重试参数（用户确认：首次 + 3 次重试 = 最多 4 次解锁）----
    /// <summary>含首次在内的 <c>UnlockAsync</c> 最大调用次数。</summary>
    public const int MaxUnlockAttempts = 4;

    /// <summary>首次之后的额外重试次数。</summary>
    public const int MaxRetries = 3;

    /// <summary>两轮解锁之间的等待。</summary>
    public const int RetryDelayMs = 1500;

    // ---- 文案锚点（冒烟按这些字符串断言）----
    public const string WelcomeTitle = "欢迎使用 Yomori";
    public const string WelcomeBody =
        "Yomori 只负责把已有脚本按预设顺序稳定地跑完，不提供任何游戏内自动化逻辑。";

    public const string RdpConfirmTitle = "确认本机远程桌面更改";
    public const string RdpConfirmNotice =
        "启用随包组件可能修改本机远程桌面配置并重启服务，当前远程会话可能断开。";
    public const string RdpConfirmSwitchText = "我同意在本机启用远程桌面组件";
    public const string RdpConfirmSwitchHelp =
        "只有缺少当前 Windows 构建的配置时才联网同步 INI。";
    public const string RdpConfirmNextText = "下一步";

    public const string DetectTitle = "正在初始化";

    public const string IniStepTitle = "补充 INI 配置";
    public const string GetIniText = "获取 ini";
    public const string GetIniUrl = "https://github.com/stascorp/rdpwrap/issues";
    public const string IniVersionLabel = "当前 termsrv.dll 版本：";
    public const string IniPlaceholder = "粘贴 [10.0.xxxx.xxxx] 补丁段及其下面的键值行";
    public const string IniSubmitText = "提交并继续";

    public const string DoneTitle = "初始化完成";
    public const string DoneBody =
        "你可以到「通道管理」添加通道，到「任务执行」编排任务。";

    public const string RetryingPrefix = "未完成，正在重试（第 ";
    public const string RetryingSuffix = " 次）";
    public const string FailureTitle = "初始化未完成";
    public const string RetryInitText = "重试初始化";
    public const string CloseHint =
        "关闭窗口将退出程序，下次启动会重新初始化。";
}
