// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// RDP 会话代理的宿主：<c>--agent</c> / <c>--rdp-agent</c> 模式下的进程入口。
///
/// <para>【代理没有 GUI，也就不需要消息泵】</para>
///
/// 这条线是分两步砍下来的，两步都记在这里，免得以后有人又"顺手"加回来：
///
/// <para>第一步（原实现）：agent 也走 <c>Application.Start</c>，加载 App.xaml 的主题资源与 XBF、
/// 造一个 XAML Window 再 <c>AppWindow.Hide()</c>，全部目的只为换一个"消息循环 + 进程别退出"。
/// 而代理的执行链（<see cref="RdpAgentRunner"/> / <see cref="ScriptRunner"/> /
/// 截图 / 关机）<b>不引用任何 XAML 类型</b> ——
/// 全项目引用 XAML 的只有 <c>RdpD3DRenderer</c>、<c>MainViewModel</c>、
/// <c>DialogHelper</c>、<c>WindowHelper</c>，一个都不在这条链上。
/// WinUI 3 空载常驻内存几十 MB（实测每个空闲代理 Private ≈ 105MB / WS ≈ 155MB，2026-10-05），
/// 代理又是「每个目标账户一个、全天常驻」—— 三个账户就是三份白付的钱。</para>
///
/// <para>第二步（本版）：第一步之后改用 <c>Microsoft.UI.Dispatching.DispatcherQueueController</c>
/// 建消息泵，本意是"只维持进程存活、不碰 XAML"。但实测<b>每个真实代理都建不起来</b>：
/// <c>CreateOnCurrentThread()</c> 一律抛 <c>COMException 0x80040111</c>
/// （CLASS_E_CLASSNOTAVAILABLE，代理进程没有 WinAppSDK 的激活上下文），
/// 于是每次都落到"主线程同步等循环"的兜底分支。也就是说：</para>
/// <list type="bullet">
///   <item>那个消息泵在生产的每一次启动里<b>从来没有建成过</b>，
///         <c>startup_error.log</c> 里躺着 20+ 条同样的 0x80040111；</item>
///   <item>但它每次都要先把 WinRT 投影那套 DLL 加载进来才失败 ——
///         实测代理因此额外加载 <c>Microsoft.Windows.SDK.NET.dll</c>（24MB）、
///         <c>Microsoft.WinUI.dll</c>（7MB）、<c>Microsoft.WindowsAppRuntime.dll</c>、
///         <c>CoreMessaging.dll</c> 等一批只有 GUI 才用得着的东西。</item>
/// </list>
///
/// <para>代理是纯后台进程：不开窗、不收窗口消息、不碰 XAML/WinRT。
/// 维持进程存活只需要主线程阻塞在一个等待上，所以这里<b>直接同步等循环</b>，
/// 一个 WinRT 类型都不碰。退出只有两条路：循环自己结束，或 <see cref="ExitAgent"/>
/// 里的 <c>Environment.Exit</c>。</para>
///
/// <para>2026-11-30 起通讯改为 TCP：主控监听、代理回连，指令与停止都是即时消息。
/// 原来的 1 秒查指令 / 5 秒心跳 / 500 毫秒独立停止线程全部退休。</para>
/// </summary>
public static class AgentHost
{
    /// <summary>Agent 登录后等待桌面环境就绪的时间（秒）。</summary>
    private const int AgentStartupDelaySeconds = 5;

    /// <summary>
    /// 取指令前的等待上限（秒）。
    /// TCP 下指令是即时消息，不再按 1 秒轮询；保留这个上限只为让"长期无指令"
    /// 的等待可被取消，避免连接断了以后线程永远卡在读取上。
    /// </summary>
    private const int AgentPollIntervalSeconds = 1;

    /// <summary>连续重连失败多少次就写一次明确日志，避免刷屏。</summary>
    private const int AgentBridgeFailureLimit = 30;

    /// <summary>当前正在执行的任务，供 stop 消息直接调用。</summary>
    private static RdpAgentRunner? _currentRunner;

