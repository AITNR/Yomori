// -*- coding: utf-8 -*-
// 代理的登录自启计划任务（P6）：注册 / 查询 / 删除三个原语，加上纯函数的 XML 生成。
//
// 为什么不是快捷方式：`.lnk` 由 Explorer 在登录时拉起，拿到的就是目标账户自己的令牌 ——
// 账户是管理员也**不会**提权（UAC 不参与），而 requireAdministrator 的目标程序
// 从那里既起不来（WinError 740）、起来了也注入不进去（UIPI 静默丢弃）。
// 计划任务用 `<RunLevel>HighestAvailable</RunLevel>` 让任务计划服务直接用已提升的
// 令牌 CreateProcessAsUser，**不经过 AppInfo 的同意流程**，所以不弹 UAC。
//
// 分工：XML 生成是纯函数（冒烟逐条断言文本 + XDocument.Parse 复核），
// 系统调用只有 schtasks 三条命令，全部走 ProcessHelper.RunHidden（异步读管道，
// 不自己拼 Process.Start 再 WaitForExit —— 那是本项目点名过的死锁写法）。
//
// ⚠️ 本文件会被 Yomori.Agent 工程「链接 + 排除」带进去编译（因为 RdpSessionService
// 引用了它），但代理运行期**一次都不会调用**：注册任务只发生在主控端部署时。
// 没能排除掉是因为引用点在 RdpSessionService 里，而那个文件本来就在代理的编译范围中。

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Yomori.Services;

public static class AgentAutoStartTask
{
    /// <summary>任务名前缀。卸载时按它枚举，所以**不能**放进子目录（名称里有反斜杠就没法按前缀匹配）。</summary>
    internal const string TaskPrefix = "YomoriAgent_";

    /// <summary>
    /// 一条登录自启的目标：哪个账户、连哪一路端口、对应配置里的哪条通道。
    ///
    /// <para>为什么要按通道分开：代理的一个进程只连一路端口（`--connect:host:port`），
    /// 而每条通道各有自己的 <c>agent_port</c>（<see cref="RdpConfig"/> 一次性分配、互不重复）。
    /// 一条任务只承载一个进程，于是"多通道"必然是"多条任务"。</para>
    /// </summary>
    public readonly record struct AutoStartTarget(string User, int AgentPort, string ChannelId);

    /// <summary>
    /// 任务名：`YomoriAgent_&lt;账户名&gt;`（单参重载 = 迁移前的单通道形状）。
    ///
    /// <para>三条纪律：① 去掉 `机器名\` / `域\` 前缀与 UPN 的 `@域` 后缀，否则任务名里会出现反斜杠，
    /// 既不能按前缀枚举，`schtasks` 也会把它当成路径；② 只留 `[A-Za-z0-9_-]`，
    /// 因为卸载时要解析 `schtasks /query /fo csv` 的输出，非 ASCII 账户名在 OEM 编码里
    /// 会变成问号；③ 一旦改写过（含非 ASCII），追加一个稳定短哈希 ——
    /// 否则「张三」「李四」会被归一成同一个 `_______`，两个账户抢同一个任务。</para>
    /// </summary>
    public static string TaskName(string? user) => TaskName(user, null);

    /// <summary>
    /// 带通道后缀的任务名：`YomoriAgent_&lt;账户名&gt;_&lt;通道 id&gt;`。
    ///
    /// <para>后缀取通道的 <see cref="RdpChannel.Id"/>（8 位十六进制），不用通道显示名：
    /// 名字里带空格/中文会让 `schtasks /tn` 的引号与 CSV 解析都变得脆弱，
    /// 而 id 在配置里唯一且 ASCII。<paramref name="channelId"/> 为空时退回单通道形状，
    /// 那是给"配置里根本没有通道列表"的老用户用的。</para>
    /// </summary>
    public static string TaskName(string? user, string? channelId)
    {
        var account = SplitAccount(user);

        var builder = new StringBuilder(account.Length);
        var rewritten = false;
        foreach (var ch in account)
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-')
            {
                builder.Append(ch);
            }
            else
            {
                builder.Append('_');
                rewritten = true;
            }
        }

        var name = builder.ToString();
        if (name.Length == 0)
        {
            name = "default";
        }

        if (rewritten)
        {
            name = $"{name}_{StableHash(account)}";
        }

