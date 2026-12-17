// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 「开始执行」前的会话代理闸门判据。
///
/// <para>与 <see cref="RdpSessionService.IsAgentDeployed"/> 的区别：那个只查公共启动目录的
/// 快捷方式在不在，等于把「代理副本已部署」和「登录自启已开启」压成了同一件事。
/// 这里拆成两个独立判据，缺哪一样就执行对应的那一个动作。</para>
///
/// <para>⚠️ 纯 BCL：Services 目录会被 Yomori.Agent 工程「链接 + 排除」复用编译，
/// 本文件不能出现 Microsoft.UI.Xaml / WinUI 任何类型。</para>
/// </summary>
public static class AgentStartGate
{
    public sealed class Result
    {
        /// <summary>公共副本目录里有没有代理主程序（agent / agent_b 任一槽）。</summary>
        public bool PayloadPresent { get; init; }

        /// <summary>
        /// 配置里**每条**通道的登录自启任务是否都在（P8.7 起按通道逐条核对；
        /// 没有通道列表的老配置退回「任一任务或 .lnk」）。
        /// </summary>
        public bool AutoStartEnabled { get; init; }

        public bool Ready => PayloadPresent && AutoStartEnabled;
    }

    public enum Action
    {
        None,
        Deploy,
        EnableAutoStart,
    }

    /// <summary>
    /// 判据与真实路径解耦：生产走 <see cref="EvaluateDefault"/>，冒烟用临时目录注入。
    /// 副本候选槽与 RdpSessionService.PayloadSlotDirs() 保持一致（agent / agent_b）。
    /// 只读文件系统，不写盘、不查注册表 —— 任何时候都不该因为闸门把「开始执行」掀掉。
    /// </summary>
    public static Result Evaluate(string payloadRoot, string shortcutPath, string agentExeName, string? legacyExeName = null)
        => Evaluate(
            payloadRoot,
        () => !string.IsNullOrWhiteSpace(shortcutPath) && CheckFile(shortcutPath),
            agentExeName,
            legacyExeName);

    /// <summary>
    /// 同上，但「自启在不在」由调用方注入。
    ///
    /// <para>为什么加这个重载而不是改原签名：P6 起自启的主路径变成了计划任务，
    /// 判据不是文件存在而是 `schtasks /query`；但既有冒烟有 6 处按路径调用，
    /// 改参数类型会把它们全打红。加一个重载，生产注入真判据、冒烟传常量，两边互不影响。</para>
    /// </summary>
    public static Result Evaluate(
        string payloadRoot, Func<bool> autoStartProbe, string agentExeName, string? legacyExeName = null)
    {
        var payloadPresent = false;
        if (!string.IsNullOrWhiteSpace(payloadRoot) && !string.IsNullOrWhiteSpace(agentExeName))
        {
            foreach (var slot in new[]
                     {
                         Path.Combine(payloadRoot, "agent"),
                         Path.Combine(payloadRoot, "agent_b"),
                     })
            {
                try
                {
                    // 新形态（精简代理）优先；没有随包 agent\ 时 DeployAgent 会回退成
                    // 整目录复制的旧形态（Yomori.exe），那同样是「已部署」，
                    // 闸门不能每次都把人拦下来。
                    if (CheckFile(Path.Combine(slot, agentExeName))
                        || (!string.IsNullOrWhiteSpace(legacyExeName)
                            && CheckFile(Path.Combine(slot, legacyExeName))))
                    {
                        payloadPresent = true;
                        break;
                    }
                }
                catch (Exception error)
                {
                    FailureLog.Write("agent-preflight.probe-slot", error, level: FailureLog.Level.Warning);
                }
            }
        }

        var autoStart = false;
        try
        {
            autoStart = autoStartProbe is not null && autoStartProbe();
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-preflight.probe-auto-start", error, level: FailureLog.Level.Warning);
        }

        return new Result { PayloadPresent = payloadPresent, AutoStartEnabled = autoStart };
    }

