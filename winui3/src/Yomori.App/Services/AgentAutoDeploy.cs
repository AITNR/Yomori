// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 安装时自动部署会话代理：安装程序把文件铺完后调 <c>Yomori.exe --deploy-agent</c>。
///
/// <para>【为什么要这一步】</para>
/// 会话代理是"目标账户登录后自己跑起来"的常驻进程，装完程序还得有人把它铺到公共目录
/// （<c>%ProgramData%\Yomori\agent</c>）并登记登录自启，远程通道才可能工作。以前这一步只存在于
/// 界面上的「部署会话代理」按钮里 —— 用户装完程序、配好通道、点「连接」，第一个报错就是
/// "代理未部署"，而那句提示并不足以让人意识到要先去点另一个按钮。安装时顺手做掉它，
/// 首次连接的成功率就从"取决于用户有没有读文档"变成"取决于装没装"。
///
/// <para>【这个入口和界面上的部署按钮是什么关系】</para>
/// 同一个部署逻辑（<see cref="RdpSessionService.AutoDeployForInstall"/>），只是去掉交互：
/// 不弹窗、不等用户确认、不参与单实例、退出码就是结论（安装器的日志里能看见）。
/// 界面上的手动部署仍然保留且必要 —— 换目标账户、改桥目录、装完才配通道，都要靠它。
///
/// <para>覆盖升级强制结束本机旧代理（包括正在执行任务的代理），确认退出后才更新副本。
/// 不根据同名进程判断，也不强制注销目标账户。</para>
/// </summary>
public static class AgentAutoDeploy
{
    /// <summary>安装器传给主程序的开关。</summary>
    public const string Switch = "--deploy-agent";

    /// <summary>部署结论写在这个文件里（追加），安装器日志只记退出码。</summary>
    public const string LogFileName = "agent_deploy.log";

    // 退出码约定。安装器的 [Code] 里按这几个值写日志，改动时两处要一起改。
    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitAgentStopFailed = 2;
    public const int ExitNotElevated = 3;
    public const int ExitChannelRequired = 4;
    public const int ExitAutoStartIncomplete = 5;