        var suffix = SanitizeChannelId(channelId);
        return suffix.Length == 0 ? TaskPrefix + name : $"{TaskPrefix}{name}_{suffix}";
    }

    private static readonly Regex OwnerTagPattern =
        new(@"\[owner:([a-f0-9]{8,32})\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 为当前 <c>config.json</c> 路径生成稳定短归属标签，写入任务 XML 的 <c>&lt;Description&gt;</c>。
    /// 清理废弃任务时只删除明确带有当前配置归属标签的任务，避免误删同机另一套 Yomori 安装
    /// （即便共用同一 Windows 账户）或归属不明的旧版任务。
    /// </summary>
    internal static string OwnerTagForConfigPath(string? configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            return string.Empty;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(configPath).Trim().ToLowerInvariant();
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-autostart.normalize-owner", error,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            normalized = configPath.Trim().ToLowerInvariant();
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    internal static string? TryReadOwnerTag(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        try
        {
            var root = XDocument.Parse(xml.TrimStart('\uFEFF')).Root;
            if (root is null)
            {
                return null;
            }

            var ns = root.Name.Namespace;
            var description = root.Element(ns + "RegistrationInfo")?.Element(ns + "Description")?.Value;
            if (string.IsNullOrWhiteSpace(description))
            {
                return null;
            }

            var match = OwnerTagPattern.Match(description);
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
        }
        catch (System.Xml.XmlException error)
        {
            FailureLog.Write("agent-autostart.parse-owner-xml", error,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return null;
        }
    }

    /// <summary>仅当任务 XML 明确记录了与 <paramref name="expectedOwnerTag"/> 一致的归属标记时返回 true。</summary>
    internal static bool IsOwnedByConfig(string? xml, string? expectedOwnerTag)
    {
        if (string.IsNullOrWhiteSpace(expectedOwnerTag))
        {
            return false;
        }

        var actual = TryReadOwnerTag(xml);
        return !string.IsNullOrWhiteSpace(actual)
            && string.Equals(actual, expectedOwnerTag.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断已存在的同名任务是否明确归属于另一份 Yomori 配置。
    /// 无归属标记（升级前旧任务）或归属标记一致返回 false，允许原位更新；
    /// 明确携带不同 <c>[owner:&lt;tag&gt;]</c> 时返回 true，阻止跨配置覆盖。
    /// </summary>
    internal static bool HasConflictingOwner(string? existingXml, string? expectedOwnerTag, out string? existingOwner)
    {
        existingOwner = TryReadOwnerTag(existingXml);
        if (string.IsNullOrWhiteSpace(existingOwner) || string.IsNullOrWhiteSpace(expectedOwnerTag))
        {
            return false;
        }

        return !string.Equals(existingOwner, expectedOwnerTag.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>通道 id 只留 `[A-Za-z0-9_-]`，最长 16；非法/空时返回空串（= 不带后缀）。</summary>
    private static string SanitizeChannelId(string? channelId)
    {
        var text = (channelId ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-')
            {
                builder.Append(ch);
                if (builder.Length >= 16)
                {
                    break;
                }
            }
        }

        return builder.ToString();
    }

    /// <summary>计划任务里要写的账户全名（`机器名\账户`）。已经带前缀的原样返回。</summary>
    public static string QualifiedUser(string? user)
    {
        var text = (user ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            text = Environment.UserName;
        }

        return text.Contains('\\') ? text : $"{Environment.MachineName}\\{text}";
    }

    /// <summary>
    /// 生成任务 XML（计划书 §3.1 的原文）。UTF-16 头是给 `schtasks /xml` 看的：
    /// 它按 Unicode 读文件，给 UTF-8 会解析失败或把中文路径读成乱码。
    /// </summary>
    /// <param name="user">目标账户；可以为空（取当前账户）。</param>
    /// <param name="exe">代理主程序绝对路径。</param>
    /// <param name="arguments">启动参数，通常是 `--agent --connect:127.0.0.1:&lt;port&gt;`。</param>
    /// <param name="workDir">工作目录。不设时进程的工作目录是 System32，代理里的相对路径全错。</param>
    /// <param name="channelId">通道 id；给了就写成「每通道一条任务」的形状。</param>
    public static string BuildXml(
        string? user, string exe, string arguments, string workDir, string? channelId = null, string? ownerTag = null)
    {
        var account = Escape(QualifiedUser(user));
        var name = Escape(TaskName(user, channelId));
        var command = Escape(exe);
        var args = Escape(arguments);
        var directory = Escape(workDir);
        var sanitizedOwner = SanitizeOwnerTag(ownerTag);
        var description = sanitizedOwner.Length == 0
            ? "Yomori 会话执行代理（登录自启，最高权限）"
            : $"Yomori 会话执行代理（登录自启，最高权限） [owner:{sanitizedOwner}]";

        // 每个非默认值都对应一个坑，改动前先看计划书 §3.2：
        //   ExecutionTimeLimit=PT0S —— 默认 72 小时，到点任务计划会直接杀掉常驻代理；
        //   DisallowStartIfOnBatteries / StopIfGoingOnBatteries=false —— 默认 true，
        //     笔记本在电池上根本不启动（最典型的"别人机器上就是不行"）；
        //   StopOnIdleEnd=false —— 默认 true，机器一忙就把代理停掉；
        //   MultipleInstancesPolicy=IgnoreNew —— 防双代理抢同一路通道。
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>{description}</Description>
                <URI>\{name}</URI>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{account}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{account}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <Arguments>{args}</Arguments>
                  <WorkingDirectory>{directory}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    /// <summary>注册（覆盖）。写临时 XML → `schtasks /create /f` → 删临时文件。</summary>
    public static bool TryRegister(
        string? user, string exe, string arguments, string workDir, out string error)
        => TryRegister(user, exe, arguments, workDir, null, out error);

    /// <summary>同上，按通道注册（任务名带通道后缀）。</summary>
    public static bool TryRegister(
        string? user, string exe, string arguments, string workDir, string? channelId, out string error)
        => TryRegister(user, exe, arguments, workDir, channelId, null, out error);

    /// <summary>同上，按通道注册并写入当前配置的归属标记。</summary>
    internal static bool TryRegister(
        string? user, string exe, string arguments, string workDir, string? channelId, string? ownerTag, out string error)
    {
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            FailureLog.Write("agent-autostart.register-payload-unavailable", correlation: channelId);
            error = $"找不到代理主程序，未注册登录自启任务：{exe}";
            return false;
        }

        var name = TaskName(user, channelId);
        if (!string.IsNullOrWhiteSpace(ownerTag))
        {
            var queryStatus = QueryTaskXml(name, out var existingXml, out var queryError, channelId);
            if (queryStatus == TaskXmlQueryStatus.Error)
            {
                FailureLog.Write("agent-autostart.owner-unverified", correlation: channelId);
                error = $"无法确认同名自启任务 {name} 的归属（已中止注册以避免误覆盖）：{queryError}";
                return false;
            }

            if (queryStatus == TaskXmlQueryStatus.Found
                && HasConflictingOwner(existingXml, ownerTag, out var existingOwner))
            {
                FailureLog.Write("agent-autostart.owner-conflict", correlation: channelId);
                error = $"同名自启任务 {name} 归属于另一份 Yomori 配置（owner={existingOwner}），拒绝覆盖";
                return false;
            }
        }

        var tempDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Yomori", "tmp");
        string? xmlPath = null;

        try
        {
            Directory.CreateDirectory(tempDir);
            xmlPath = Path.Combine(tempDir, name + ".xml");
            // Encoding.Unicode = 带 BOM 的 UTF-16 LE，这是 schtasks 唯一稳定接受的形态
            File.WriteAllText(xmlPath, BuildXml(user, exe, arguments, workDir, channelId, ownerTag), Encoding.Unicode);

            var result = ProcessHelper.RunCommand(
                "schtasks", $"/create /tn \"{name}\" /xml \"{xmlPath}\" /f", 20000, correlation: channelId);
            if (result.Ok)
            {
                InvalidateCache();
                return true;
            }

            // 原文照抄：GPO 禁用 HighestAvailable、账户无权限、XML 被拒，原因全在这一行里，
            // 吞掉它就又变成"部署失败但不知道为什么"。
            FailureLog.Write("agent-autostart.register", correlation: channelId, code: result.ExitCode);
            error = $"schtasks /create 失败（退出码 {result.ExitCode}）：{result.Detail}";
            return false;
        }
        catch (Exception ex)
        {
            FailureLog.Write("agent-autostart.build-task", ex, channelId);
            error = $"写入任务定义失败：{ex.Message}";
            return false;
        }
        finally
        {
            if (xmlPath is not null)
            {
                try { File.Delete(xmlPath); }
                catch (Exception ex) { FailureLog.Write("agent-autostart.delete-task-xml", ex, channelId); }
            }
        }
    }

    /// <summary>
    /// 任务是否**真的**存在。`schtasks /create` 的返回码与"任务建成了"不等价
    /// （与 `TerminateProcess` 五步不信返回值同一条纪律），所以部署后必须再查一次。
    /// </summary>
    public static bool TryQuery(string? user) => TryQuery(user, null);

    /// <summary>同上，按通道查（任务名带通道后缀）。</summary>
    public static bool TryQuery(string? user, string? channelId)
    {
        var name = TaskName(user, channelId);
        var result = ProcessHelper.RunCommand("schtasks", $"/query /tn \"{name}\"", 15000, correlation: channelId);
        return result.Ok;
    }

    /// <summary>
    /// 按通道名立即触发已注册的登录自启计划任务（<c>schtasks /run</c>）。
    ///
    /// <para>任务 XML 使用 <c>LogonType=InteractiveToken</c>、<c>AllowStartOnDemand=true</c> 与
    /// <c>MultipleInstancesPolicy=IgnoreNew</c>：当目标账户已有已登录会话（例如升级覆盖安装杀掉旧代理后，
    /// 或先登录后再点部署），调用此方法可直接把代理拉进既有副会话，无需注销重登；若代理已在运行，
    /// 任务计划与代理端单实例互斥锁会安全去重。</para>
    /// </summary>
    public static bool TryRun(string? user, string? channelId, out string error)
    {
        error = string.Empty;
        var name = TaskName(user, channelId);
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "任务名为空";
            return false;
        }

        var result = ProcessHelper.RunCommand("schtasks", $"/run /tn \"\\{name}\"", 10000, correlation: channelId);
        if (result.Ok)
        {
            return true;
        }

        FailureLog.Write("agent-autostart.run-task", correlation: channelId, code: result.ExitCode);
        error = string.IsNullOrWhiteSpace(result.Detail)
            ? $"schtasks /run 失败（退出码 {result.ExitCode}）"
            : $"schtasks /run 失败（退出码 {result.ExitCode}）：{result.Detail}";
        return false;
    }

    internal static bool IsMissingTaskError(string? detail) => IsTaskNotFoundDetail(detail);

    internal enum TaskXmlQueryStatus
    {
        Found,
        NotFound,
        Error,
    }

    internal static TaskXmlQueryStatus ClassifyTaskXmlQuery(bool ok, int exitCode, string? detail)
    {
        if (ok)
        {
            return string.IsNullOrWhiteSpace(detail) ? TaskXmlQueryStatus.Error : TaskXmlQueryStatus.Found;
        }

        if (exitCode == 1 && IsTaskNotFoundDetail(detail))
        {
            return TaskXmlQueryStatus.NotFound;
        }

        return TaskXmlQueryStatus.Error;
    }

    private static bool IsTaskNotFoundDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return false;
        }

        return detail.Contains("cannot find the file", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("cannot find the path", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("找不到指定的文件", StringComparison.Ordinal)
            || detail.Contains("找不到指定的路径", StringComparison.Ordinal)
            || detail.Contains("找不到指定的檔案", StringComparison.Ordinal)
            || detail.Contains("找不到指定的路徑", StringComparison.Ordinal)
            || detail.Contains("不存在", StringComparison.Ordinal)
            || detail.Contains("0x80070002", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("0x80070003", StringComparison.OrdinalIgnoreCase);
    }

    internal readonly record struct TaskXmlQueryResult(TaskXmlQueryStatus Status, string Xml = "", string Error = "");

    private const string TaskXmlNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const int ExactTaskMissing = unchecked((int)0x80070002);
    private static int s_schedulerReadInFlight;

    private static bool IsLocalRootAgentTask(string? name) =>
        name is { Length: > 0 and <= 240 } &&
        name.StartsWith(TaskPrefix, StringComparison.OrdinalIgnoreCase) &&
        name.Length > TaskPrefix.Length &&
        name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    /// <summary>
    /// 本机归属预检。schtasks 的退出码 1 不能区分缺失、权限不足或其它错误，且错误文本可能被 OEM 编码损坏。
    /// 对于无法解释的退出码 1，只相信 Windows 对同一根目录任务的结构化读取；该回退不改变任何任务。
    /// </summary>
    internal static TaskXmlQueryStatus QueryTaskXml(string taskName, out string xml, out string error,
        string? correlation = null, int timeoutMs = 15000)
    {
        if (!IsLocalRootAgentTask(taskName))
        {
            xml = string.Empty;
            error = "本机自启任务名无效";
            return TaskXmlQueryStatus.Error;
        }

        var result = ProcessHelper.RunCommand("schtasks", $"/query /tn \"{taskName}\" /xml", timeoutMs,
            preserveOutput: true, correlation: correlation);
        var state = ResolveLocalTaskXmlQuery(taskName, result, ReadLocalTaskXml);
        if (state.Status == TaskXmlQueryStatus.Error)
            FailureLog.Write("agent-autostart.query-task-xml", correlation: correlation, code: result.ExitCode);
        xml = state.Xml;
        error = state.Error;
        return state.Status;
    }

    internal static TaskXmlQueryResult ResolveLocalTaskXmlQuery(string taskName,
        (bool Ok, int ExitCode, string Detail) process, Func<string, TaskXmlQueryResult> readScheduler)
    {
        if (!IsLocalRootAgentTask(taskName))
            return new(TaskXmlQueryStatus.Error, Error: "本机自启任务名无效");

        var status = ClassifyTaskXmlQuery(process.Ok, process.ExitCode, process.Detail);
        if (status == TaskXmlQueryStatus.Found)
            return ValidateTaskXml(process.Detail);
        if (status == TaskXmlQueryStatus.NotFound)
            return new(TaskXmlQueryStatus.NotFound);

        var explicitDenial = process.Detail?.Contains("0x80070005", StringComparison.OrdinalIgnoreCase) == true
            || process.Detail?.Contains("access is denied", StringComparison.OrdinalIgnoreCase) == true
            || process.Detail?.Contains("拒绝访问", StringComparison.Ordinal) == true
            || process.Detail?.Contains("拒絕存取", StringComparison.Ordinal) == true;
        if (!process.Ok && process.ExitCode == 1 && !explicitDenial)
        {
            var fallback = readScheduler(taskName);
            // Keep caller behavior fail-closed for an empty or malformed successful reply.
            if (fallback.Status == TaskXmlQueryStatus.Found) return ValidateTaskXml(fallback.Xml);
            if (fallback.Status == TaskXmlQueryStatus.NotFound) return new(TaskXmlQueryStatus.NotFound);
            return new(TaskXmlQueryStatus.Error, Error: $"schtasks /query /xml 无法核验，任务计划服务复核失败：{fallback.Error}");
        }

        return new(TaskXmlQueryStatus.Error, Error: string.IsNullOrWhiteSpace(process.Detail)
            ? $"schtasks /query /xml 返回异常（退出码 {process.ExitCode}，输出为空）"
            : $"schtasks /query /xml 失败（退出码 {process.ExitCode}）：{process.Detail}");
    }

    private static TaskXmlQueryResult ValidateTaskXml(string? xml)
    {
        if (!string.IsNullOrWhiteSpace(xml))
        {
            try
            {
                var root = XDocument.Parse(xml.Trim().TrimStart('\uFEFF')).Root;
                if (root?.Name == XName.Get("Task", TaskXmlNamespace))
                    return new(TaskXmlQueryStatus.Found, xml);
            }
            catch (System.Xml.XmlException error)
            {
                FailureLog.Write("agent-autostart.validate-task-xml", code: error.HResult,
                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            }
        }

        return new(TaskXmlQueryStatus.Error, Error: "登录自启任务返回的 XML 无效");
    }

    internal static TaskXmlQueryResult ReadLocalTaskXml(string taskName)
    {
        if (!OperatingSystem.IsWindows() || !IsLocalRootAgentTask(taskName))
            return new(TaskXmlQueryStatus.Error, Error: "仅支持读取 Windows 本机根目录的代理自启任务");
        // A watchdog cannot cancel a hung scheduler RPC. Keep one in-flight worker so
        // rapid repeated preflights cannot accumulate abandoned calls.
        if (Interlocked.Exchange(ref s_schedulerReadInFlight, 1) != 0)
            return new(TaskXmlQueryStatus.Error, Error: "上一次任务计划服务的读取尚未返回");

        var operation = Task.Run(() =>
        {
            try { return ReadTaskService(taskName); }
            finally { Volatile.Write(ref s_schedulerReadInFlight, 0); }
        });
        return operation.Wait(TimeSpan.FromSeconds(5)) ? operation.GetAwaiter().GetResult()
            : new(TaskXmlQueryStatus.Error, Error: "读取任务计划服务超时");
    }

    // For the scoped MCP installation: create only, never replace an existing task if
    // another process wins the check/create race. No password, and never trigger a run here.
    internal static bool TryCreateProductTask(AutoStartTarget target, string exe, string arguments, string owner)
    {
        object? service = null, folder = null, task = null;
        try
        {
            var name = TaskName(target.User, target.ChannelId);
            if (!OperatingSystem.IsWindows() || !IsLocalRootAgentTask(name)) return false;
            var cls = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
            service = Activator.CreateInstance(cls)!;
            ((dynamic)service).Connect();
            folder = ((dynamic)service).GetFolder(@"\");
            var xml = BuildXml(target.User, exe, arguments, Path.GetDirectoryName(exe)!, target.ChannelId, owner)
                .Replace("<RunLevel>HighestAvailable</RunLevel>", "<RunLevel>LeastPrivilege</RunLevel>", StringComparison.Ordinal);
            // Microsoft Task Scheduler: TASK_CREATE | TASK_IGNORE_REGISTRATION_TRIGGERS,
            // TASK_LOGON_INTERACTIVE_TOKEN. The API enforces caller permissions.
            task = ((dynamic)folder).RegisterTask(name, xml, 0x22, QualifiedUser(target.User), null, 3, null);
            InvalidateCache();
            return task is not null;
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-autostart.create-product-scope", code: error.HResult, correlation: target.ChannelId,
                level: FailureLog.Level.Warning, localOnly: true);
            return false;
        }
        finally
        {
            Release(task);
            Release(folder);
            Release(service);
        }

        static void Release(object? value)
        {
            if (value is not null && Marshal.IsComObject(value))
            {
                try { Marshal.FinalReleaseComObject(value); }
                catch (Exception error) { FailureLog.Write("agent-autostart.release-product-task", code: error.HResult, localOnly: true); }
            }
        }
    }

    private static TaskXmlQueryResult ReadTaskService(string taskName)
    {
        object? service = null, folder = null, task = null;
        try
        {
            var cls = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
            service = Activator.CreateInstance(cls)!;
            ((dynamic)service).Connect();
            folder = ((dynamic)service).GetFolder(@"\");
            try { task = ((dynamic)folder).GetTask(taskName); }
            // The same HRESULT from activation, Connect, GetFolder or reading Xml
            // says nothing about whether the requested task exists.
            catch (Exception error) when (error.HResult == ExactTaskMissing)
            {
                return new(TaskXmlQueryStatus.NotFound);
            }

            return ValidateTaskXml((string?)((dynamic)task).Xml);
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-autostart.read-task-service", code: error.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return new(TaskXmlQueryStatus.Error, Error: $"{error.GetType().Name} (0x{error.HResult:X8})");
        }
        finally
        {
            Release(task);
            Release(folder);
            Release(service);
        }

        static void Release(object? value)
        {
            if (value is not null && Marshal.IsComObject(value))
            {
                try { Marshal.FinalReleaseComObject(value); }
                catch (Exception error) { FailureLog.Write("agent-autostart.release-task-service", error); }
            }
        }
    }

    /// <summary>按完整任务名读取 XML 定义（仅在明确查到非空 XML 时返回 true）。</summary>
    internal static bool TryQueryXml(string taskName, out string xml)
        => QueryTaskXml(taskName, out xml, out _) == TaskXmlQueryStatus.Found;

    internal enum LogonTaskProblem
    {
        None,
        InvalidXml,
        TaskDisabled,
        LogonTriggerMissing,
        LogonTriggerDisabled,
        EndpointMismatch,
        CommandMissing,
    }

    internal readonly record struct LogonTaskCheck(LogonTaskProblem Problem, string? Command, Exception? Error = null)
    {
        public bool Enabled => Problem == LogonTaskProblem.None && !string.IsNullOrWhiteSpace(Command);
    }

    internal static LogonTaskCheck ReadLogonTask(string xml, int agentPort, string? connectHost)
    {
        try
        {
            var task = XDocument.Parse(xml.TrimStart('\uFEFF')).Root;
            if (task is null || task.Name.LocalName != "Task") return new(LogonTaskProblem.InvalidXml, null);

            var ns = task.Name.Namespace;
            var action = task.Element(ns + "Actions")?.Elements(ns + "Exec").FirstOrDefault(exec =>
                MatchesEndpoint(exec.Element(ns + "Arguments")?.Value, agentPort, connectHost));
            var command = action?.Element(ns + "Command")?.Value.Trim();
            var logonTriggers = task.Element(ns + "Triggers")?.Elements(ns + "LogonTrigger").ToArray() ?? [];
            var enabled = IsEnabled(task.Element(ns + "Settings")?.Element(ns + "Enabled"));
            if (!enabled) return new(LogonTaskProblem.TaskDisabled, command);
            if (logonTriggers.Length == 0) return new(LogonTaskProblem.LogonTriggerMissing, command);
            if (!logonTriggers.Any(logon => IsEnabled(logon.Element(ns + "Enabled"))))
                return new(LogonTaskProblem.LogonTriggerDisabled, command);
            if (action is null) return new(LogonTaskProblem.EndpointMismatch, null);
            if (string.IsNullOrWhiteSpace(command)) return new(LogonTaskProblem.CommandMissing, command);
            return new(LogonTaskProblem.None, command);
        }
        catch (System.Xml.XmlException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.agent-auto-start-task.read-logon-task.acd60878", handledRoute: true);
            return new(LogonTaskProblem.InvalidXml, null, error);
        }

        static bool IsEnabled(XElement? value) => value is null || value.Value.Trim() is "true" or "1";
    }

    private static bool MatchesEndpoint(string? arguments, int agentPort, string? connectHost)
    {
        if (arguments is null || agentPort <= 0) return false;
        var endpoint = arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(arg => arg.StartsWith("--connect:", StringComparison.OrdinalIgnoreCase));
        if (endpoint is null) return false;
        return connectHost is null
            ? endpoint.EndsWith($":{agentPort}", StringComparison.Ordinal)
            : endpoint.Equals($"--connect:{connectHost}:{agentPort}", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryDelete(string? user, out string error) => TryDelete(user, null, out error);

    /// <summary>同上，按通道删。</summary>
    public static bool TryDelete(string? user, string? channelId, out string error)
    {
        error = string.Empty;
        var name = TaskName(user, channelId);
        var result = ProcessHelper.RunCommand("schtasks", $"/delete /tn \"{name}\" /f", 15000, correlation: channelId);
        if (result.Ok)
        {
            InvalidateCache();
            return true;
        }

        error = $"schtasks /delete 失败（退出码 {result.ExitCode}）：{result.Detail}";
        return false;
    }

    /// <summary>
    /// 按**完整任务名**删除（枚举出来的名字直接用，不再拼一遍）。
    ///
    /// <para>配置里删掉的通道，它的任务名已经不可能由 <see cref="TaskName(string?, string?)"/>
    /// 反推出来（账户名与通道 id 都可能变了），只能靠枚举 + 原名删。
    /// 这个名字一定来自 <see cref="EnumerateTaskNames"/>（已按前缀过滤 + ASCII），可直接进命令行。</para>
    /// </summary>
    public static bool DeleteByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var result = ProcessHelper.RunCommand("schtasks", $"/delete /tn \"{name}\" /f", 15000);
        if (result.Ok)
        {
            InvalidateCache();
            return true;
        }

        return false;
    }

    /// <summary>
    /// 本机所有 `YomoriAgent_` 开头的任务名。卸载用 —— 安装器不知道有哪些通道账户，
    /// 只能按前缀枚举逐个删。解析 `schtasks /query /fo csv /nh` 的第一列；
    /// 任务名本身是 ASCII（见 <see cref="TaskName"/>），不会碰到编码问题。
    /// </summary>
    public static string[] EnumerateTaskNames()
    {
        // 缓存 5 秒：`IsAgentDeployed` 会被界面刷新反复调用，每次 spawn 一条 schtasks
        // 足够把界面拖出可感知的停顿。卸载/部署后的复核走 TryQuery（不吃缓存）。
        lock (s_cacheGate)
        {
            if (s_cache is { } cached
                && (DateTime.UtcNow - cached.At).TotalSeconds < CacheSeconds)
            {
                return cached.Names;
            }
        }

        var names = QueryTaskNames();

        lock (s_cacheGate)
        {
            s_cache = (DateTime.UtcNow, names);
        }

        return names;
    }

    private static readonly object s_cacheGate = new();
    private static (DateTime At, string[] Names)? s_cache;
    private const double CacheSeconds = 5;

    /// <summary>注册/删除之后必须调用，否则界面上会继续显示几秒前的旧状态。</summary>
    public static void InvalidateCache()
    {
        lock (s_cacheGate)
        {
            s_cache = null;
        }
    }

    private static string[] QueryTaskNames()
    {
        var result = ProcessHelper.RunCommand("schtasks", "/query /fo csv /nh", 20000, preserveOutput: true);
        if (!result.Ok || string.IsNullOrWhiteSpace(result.Detail))
        {
            return Array.Empty<string>();
        }

        return ParseRootTaskNames(result.Detail);
    }

    /// <summary>
    /// 解析 <c>schtasks /query /fo csv /nh</c> 输出，提取根目录下所有 <see cref="TaskPrefix"/> 任务名。
    ///
    /// <para>Windows <c>schtasks</c> 在 CSV 第一列对根目录任务固定带一个前导反斜杠（例如
    /// <c>"\YomoriAgent_Gamer_20a1dbbf"</c>），子目录任务则带多段路径（<c>"\Microsoft\Windows\..."</c>）。
    /// 必须先剥离单个前导 <c>\</c> 并排除仍含 <c>\</c> 的子目录项，否则旧任务清理与卸载会永远枚举为空。</para>
    /// </summary>
    internal static string[] ParseRootTaskNames(string csvOutput)
    {
        if (string.IsNullOrWhiteSpace(csvOutput))
        {
            return Array.Empty<string>();
        }

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in csvOutput.Split('\n'))
        {
            var text = line.Trim().TrimStart('\uFEFF');
            if (text.Length < 2 || text[0] != '"')
            {
                continue;
            }

            var end = text.IndexOf('"', 1);
            if (end <= 1)
            {
                continue;
            }

            var raw = text[1..end];
            var name = raw.StartsWith('\\') ? raw[1..] : raw;
            if (name.Contains('\\'))
            {
                continue;
            }

            if (name.StartsWith(TaskPrefix, StringComparison.OrdinalIgnoreCase) && seen.Add(name))
            {
                names.Add(name);
            }
        }

        return names.ToArray();
    }

    /// <summary>本机有没有任何一条代理自启任务。</summary>
    public static bool AnyTaskExists() => EnumerateTaskNames().Length > 0;

    /// <summary>删掉所有 `YomoriAgent_` 任务，返回删失败的说明（成功则为空）。</summary>
    public static string DeleteAll()
    {
        var problems = new List<string>();
        foreach (var name in EnumerateTaskNames())
        {
            var result = ProcessHelper.RunCommand("schtasks", $"/delete /tn \"{name}\" /f", 15000);
            if (!result.Ok)
            {
                problems.Add($"{name}：{result.Detail}");
            }
        }

        InvalidateCache();
        return string.Join("；", problems);
    }

    private static string SplitAccount(string? user)
    {
        var account = (user ?? string.Empty).Trim();
        if (account.Length == 0)
        {
            account = Environment.UserName;
        }

        var cut = account.LastIndexOf('\\');
        if (cut >= 0)
        {
            account = account[(cut + 1)..];
        }

        var at = account.IndexOf('@');
        if (at > 0)
        {
            account = account[..at];
        }

        return account.Trim();
    }

    /// <summary>FNV-1a 32 位。只要跨进程/跨版本稳定即可，不需要密码学强度。</summary>
    private static string StableHash(string text)
    {
        const uint offset = 2166136261;
        const uint prime = 16777619;
        var hash = offset;
        foreach (var ch in text)
        {
            hash ^= ch;
            hash *= prime;
        }

        return hash.ToString("x8");
    }

    private static string SanitizeOwnerTag(string? ownerTag)
    {
        if (string.IsNullOrWhiteSpace(ownerTag))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(ownerTag.Length);
        foreach (var ch in ownerTag.Trim())
        {
            if (ch is (>= 'a' and <= 'f') or (>= 'A' and <= 'F') or (>= '0' and <= '9'))
            {
                builder.Append(char.ToLowerInvariant(ch));
                if (builder.Length >= 32)
                {
                    break;
                }
            }
        }

        return builder.Length >= 8 ? builder.ToString() : string.Empty;
    }

    private static string Escape(string? value) =>
        (value ?? string.Empty)
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
}
