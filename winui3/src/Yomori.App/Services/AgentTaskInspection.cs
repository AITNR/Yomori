using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Yomori.Services;

internal static class AgentTaskInspection
{
    /// <summary>任务名前缀。卸载时按它枚举，所以**不能**放进子目录（名称里有反斜杠就没法按前缀匹配）。</summary>
    internal const string TaskPrefix = "YomoriAgent_";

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

    internal static string LogonXml(string? user, string exe, string arguments, string workDir, string taskName, string? ownerTag)
    {
        var account = Escape(QualifiedUser(user));
        var name = Escape(taskName);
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


    internal enum TaskXmlQueryStatus
    {
        Found,
        NotFound,
        Error,
    }

    internal readonly record struct TaskXmlQueryResult(TaskXmlQueryStatus Status, string Xml = "", string Error = "");

    private const string TaskXmlNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const int ExactTaskMissing = unchecked((int)0x80070002);
    private static int s_schedulerReadInFlight;

    internal static bool IsLocalRootAgentTask(string? name) =>
        name is { Length: > 0 and <= 240 } &&
        name.StartsWith(TaskPrefix, StringComparison.OrdinalIgnoreCase) &&
        name.Length > TaskPrefix.Length &&
        name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    internal static TaskXmlQueryResult ValidateTaskXml(string? xml)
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

    internal const string WorkspacePrefix = "YomoriWorkspaceAgent_";
    internal static TaskXmlQueryResult ReadLocalTaskXml(string taskName) => ReadTask(taskName, IsLocalRootAgentTask(taskName));
    internal static TaskXmlQueryResult ReadWorkspaceTask(string taskName) => ReadTask(taskName,
        taskName.StartsWith(WorkspacePrefix, StringComparison.Ordinal) && taskName.Length == WorkspacePrefix.Length + 32 &&
        taskName[WorkspacePrefix.Length..].All(char.IsAsciiHexDigit));
    private static TaskXmlQueryResult ReadTask(string taskName, bool allowed)
    {
        if (!OperatingSystem.IsWindows() || !allowed)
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
}
