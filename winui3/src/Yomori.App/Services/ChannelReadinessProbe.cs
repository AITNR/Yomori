// -*- coding: utf-8 -*-
using System;
using System.Net;
using Yomori.Models;
using Check = Yomori.Services.AgentStartGate.Check;
using Target = Yomori.Services.AgentStartGate.Target;

namespace Yomori.Services;

/// <summary>Read-only readiness and exact target admission facts. Does not deploy or connect.</summary>
internal static class ChannelReadinessProbe
{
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
        if (task.Status != AgentTaskInspection.TaskXmlQueryStatus.Found && target.AllowLegacyTask)
        {
            var legacyName = AgentAutoStartTask.TaskName(target.User);
            var legacy = ReadTask(legacyName);
            if (legacy.Status == AgentTaskInspection.TaskXmlQueryStatus.Found)
            {
                task = legacy;
                taskName = legacyName;
                FailureLog.Write("agent-preflight.legacy-task-found", correlation: target.TaskChannelId,
                    code: target.AgentPort, level: FailureLog.Level.Info);
            }
            else if (task.Status == AgentTaskInspection.TaskXmlQueryStatus.NotFound)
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
            (AgentTaskInspection.TaskXmlQueryStatus.NotFound, _) => ("agent-preflight.task-not-found", "未找到登录自启计划"),
            (AgentTaskInspection.TaskXmlQueryStatus.Error, _) => (null, "无法读取登录自启计划"),
            (_, AgentTaskInspection.LogonTaskProblem.InvalidXml) => ("agent-preflight.task-invalid-xml", "登录自启计划 XML 无效"),
            (_, AgentTaskInspection.LogonTaskProblem.TaskDisabled) => ("agent-preflight.task-disabled", "登录自启计划已禁用"),
            (_, AgentTaskInspection.LogonTaskProblem.LogonTriggerMissing) => ("agent-preflight.task-no-logon-trigger", "登录自启计划缺少登录触发器"),
            (_, AgentTaskInspection.LogonTaskProblem.LogonTriggerDisabled) => ("agent-preflight.task-logon-trigger-disabled", "登录自启计划的登录触发器已禁用"),
            (_, AgentTaskInspection.LogonTaskProblem.EndpointMismatch) => ("agent-preflight.task-endpoint-mismatch", "登录自启计划的连接参数不匹配"),
            (_, AgentTaskInspection.LogonTaskProblem.CommandMissing) => ("agent-preflight.task-command-missing", "登录自启计划缺少启动命令"),
            _ => validPath ? (null, null) : ("agent-preflight.task-payload-unavailable", "登录自启计划未指向可用的代理副本"),
        };
        if (operation is not null)
            FailureLog.Write(operation, task.Definition.Error, target.TaskChannelId, code: target.AgentPort);
        if (!deployed)
            FailureLog.Write(local ? "agent-preflight.local-payload-missing" : "agent-preflight.remote-payload-unverified",
                correlation: target.TaskChannelId, code: target.AgentPort);

        return new Check(target, local, deployed ? null : local ? "代理未部署" : "无法确认目标机已部署代理",
            issue is null ? null : $"{issue}（{taskName}）");