    /// <summary>命令行里有没有 <see cref="Switch"/>。</summary>
    public static bool IsInvocation(IReadOnlyList<string>? args)
    {
        if (args is null)
        {
            return false;
        }

        foreach (var argument in args)
        {
            if (string.Equals(argument, Switch, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 执行部署，返回进程退出码。**不抛异常**，也不弹任何界面 —— 任何失败都变成
    /// 退出码 + <see cref="LogFileName"/> 里的一段说明，因为调用方在安装向导里，
    /// 没人会去看对话框（且静默安装时弹窗会把安装卡住）。
    /// </summary>
    public static int Run()
    {
        var lines = new List<string>();
        int code;
        try
        {
            code = RunCore(lines);
        }
        catch (Exception ex)
        {
            lines.Add("安装期部署出错：" + ex.Message);
            code = ExitFailed;
        }
        lines.Add($"结论：{DescribeCode(code)}（退出码 {code}）");
        WriteLog(lines);
        return code;
    }

    private static int RunCore(List<string> lines)
    {
        lines.Add("账户：" + Environment.UserName);
        lines.Add("程序目录：" + AppPaths.BaseDir);

        // 安装期只读配置：不能提前生成默认 config.json（安装期不该替用户落配置），
        // 也不能为了选代理实现而覆盖一份暂时读不出来的配置。
        RdpConfig? config;
        try
        {
            config = RdpSessionService.ReadConfigFile()?.Rdp;
        }
        catch (Exception ex)
        {
            lines.Add("无法读取通道配置，本次保留原有代理副本和自启项：" + ex.Message);
            return ExitFailed;
        }
        var impl = AgentImpls.Normalize(config?.AgentImpl ?? AgentImpls.Default);
        lines.Add("代理实现：" + AgentImpls.Display(impl) + $"（agent_impl={impl}）");

        var shippedExe = Path.Combine(
            RdpSessionService.ShippedAgentDirFor(impl), RdpSessionService.AgentExeName);
        lines.Add("代理载荷：" + shippedExe);

        // 版本号是「要不要替换代理」的判据（2026-10-30）：代理端自己有版本，
        // 没动过就不该因为主程序发版而重铺一遍。Rust 载荷没有 VERSIONINFO，
        // 判据换成整文件哈希，所以这里也不该硬读版本号。
        var shippedVersion = RdpSessionService.ReadAgentExeVersion(shippedExe);
        var deployedVersion = ReadDeployedVersion();
        if (AgentImpls.IsRust(impl))
        {
            lines.Add("替换判据：整文件 SHA-256（Rust 载荷无文件版本资源）");
        }
        else
        {
            lines.Add("代理版本（随包）：" + (shippedVersion.Length > 0 ? shippedVersion : "未知（载荷缺失或无版本号）"));
            if (deployedVersion.Length > 0)
            {
                lines.Add("代理版本（已部署）：" + deployedVersion);
            }
        }

        // 写 ProgramData 与公共启动目录都要管理员。安装器本身是提权的，
        // 走到这里说不是管理员，只可能是有人手动跑了这个开关 —— 说清楚就好，别去弹 UAC。
        if (!RdpSessionService.IsElevated)
        {
            lines.Add("当前进程不是管理员，无法写入 ProgramData 与公共启动目录。");
            return ExitNotElevated;
        }

        // 不用文件桥心跳做升级闸门：即使正在执行任务，也先强停已部署的旧代理。
        var result = RdpSessionService.AutoDeployForInstall(config, out var message);
        lines.AddRange(Split(message));
        return result;
    }

    /// <summary>
    /// 已部署副本的代理版本（两个槽里谁先读出来就用谁）。都没部署或都读不到时返回空串。
    ///
    /// 只用于日志里说清「从哪个版本换到哪个版本」，<b>不参与判定</b> ——
    /// 判定统一走 <see cref="RdpSessionService.IsAgentPayloadCurrent"/>，
    /// 两套口径迟早会一个说"要更新"一个说"不用"，那种矛盾最难查。
    /// </summary>
    private static string ReadDeployedVersion()
    {
        foreach (var slot in RdpSessionService.PayloadSlotDirs())
        {
            var version = RdpSessionService.ReadAgentExeVersion(
                Path.Combine(slot, RdpSessionService.AgentExeName));
            if (version.Length > 0)
            {
                return version;
            }
        }

        return string.Empty;
    }

    private static string DescribeCode(int code) => code switch
    {
        ExitOk => "代理副本与登录自启已就绪",
        ExitAgentStopFailed => "未更新：无法确认旧代理已退出或副本仍被占用",
        ExitNotElevated => "未部署：进程没有管理员权限",
        ExitChannelRequired => "代理副本已备好，等待配置本机通道",
        ExitAutoStartIncomplete => "代理副本已备好，部分或全部登录自启未注册",
        _ => "失败",
    };

    /// <summary>把多行报文拆成若干行（日志按行写，带换行的字符串会把缩进弄乱）。</summary>
    private static IEnumerable<string> Split(string text)
    {
        foreach (var line in (text ?? string.Empty).Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length > 0)
            {
                yield return trimmed;
            }
        }
    }

    /// <summary>
    /// 追加一段日志到 <c>logs\agent_deploy.log</c>。写不进去就算了 —— 部署本身已经做完，
    /// 诊断信息丢失不该变成一个失败。
    /// </summary>
    private static void WriteLog(IReadOnlyList<string> lines)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);

            var builder = new StringBuilder();
            builder.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
                .AppendLine("] 安装时自动部署会话代理");
            foreach (var line in lines)
            {
                builder.AppendLine("  " + line);
            }

            File.AppendAllText(
                Path.Combine(AppPaths.LogDir, LogFileName),
                builder.ToString(),
                new UTF8Encoding(false));
        }
        catch
        {
            // 日志失败不影响部署结论
        }
    }
}