    /// <summary>
    /// 启动代理进程。<b>阻塞</b>到进程退出为止，调用方（<c>Program.Main</c>）拿到控制权时进程已结束。
    /// </summary>
    public static int Run(IReadOnlyList<string> args)
    {
        // 多账户共用同一份代理副本，日志/统计必须按账户分家（见 AppPaths.AgentMode 说明）。
        // 必须在任何 FileLogger / RuntimeStatsManager 构造之前置位。
        AppPaths.AgentMode = true;

        var endpoint = RdpTargets.ExtractConnectEndpoint(args);
        if (endpoint is null)
        {
            // 不允许退化成"无连接也能跑"：那会让部署错误表现为"代理在跑但什么都没发生"。
            AppPaths.WriteStartupError(new InvalidOperationException(
                "会话代理缺少 --connect:host:port 参数（应由主控端注册计划任务时写入）。"));
            ExitAgent();
            return 0;
        }

        var log = LogLine;
        var slug = RdpChannelPaths.Slug(Environment.UserName);
        var keyPath = Path.Combine(RdpChannelPaths.AgentBridgeDir(Environment.UserName), "agent.key");
        var integrity = Environment.IsPrivilegedProcess ? "high" : "medium";

        var client = new AgentSessionClient(
            endpoint.Value.Host,
            endpoint.Value.Port,
            keyPath,
            slug,
            Environment.UserName,
            AgentVersionInfo.Current,
            "dotnet",
            integrity,
            log);

        var transport = new AgentSessionTransport(client);

        log($"代理启动：账户 {Environment.UserName}，完整性 {integrity}，主控 {endpoint.Value.Host}:{endpoint.Value.Port}。");

        client.Start();

        // 代理循环跑在工作线程：它全程 await，从不碰 UI 线程，也不需要任何窗口或消息泵。
        var loop = Task.Run(() => RunAgentLoopAsync(client, transport));

        // 主线程就是"让进程活着"的那根钉子：同步等循环结束。
        WaitLoop(loop);
        return 0;
    }

    /// <summary>
    /// 常驻主循环：收指令 → 执行 → 回到等待。
    ///
    /// 关键约束：
    ///   1. "没有指令"进入等待，不再退出（旧实现读不到就 ExitAgent，正是事故根因）。
    ///   2. 停止消息由独立循环消费，任务卡住时仍能在半秒内响应。
    ///   3. 读 socket 的线程不参与任务执行 —— 见 <see cref="AgentSessionClient"/>。
    /// </summary>
    private static async Task RunAgentLoopAsync(AgentSessionClient client, AgentSessionTransport transport)
    {
        try
        {
            // 刚登录时桌面环境可能还没就绪，等一下再开工，避免脚本启动失败
            await Task.Delay(TimeSpan.FromSeconds(AgentStartupDelaySeconds)).ConfigureAwait(false);

            var stopLoop = Task.Run(async () =>
            {
                await foreach (var stop in client.Stops.ReadAllAsync().ConfigureAwait(false))
                {
                    var runner = _currentRunner;
                    if (runner is not null) runner.RequestStop(stop.Emergency);
                }
            });

            while (true)
            {
                var command = await client.Commands.ReadAsync().ConfigureAwait(false);
                transport.ResetForCommand(command.Id, Environment.UserName);

                var runner = new RdpAgentRunner(ToCommand(command), transport);
                _currentRunner = runner;
                client.SendAck(command.Id, true);

                try
                {
                    await runner.RunAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    _currentRunner = null;
                }

                // 常驻代理执行完必须回到等待状态继续待命，而不是退出。
                // 空闲状态由主控端在会话建立后收到 status 时自行显示（文案：代理在线，等待指令）。
            }
        }
        catch (Exception ex)
        {
            AppPaths.WriteStartupError(ex);
            ExitAgent();
        }
    }

    private static RdpCommand ToCommand(CommandFrame frame) => new()
    {
        Id = frame.Id,
        CreatedAt = frame.CreatedAt,
        ControllerUser = frame.ControllerUser,
        Tasks = frame.Tasks,
        ShutdownAfterDone = frame.ShutdownAfterDone,
        ShutdownDelaySeconds = frame.ShutdownDelaySeconds,
        EnableTimeoutScreenshot = frame.EnableTimeoutScreenshot,
        PreWaitDoneForOrder = frame.PreWaitDoneForOrder,
        NotifyOnTaskDone = frame.NotifyOnTaskDone,
        NotifyOnAllDone = frame.NotifyOnAllDone,
    };

    private static void LogLine(string line)
    {
        try
        {
            var logger = new FileLogger(AppPaths.LogDir);
            logger.Log(line);
        }
        catch
        {
            // 目标账户可能没有日志目录写权限，忽略
        }
    }

    /// <summary>
    /// 主线程阻塞等待常驻循环。代理既没有窗口也没有消息泵，
    /// "进程别退出"靠的就是这里 —— 直到循环返回才离开。
    /// </summary>
    private static void WaitLoop(Task loop)
    {
        try
        {
            loop.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AppPaths.WriteStartupError(ex);
            ExitAgent();
        }
    }

    private static void ExitAgent()
    {
        try
        {
            Environment.Exit(0);
        }
        catch
        {
            // 忽略
        }
    }
}