    private static bool CheckFile(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Directory) == 0; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-start-gate.check-file.f89e54e1", handledRoute: true);
            return false;
        }
    }

    public static Result EvaluateDefault() => Evaluate(
        RdpSessionService.AgentPayloadRoot,
        RdpSessionService.IsAgentDeployed,
        RdpSessionService.AgentExeName,
        RdpSessionService.LegacyAgentExeName);

    internal readonly record struct Target(string Name, string Host, string User, string TaskChannelId,
        int AgentPort, string? BridgePath, bool AllowLegacyTask);

    internal readonly record struct Check(Target Channel, bool IsLocal, string? DeploymentIssue, string? AutoStartIssue)
    {
        public bool Ready => DeploymentIssue is null && AutoStartIssue is null;
    }

    internal static Check CheckTarget(Target target)
    {
        var host = RdpTargets.Normalize(target.Host);
        var local = RdpTargets.IsLocal(host);
        var address = RdpSessionService.SplitHostPort(host).Address.Trim('[', ']');
        var remoteOption = string.Empty;
        if (!local)
        {
            if (!IPAddress.TryParse(address, out _) && Uri.CheckHostName(address) != UriHostNameType.Dns)
            {
                FailureLog.Write("agent-preflight.invalid-host", correlation: target.TaskChannelId);
                return new Check(target, false, "无法核验远程代理部署", "无法核验远程登录自启计划");
            }

            remoteOption = $" /s \"{address}\"";
        }

        var deployed = local && RdpSessionService.FindDeployedAgentExeIn(RdpSessionService.AgentPayloadRoot) is not null;
        var taskName = AgentAutoStartTask.TaskName(target.User, target.TaskChannelId);
        var task = ReadTask(taskName);
        if (task.Status != AgentAutoStartTask.TaskXmlQueryStatus.Found && target.AllowLegacyTask)
        {
            var legacyName = AgentAutoStartTask.TaskName(target.User);
            var legacy = ReadTask(legacyName);
            if (legacy.Status == AgentAutoStartTask.TaskXmlQueryStatus.Found)
            {
                task = legacy;
                taskName = legacyName;
                FailureLog.Write("agent-preflight.legacy-task-found", correlation: target.TaskChannelId,
                    code: target.AgentPort, level: FailureLog.Level.Info);
            }
            else if (task.Status == AgentAutoStartTask.TaskXmlQueryStatus.NotFound)
            {
                task = legacy;
            }
        }

        var validPath = false;
        if (task.Definition.Command is { } command)
        {
            if (local)
            {
                var root = RdpSessionService.AgentPayloadRoot;
                var isLocalSlot = string.Equals(command, Path.Combine(root, "agent", RdpSessionService.AgentExeName),
                                      StringComparison.OrdinalIgnoreCase)
                                  || string.Equals(command, Path.Combine(root, "agent_b", RdpSessionService.AgentExeName),
                                      StringComparison.OrdinalIgnoreCase);
                if (!isLocalSlot) FailureLog.Write("agent-preflight.local-path-outside-slot", correlation: target.TaskChannelId);
                validPath = isLocalSlot && RdpSessionService.IsRustAgentPayload(command, target.TaskChannelId);
            }
            else
            {
                validPath = RemotePayloadExists(address, command, target.TaskChannelId);
                deployed = validPath;
            }
        }

        (string? operation, string? issue) = (task.Status, task.Definition.Problem) switch
        {
            (AgentAutoStartTask.TaskXmlQueryStatus.NotFound, _) => ("agent-preflight.task-not-found", "未找到登录自启计划"),
            (AgentAutoStartTask.TaskXmlQueryStatus.Error, _) => (null, "无法读取登录自启计划"),
            (_, AgentAutoStartTask.LogonTaskProblem.InvalidXml) => ("agent-preflight.task-invalid-xml", "登录自启计划 XML 无效"),
            (_, AgentAutoStartTask.LogonTaskProblem.TaskDisabled) => ("agent-preflight.task-disabled", "登录自启计划已禁用"),
            (_, AgentAutoStartTask.LogonTaskProblem.LogonTriggerMissing) => ("agent-preflight.task-no-logon-trigger", "登录自启计划缺少登录触发器"),
            (_, AgentAutoStartTask.LogonTaskProblem.LogonTriggerDisabled) => ("agent-preflight.task-logon-trigger-disabled", "登录自启计划的登录触发器已禁用"),
            (_, AgentAutoStartTask.LogonTaskProblem.EndpointMismatch) => ("agent-preflight.task-endpoint-mismatch", "登录自启计划的连接参数不匹配"),
            (_, AgentAutoStartTask.LogonTaskProblem.CommandMissing) => ("agent-preflight.task-command-missing", "登录自启计划缺少启动命令"),
            _ => validPath ? (null, null) : ("agent-preflight.task-payload-unavailable", "登录自启计划未指向可用的代理副本"),
        };
        if (operation is not null)
            FailureLog.Write(operation, task.Definition.Error, target.TaskChannelId, code: target.AgentPort);
        if (!deployed)
            FailureLog.Write(local ? "agent-preflight.local-payload-missing" : "agent-preflight.remote-payload-unverified",
                correlation: target.TaskChannelId, code: target.AgentPort);

        return new Check(target, local, deployed ? null : local ? "代理未部署" : "无法确认目标机已部署代理",
            issue is null ? null : $"{issue}（{taskName}）");

        (AgentAutoStartTask.TaskXmlQueryStatus Status, AgentAutoStartTask.LogonTaskCheck Definition) ReadTask(string name)
        {
            if (local)
            {
                var localStatus = AgentAutoStartTask.QueryTaskXml(name, out var xml, out _, target.TaskChannelId, timeoutMs: 8000);
                return (localStatus, localStatus == AgentAutoStartTask.TaskXmlQueryStatus.Found
                    ? AgentAutoStartTask.ReadLogonTask(xml, target.AgentPort, RdpSessionService.AgentConnectHost)
                    : default);
            }
            var result = ProcessHelper.RunCommand("schtasks", $"/query{remoteOption} /tn \"{name}\" /xml",
                8000, preserveOutput: true, correlation: target.TaskChannelId);
            var status = AgentAutoStartTask.ClassifyTaskXmlQuery(result.Ok, result.ExitCode, result.Detail);
            if (status == AgentAutoStartTask.TaskXmlQueryStatus.Error)
                FailureLog.Write("agent-preflight.task-query", correlation: target.TaskChannelId, code: result.ExitCode);
            return (status, status == AgentAutoStartTask.TaskXmlQueryStatus.Found
                ? AgentAutoStartTask.ReadLogonTask(result.Detail, target.AgentPort,
                    local ? RdpSessionService.AgentConnectHost : null)
                : default);
        }
    }

    private static bool RemotePayloadExists(string address, string command, string channelId)
    {
        // 只读取目标机上由计划任务引用的 Yomori 代理副本。
        var parts = command.Split('\\');
        if (parts.Length < 5 || parts[0].Length != 2 || parts[0][1] != ':' || !char.IsAsciiLetter(parts[0][0])
            || Array.Exists(parts, part => part is "" or "." or ".." || part.Contains('/'))
            || !string.Equals(parts[^1], RdpSessionService.AgentExeName, StringComparison.OrdinalIgnoreCase)
            || !(parts[^2].Equals("agent", StringComparison.OrdinalIgnoreCase)
                 || parts[^2].Equals("agent_b", StringComparison.OrdinalIgnoreCase))
            || !parts[^3].Equals("Yomori", StringComparison.OrdinalIgnoreCase))
        {
            FailureLog.Write("agent-preflight.remote-path-outside-slot", correlation: channelId);
            return false;
        }

        if (address.Contains(':')) address = address.Replace(':', '-').Replace('%', 's') + ".ipv6-literal.net";
        var exe = $@"\\{address}\{parts[0][0]}${command[2..]}";
        return RdpSessionService.IsRustAgentPayload(exe, channelId);
    }

    internal static string RepairLocal(IReadOnlyList<Check> gaps)
    {
        var targets = new List<AgentAutoStartTask.AutoStartTarget>();
        Check? missingPayload = null;
        foreach (var gap in gaps)
        {
            if (!gap.IsLocal) continue;
            var target = gap.Channel;
            targets.Add(new AgentAutoStartTask.AutoStartTarget(target.User, target.AgentPort, target.TaskChannelId));
            if (gap.DeploymentIssue is not null) missingPayload ??= gap;
        }

        if (targets.Count == 0) return string.Empty;
        if (missingPayload is { } missing)
        {
            var target = missing.Channel;
            RdpSessionService.DeployAgent(out var message, target.BridgePath, target.User,
                target.AgentPort, targets);
            return message;
        }

        return RdpSessionService.RegisterAgentAutoStartForGate(targets);
    }

    /// <summary>
    /// 缺哪样做哪样：缺副本时一步到位走「部署」（部署本身会连自启项一起建好），
    /// 只缺自启时走轻量的「开启自启」，不重铺 73MB 副本。
    /// </summary>
    public static Action ChooseAction(Result gate)
    {
        if (gate is null || gate.Ready)
        {
            return Action.None;
        }

        return gate.PayloadPresent ? Action.EnableAutoStart : Action.Deploy;
    }

    /// <summary>弹窗标题（纯函数，冒烟按文字锚点断言）。</summary>
    public static string Title(Result gate) => ChooseAction(gate) switch
    {
        Action.Deploy => "需要先部署会话代理",
        Action.EnableAutoStart => "会话代理未开启登录自启",
        _ => "会话代理已就绪",
    };

    /// <summary>弹窗主按钮（纯函数）。</summary>
    public static string PrimaryText(Result gate) => ChooseAction(gate) switch
    {
        Action.Deploy => "部署会话代理",
        Action.EnableAutoStart => "开启登录自启",
        _ => "知道了",
    };

    /// <summary>弹窗正文（纯函数）。</summary>
    public static string Body(Result gate)
    {
        var head = ChooseAction(gate) switch
        {
            Action.Deploy =>
                "还没有部署会话代理。点「部署会话代理」会把程序副本铺到所有用户都能访问的公共目录，"
                + "并一次给配置里的每条通道注册登录自启任务。",
            Action.EnableAutoStart =>
                "代理程序副本已就位，但至少一条通道还没有登录自启任务。点「开启登录自启」会按当前配置的"
                + "所有通道各注册一条任务，不重铺程序副本。",
            _ => "代理已部署，且所有通道都已开启登录自启。",
        };

        return head
            + "\n\n处理完成后才会开始连接通道。"
            + "\n\n注意：代理只在目标账户登录那一刻由启动项拉起；若目标账户已经处于活跃会话，"
            + "仍可能需要先注销目标账户再重新连接，代理才会上线。";
    }
}