        (AgentTaskInspection.TaskXmlQueryStatus Status, AgentTaskInspection.LogonTaskCheck Definition) ReadTask(string name)
        {
            if (local)
            {
                var localStatus = AgentAutoStartTask.QueryTaskXml(name, out var xml, out _, target.TaskChannelId, timeoutMs: 8000);
                return (localStatus, localStatus == AgentTaskInspection.TaskXmlQueryStatus.Found
                    ? AgentTaskInspection.ReadLogonTask(xml, target.AgentPort, RdpSessionService.AgentConnectHost)
                    : default);
            }
            var result = ProcessHelper.RunCommand("schtasks", $"/query{remoteOption} /tn \"{name}\" /xml",
                8000, preserveOutput: true, correlation: target.TaskChannelId);
            var status = AgentAutoStartTask.ClassifyTaskXmlQuery(result.Ok, result.ExitCode, result.Detail);
            if (status == AgentTaskInspection.TaskXmlQueryStatus.Error)
                FailureLog.Write("agent-preflight.task-query", correlation: target.TaskChannelId, code: result.ExitCode);
            return (status, status == AgentTaskInspection.TaskXmlQueryStatus.Found
                ? AgentTaskInspection.ReadLogonTask(result.Detail, target.AgentPort,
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

    internal static RdpReadiness CheckReadiness(
        string? targetHost, string? targetUser, bool credentialSaved, string? bridgePath = null)
    {
        var host = RdpTargets.Normalize(targetHost);
        var isLocal = RdpTargets.IsLocal(host);

        var readiness = new RdpReadiness { IsLocal = isLocal };

        // 这座桥对应「目标主机 + 目标账户」这一路会话：目录按账户名派生，
        // 与目标会话里代理自己算出来的目录一致（见 RdpChannelPaths）
        var bridge = RdpBridge.For(RdpChannelPaths.Resolve(bridgePath, targetUser));

        // 本机当服务端才需要检查账户 / 远程桌面开关 / 代理；连远程主机这些都得在对方机器上确认
        if (isLocal)
        {
            RdpSessionService.DescribeEdition(readiness);
            readiness.UserExists = RdpSessionService.UserExists(targetUser);
            readiness.RemoteDesktopEnabled = RdpSessionService.IsRemoteDesktopEnabled();

            // 三层事实分开记，界面才有办法说清"下一步该干什么"：
            //   副本在不在（要重铺） / 每条通道的自启任务在不在（只补任务） / 此刻连没连上（要重登）
            readiness.AgentPayloadPresent = RdpSessionService.FindDeployedAgentExeIn(RdpSessionService.AgentPayloadRoot) is not null;
            readiness.AgentAutoStartReady = RdpSessionService.IsAgentAutoStartReady(out var autoStartMissing);
            readiness.AgentAutoStartMissing = autoStartMissing;
            readiness.AgentDeployed = readiness.AgentPayloadPresent && readiness.AgentAutoStartReady;

            // "已部署"（自启项在不在）与"在线"（会话是否建立且 20 s 内有消息）是两回事；
            // 第三层是"进程在不在"（协议 §7.4）：三者组合成四种状态，处置方式各不相同。
            readiness.AgentOnline = RdpSessionService.IsAgentOnline(bridge.TryReadStatus(), targetUser, DateTimeOffset.Now);
            if (!readiness.AgentOnline)
            {
                readiness.AgentProcessRunning = RdpSessionService.IsAgentProcessRunning();

                // R14：代理进程没了，但它当时可能正在跑任务 —— 它托管的那棵树（脚本、游戏）
                // 没有任何组件会去收。这条提醒是用户唯一的通知来源，必须说清"要手动收尾"，
                // 而不是只说"代理离线"（离线也可能是目标账户根本没登录，那种情况没残留）。
                var lastPhase = RdpSessionService.AgentLastPhaseProbe?.Invoke(targetUser) ?? string.Empty;
                if (!readiness.AgentProcessRunning && lastPhase is "running" or "stopping")
                {
                    readiness.Notes.Add(
                        "会话代理已退出，而它退出时任务还在执行：那一轮启动的脚本/游戏不会被自动结束，"
                        + "请到目标会话里手动收尾（否则下次执行可能撞上残留进程）。");
                }
            }
            else
            {
                readiness.AgentLinkSummary = RdpSessionService.AgentLinkSummaryProbe?.Invoke(targetUser) ?? string.Empty;
            }
        }
        else
        {
            // 远程目标：账户是否存在、对方有没有开远程桌面、有没有部署 Agent，本机都查不到
            readiness.UserExists = true;
            readiness.RemoteDesktopEnabled = true;
            readiness.AgentDeployed = true;
            // 远程主机的副本 / 自启都在对方机器上，本机判不了 —— 按"已就位"处理，
            // 否则预检面板会对远程通道报「尚未部署」，而那是查不到而不是没有。
            readiness.AgentPayloadPresent = true;
            readiness.AgentAutoStartReady = true;
            readiness.AgentOnline = false;
            readiness.Notes.Add($"目标 {host} 是远程主机：账户、远程桌面开关、会话代理都要在那台机器上确认好。");
            readiness.Notes.Add("对方机器也要装Yomori并部署会话代理，任务才能在那边自动跑起来。");

            // 远程主机的 Agent 读不到本机 ProgramData，必须有个双方共享的位置
            if ((bridgePath ?? string.Empty).Trim().Length == 0)
            {
                readiness.Problems.Add("远程目标需要配置「指令桥目录」：填一个两台机器都能读写的共享位置");
            }
        }

        readiness.CredentialSaved = credentialSaved && RdpSessionService.HasCredential(host, targetUser);

        if (string.IsNullOrWhiteSpace(targetUser))
        {
            readiness.Problems.Add("还没有填写目标账户");
        }
        else if (isLocal && !readiness.UserExists)
        {
            readiness.Problems.Add($"本机不存在账户「{targetUser}」");
        }

        if (isLocal && !readiness.RemoteDesktopEnabled)
        {
            readiness.Problems.Add("系统尚未开启远程桌面");
        }

        if (!readiness.CredentialSaved)
        {
            readiness.Problems.Add($"还没有保存目标账户凭据（目标：{host}）");
        }

        if (isLocal && !readiness.AgentPayloadPresent)
        {
            readiness.Problems.Add("尚未部署会话代理（目标账户登录后无法自动接管任务）");
        }
        else if (isLocal && !readiness.AgentAutoStartReady)
        {
            // 副本在、任务缺：动作是"再点一次部署"，不是"重新装"。
            // 说清缺哪几条通道 —— 只说"未开启自启"会让人以为全部都没开。
            var missing = readiness.AgentAutoStartMissing.Length > 0
                ? readiness.AgentAutoStartMissing
                : "（有通道没有对应任务）";
            readiness.Problems.Add(
                $"会话代理副本已就位，但登录自启任务缺失：{missing}（点「部署会话代理」一次补齐所有通道）");
        }
        else if (isLocal && !readiness.AgentOnline)
        {
            // 已部署但没连上：再按"进程在不在"分两种（协议 §7.4 第二 / 第三行）。
            // 这两句必须不同 —— 一句是"没起来"，一句是"起来了但连不上"，
            // 用户要做的动作完全不一样，合并显示会让排障走死路。
            readiness.Notes.Add(readiness.AgentProcessRunning
                ? "会话代理已启动但未连上（端口不通 / 密钥被拒 / 版本不匹配），详见运行日志。"
                : "会话代理未启动（目标账户未登录，或登录自启项没有生效）。");
        }
        else if (isLocal && readiness.AgentOnline && readiness.AgentLinkSummary.Length > 0)
        {
            readiness.Notes.Add($"会话代理在线：{readiness.AgentLinkSummary}");
        }

        return readiness;
    }
}
