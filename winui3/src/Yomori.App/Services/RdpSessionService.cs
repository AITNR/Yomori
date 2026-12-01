// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>WTS_CONNECTSTATE_CLASS 的公开映射，避免把 internal 的 P/Invoke 类型暴露到公开 API。</summary>
public enum SessionConnectState
{
    Active = 0,
    Connected = 1,
    ConnectQuery = 2,
    Shadow = 3,
    Disconnected = 4,
    Idle = 5,
    Listen = 6,
    Reset = 7,
    Down = 8,
    Init = 9,
}

public sealed class RdpSessionInfo
{
    public uint Id { get; set; }

    public string UserName { get; set; } = string.Empty;

    public string Domain { get; set; } = string.Empty;

    public string WinStationName { get; set; } = string.Empty;

    public SessionConnectState State { get; set; }

    public bool IsActive => State is SessionConnectState.Active or SessionConnectState.Connected;

    public string Display => UserName.Length > 0 ? UserName : "(空闲会话)";

    public string StateText => State switch
    {
        SessionConnectState.Active => "运行中",
        SessionConnectState.Connected => "已连接",
        SessionConnectState.Disconnected => "已断开",
        SessionConnectState.Idle => "空闲",
        SessionConnectState.Listen => "监听中",
        _ => State.ToString(),
    };
}

/// <summary>预检结果：目标会话能不能连。</summary>
public sealed class RdpReadiness
{
    public bool UserExists { get; set; }
    public bool RemoteDesktopEnabled { get; set; }

    /// <summary>
    /// 会话代理是否【已部署】：只代表公共启动目录里的快捷方式文件存在。
    /// 这是"静态"状态，不代表代理此刻在跑 —— 在线与否看 <see cref="AgentOnline"/>。
    /// </summary>
    public bool AgentDeployed { get; set; }

    /// <summary>
    /// 程序副本在不在（<c>%ProgramData%\Yomori\agent\</c> 下有没有代理主程序）。
    ///
    /// <para>与 <see cref="AgentAutoStartReady"/> 拆开：2026-12-01 现场两种状态被压成一句话，
    /// 面板上同时出现「尚未部署会话代理」和「会话代理已部署」，用户没法判断该做哪一步。
    /// 副本 = 程序文件，自启 = 计划任务，两者补的动作不同（前者重铺，后者只补任务）。</para>
    /// </summary>
    public bool AgentPayloadPresent { get; set; }

    /// <summary>
    /// 配置里**每条**通道的登录自启计划任务是否都在（P8.7：按通道逐条核对）。
    /// 只有一条通道有任务、另一条没有时，这里是 false。
    /// </summary>
    public bool AgentAutoStartReady { get; set; }

    /// <summary>缺哪几条自启任务，形如「zdh（23200）、bh3（23201）」。全都在时为空串。</summary>
    public string AgentAutoStartMissing { get; set; } = string.Empty;

    /// <summary>
    /// 会话代理是否【在线】：运行期实况（目标会话里有没有正在等待/执行的代理）。
    /// 与 <see cref="AgentDeployed"/> 分开，是为了把「还没部署代理」和「已部署但当前不在线」
    /// 两种截然不同的情况区分开 —— 前者要部署，后者要注销目标账户后重新连接。
    /// </summary>
    public bool AgentOnline { get; set; }

    /// <summary>
    /// 代理进程在不在（任何会话）。只在<b>已部署但没连上</b>时有意义：
    /// 用来区分「根本没起来」与「起来了但连不上」（协议 §7.4）。
    /// </summary>
    public bool AgentProcessRunning { get; set; }

    /// <summary>
    /// 已连接时的一句话摘要：「3.0.0 · Rust · 已提权」。
    /// 取不到（没连上 / 老部署的代理没上报）就是空串，界面据此不显示。
    /// </summary>
    public string AgentLinkSummary { get; set; } = string.Empty;

    public bool CredentialSaved { get; set; }

    /// <summary>系统版本名，仅用于展示（不参与任何判断）。</summary>
    public string EditionNote { get; set; } = string.Empty;

    /// <summary>目标是否本机。为 false 时账户 / 会话 / Agent 无法在本机查验。</summary>
    public bool IsLocal { get; set; } = true;

    /// <summary>非阻塞的提示信息（区别于 Problems）。</summary>
    public List<string> Notes { get; } = new();

    public List<string> Problems { get; } = new();

    public bool CanConnect => UserExists && RemoteDesktopEnabled && CredentialSaved && Problems.Count == 0;

    public string Summary => Problems.Count == 0 ? "环境就绪，可以连接。" : string.Join("；", Problems);
}

/// <summary>
/// RDP 会话管理：预检、凭据、连接、查询、断开、注销、Agent 部署。
/// 目标是 <see cref="RdpTargets.DefaultHost"/>（本机环回，切本机另一个账户）时，
/// 账户 / 会话 / Agent 都能在本机直接查验；目标为其他主机时，这些检查不适用，只做连通性提示。
/// </summary>
public static class RdpSessionService
{
    private const string StartupShortcutName = "Yomori RDP 会话代理.lnk";

    /// <summary>
    /// 改名前（v2.1.1 及更早）留下的自启项文件名。
    ///
    /// 它们指向 <c>%ProgramData%\YukinoChan\agent</c> —— 那份副本现在既不再创建、
    /// 也没人清理（部署只保证"新的那份"存在）。留着只会让每个账户登录时白试一次：
    /// 快捷方式指向不存在的 exe，Explorer 静默失败，用户什么提示都看不到。
    ///
    /// 安装包的 <c>[UninstallDelete]</c> 里也有同名条目，两边必须一致。
    /// </summary>
    private static readonly string[] LegacyStartupShortcutNames =
    {
        "雪乃酱 RDP 会话代理.lnk",
        "YukinoChan RDP 会话代理.lnk",
    };

    /// <summary>
    /// 代理副本专用 manifest 的文件名（内容 = asInvoker 版）。
    ///
    /// 为什么需要单独一份：主控端的 app.manifest 已改成 requireAdministrator
    /// （双击即管理员，无双进程闪烁）。但 requestedExecutionLevel 是**编译期静态**的，
    /// 同一个 exe 的 manifest 改不了；而代理副本（<see cref="CopyPayload"/>）是整个目录
    /// 原样复制出去的，同一个 Yomori.exe、同一份内嵌 manifest。
    ///
    /// 直接这么发，代理也跟着被要求管理员权限 —— 而它由公共启动目录快捷方式在
    /// **目标账户登录时无人值守**拉起，没人能点 UAC，代理就再也起不来。
    /// 表现为「通道连上了但任务不执行」，且部署日志一切正常，极难定位。
    ///
    /// 所以部署代理时用 mt.exe 把代理副本那份 exe 的内嵌 manifest **就地改回 asInvoker**。
    /// 主控端 exe 不受影响 —— 它本来就该要管理员。
    ///
    /// ⚠️ 别改回"用计划任务免 UAC"那条路：schtasks /RL HIGHEST 当年真机验证过，
    ///    连续 6 轮「触发计划任务失败：错误: 找不到元素。」，代理根本起不来
    ///    （见 memory/2026-09-25.md 阶段十六）。公共启动目录快捷方式才是验证过的选型。
    /// </summary>
    private const string AgentManifestFileName = "Yomori.agent.manifest";

    /// <summary>
    /// 刚保存凭据时暂存的密码（只在内存里，不写配置文件）。
    /// 程序重启后这里会是空的，那时改用 <see cref="TryLoadPassword"/> 从凭据管理器取。
    /// </summary>
    public static string? PendingPassword { get; set; }

    /// <summary>取连接用的密码：先看内存里刚存的，再回落到凭据管理器（按主机 + 账户查）。</summary>
    public static string? ResolvePassword(string? targetHost, string? targetUser = null)
    {
        if (!string.IsNullOrEmpty(PendingPassword))
        {
            return PendingPassword;
        }

        return TryLoadPassword(targetHost, targetUser);
    }

    // ---------------- 会话查询（WTS API） ----------------

    public static List<RdpSessionInfo> EnumerateSessions()
    {
        var result = new List<RdpSessionInfo>();
        var server = NativeMethods.WtsCurrentServerHandle;

        if (!NativeMethods.WTSEnumerateSessionsW(server, 0, 1, out var pInfo, out var count) || pInfo == IntPtr.Zero)
        {
            return result;
        }

        try
        {
            var size = Marshal.SizeOf<NativeMethods.WtsSessionInfo>();
            for (var i = 0; i < (int)count; i++)
            {
                var raw = Marshal.PtrToStructure<NativeMethods.WtsSessionInfo>(pInfo + (i * size));
                result.Add(new RdpSessionInfo
                {
                    Id = raw.SessionId,
                    UserName = QuerySessionString(raw.SessionId, NativeMethods.WtsUserName),
                    Domain = QuerySessionString(raw.SessionId, NativeMethods.WtsDomainName),
                    WinStationName = Marshal.PtrToStringUni(raw.WinStationName) ?? string.Empty,
                    State = (SessionConnectState)raw.State,
                });
            }
        }
        finally
        {
            NativeMethods.WTSFreeMemory(pInfo);
        }

        return result;
    }

    /// <summary>按用户名找会话。支持 "Player2" 与 "Machine\Player2" 两种写法。</summary>
    public static RdpSessionInfo? FindSession(string? userName)
    {
        var bare = BareName(userName);
        if (bare.Length == 0)
        {
            return null;
        }

        foreach (var session in EnumerateSessions())
        {
            if (string.Equals(session.UserName, bare, StringComparison.OrdinalIgnoreCase))
            {
                return session;
            }
        }

        return null;
    }

    /// <summary>
    /// 把 "Machine\User" / "User" 统一成裸账户名，便于跨写法比较。
    /// 会话查询、代理在线判定都依赖它，避免 "Machine\Player2" 与代理回传的 "Player2" 对不上。
    /// </summary>
    private static string BareName(string? userName)
    {
        var text = (userName ?? string.Empty).Trim();
        return text.Contains('\\') ? text[(text.LastIndexOf('\\') + 1)..] : text;
    }

    public static bool IsSessionActive(string? userName)
    {
        var session = FindSession(userName);
        return session is not null && session.IsActive;
    }

    /// <summary>
    /// 目标账户是否已经登录着（本机枚举到 Active / Connected 会话），可以直接复用。
    ///
    /// 为什么必须先问这一句再决定要不要启动 mstsc：
    ///   Windows 客户端版同时只允许一个交互式会话，再连一次不是"多开一个窗口"，
    ///   而是把目标账户正在用的那个桌面接管过来（当前桌面则被踢到锁屏）。
    ///   会话已经在了，代理直接在里面跑就行 —— 新建连接对执行任务没有任何帮助，
    ///   只有副作用。
    ///
    /// 注意「已断开」（Disconnected）不算：登录态还在，但没有交互式画面在显示，
    /// 想让用户看到桌面仍然需要用 mstsc 重连（重连会接回同一个会话，不会新建）。
    /// </summary>
    public static bool TryGetReusableSession(string? userName, out RdpSessionInfo? session)
    {
        session = FindSession(userName);
        return session is not null && session.IsActive;
    }

    internal static List<int> FindMstscProcessIdsForSession(uint sessionId)
    {
        var processIds = new HashSet<int>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var processId);
            if (processId == 0 || !NativeMethods.IsWindowVisible(hwnd)) return true;
            if (!NativeMethods.ProcessIdToSessionId(processId, out var processSessionId) || processSessionId != sessionId) return true;
            var className = new StringBuilder(64);
            if (NativeMethods.GetClassName(hwnd, className, className.Capacity) > 0 && className.ToString() == "TscShellContainerClass")
                processIds.Add((int)processId);
            return true;
        }, IntPtr.Zero);
        return processIds.ToList();
    }

    /// <summary>
    /// 等待目标用户的会话变成 Active（远程桌面连接后需要几十秒登录）。
    /// </summary>
    /// <param name="embedded">
    /// true 表示走内嵌画面：登录的是本机账户，同时只允许一个交互式会话，
    /// 当前这个桌面会被顶掉、WTS 里就查不到自己的会话了，所以只看目标账户是否 Active，
    /// 不能把「自己的会话还在」当成还没连上。
    /// </param>
    /// <summary>
    /// 等目标账户的交互式会话真正建立（WTS 能枚举到）。
    ///
    /// 注意：这个方法只判断"会话存在"，也就是 TCP 已连上。
    /// 独立 mstsc 窗口模式下这是够用的 —— 登录失败时 mstsc 自己会报错，
    /// 而且登录不成功时目标会话不会被置为 Active。
    /// </summary>
    public static bool WaitForSession(
        string? userName,
        int timeoutSeconds,
        CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, timeoutSeconds));

        while (DateTime.UtcNow < deadline)
        {
            if (token.IsCancellationRequested)
            {
                return false;
            }

            if (IsSessionActive(userName))
            {
                return true;
            }

            Thread.Sleep(1000);
        }

        return IsSessionActive(userName);
    }

    private static string QuerySessionString(uint sessionId, int infoClass)
    {
        if (!NativeMethods.WTSQuerySessionInformationW(
                NativeMethods.WtsCurrentServerHandle, sessionId, infoClass, out var buffer, out _)
            || buffer == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            return Marshal.PtrToStringUni(buffer) ?? string.Empty;
        }
        finally
        {
            NativeMethods.WTSFreeMemory(buffer);
        }
    }

    // ---------------- 远程桌面开关 ----------------

    /// <summary>
    /// 本机是否能接受 RDP 连接。
    ///
    /// 先读注册表开关；读不到「已开启」时再退回端口探测。家庭版的服务端默认被关掉
    /// （<c>fDenyTSConnections=1</c>），但用 RDP Wrapper 一类方案打开后 3389 会真的在监听，
    /// 此时按版本判会误报「尚未开启远程桌面」—— 所以以「端口有没有在听」为兜底判据。
    /// </summary>
    public static bool IsRemoteDesktopEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"System\CurrentControlSet\Control\Terminal Server");
            var value = key?.GetValue("fDenyTSConnections");
            if (value is int number && number == 0)
            {
                return true;
            }
        }
        catch
        {
            // 注册表读不到就退到端口探测
        }

        return IsRdpPortListening();
    }

    /// <summary>本机 3389 是否有监听（只查监听表，不向外连接）。</summary>
    public static bool IsRdpPortListening()
    {
        const int RdpPort = 3389;
        try
        {
            foreach (var endpoint in System.Net.NetworkInformation.IPGlobalProperties
                         .GetIPGlobalProperties().GetActiveTcpListeners())
            {
                if (endpoint.Port == RdpPort)
                {
                    return true;
                }
            }
        }
        catch
        {
            // 拿不到监听表就当作没监听
        }

        return false;
    }

    /// <summary>
    /// 开启远程桌面并放行防火墙规则，需要管理员权限。
    ///
    /// 界面已不再提供一键入口（2026-10-24 按需求移除「开启远程桌面」按钮），
    /// 由用户在目标机器的系统设置里自行开启；这里保留能力，预检仍只读检测不开写。
    /// </summary>
    public static bool EnableRemoteDesktop(out string message)
    {
        message = string.Empty;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"System\CurrentControlSet\Control\Terminal Server", writable: true);
            if (key is null)
            {
                message = "无法打开终端服务注册表项，请以管理员身份重试。";
                return false;
            }

            key.SetValue("fDenyTSConnections", 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            message = $"写入注册表失败（需要管理员权限）：{ex.Message}";
            return false;
        }

        // 防火墙放行；这一步失败不致命（本机环回通常不受入站规则限制），只作提示。
        var firewallOk = RunHidden("netsh", "advfirewall firewall set rule group=\"remote desktop\" new enable=Yes");
        message = firewallOk
            ? "已开启远程桌面，并已放行防火墙规则。若当前账号不是管理员，此操作可能无效。"
            : "已开启远程桌面，但防火墙规则放行失败（本机环回连接通常不受影响）。";
        return true;
    }

    /// <summary>
    /// 记录系统版本名，只用于界面展示，不参与任何判断。
    ///
    /// 2026-10-25 起不再按版本（家庭版 / 专业版）做任何限制：家庭版经 RDP Wrapper
    /// 一类方案同样能当远程桌面服务端，判据改为 3389 是否在监听
    /// （见 <see cref="IsRemoteDesktopEnabled"/>），比读 SKU 可靠。
    /// </summary>
    public static void DescribeEdition(RdpReadiness readiness)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            readiness.EditionNote = key?.GetValue("ProductName")?.ToString() ?? string.Empty;
        }
        catch
        {
            // 读不到版本就不显示，不影响连接
        }
    }

    // ---------------- 账户与凭据 ----------------

    public static bool UserExists(string? userName)
    {
        var bare = BareName(userName);
        if (bare.Length == 0)
        {
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo("net")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("user");
            startInfo.ArgumentList.Add(bare);
            startInfo.StandardOutputEncoding = Encoding.Default;

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            return process.WaitForExit(5000) && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 把目标账户凭据存入 Windows 凭据管理器。密码不写入 config.json。
    /// 同时存 "目标主机" 与 "TERMSRV/目标主机" 两个条目，覆盖 mstsc 的不同查找顺序。
    /// </summary>
    public static bool SaveCredential(string? targetHost, string userName, string password, out string message)
    {
        message = string.Empty;
        var host = RdpTargets.Normalize(targetHost);

        if (string.IsNullOrWhiteSpace(userName) || password.Length == 0)
        {
            message = "账户名或密码为空。";
            return false;
        }

        var okA = CmdKey($"/generic:{host}", $"/user:{userName}", $"/pass:{password}");
        var okB = CmdKey($"/generic:TERMSRV/{host}", $"/user:{userName}", $"/pass:{password}");

        // 内嵌的 ActiveX 控件不会主动去凭据管理器取密码（那是 mstsc 的行为），
        // 所以额外用 CredWrite 写一条 TERMSRV 域名账户，配合 CredRead 在连接时取回来。
        var okC = RdpCredentialStore.Write(host, userName, password);

        if (okA || okB || okC)
        {
            message = $"凭据已保存（目标：{host}），配置文件里不会保存密码。";
            return true;
        }

        message = "保存凭据失败，请确认账户名格式（例如 Player2 或 机器名\\Player2）。";
        return false;
    }

    /// <summary>
    /// 删除目标账户凭据。清完后再探一次，确认真的删干净了。
    /// </summary>
    public static void DeleteCredential(string? targetHost, string? targetUser = null)
    {
        var host = RdpTargets.Normalize(targetHost);

        // cmdkey 那两条是给 mstsc 用的（按主机存，多账户会互相覆盖，只有单通道调试才走这条路）
        RunHidden("cmdkey", $"/delete:{host}");
        RunHidden("cmdkey", $"/delete:TERMSRV/{host}");

        RdpCredentialStore.Delete(host, targetUser);

        // 环回地址的老键也要一起清 —— 只删别名的话，读取时那条回退会把旧密码又捞出来，
        // 界面会显示「已清除」，实际仍标着「凭据已保存」。
        var legacyHost = LegacyLoopbackVariant(host);
        if (legacyHost is not null)
        {
            RunHidden("cmdkey", $"/delete:{legacyHost}");
            RunHidden("cmdkey", $"/delete:TERMSRV/{legacyHost}");
            RdpCredentialStore.Delete(legacyHost, targetUser);
        }
    }

    /// <summary>
    /// 取出之前保存的目标账户密码，交给内嵌客户端用；没有就返回 null。
    ///
    /// <para>主机在 127.0.0.2 上查不到时回退查 127.0.0.1：旧版本把本机通道配成 127.0.0.1，
    /// 凭据键也跟着是 127.0.0.1，升级后地址被归一化成别名，不回退的话所有老密码都会「凭空消失」。</para>
    /// </summary>
    public static string? TryLoadPassword(string? targetHost, string? targetUser = null)
    {
        var host = RdpTargets.Normalize(targetHost);
        var found = RdpCredentialStore.Read(host, targetUser);
        if (found is not null)
        {
            return found;
        }

        var legacyHost = LegacyLoopbackVariant(host);
        return legacyHost is null ? null : RdpCredentialStore.Read(legacyHost, targetUser);
    }

    /// <summary>
    /// 环回别名换成旧写法（127.0.0.1），供凭据回退用；非环回地址返回 null。
    /// 端口原样保留（127.0.0.2:3390 → 127.0.0.1:3390）。
    /// </summary>
    private static string? LegacyLoopbackVariant(string host)
    {
        var (address, port) = SplitHostPort(host);
        if (!string.Equals(address, RdpTargets.MstscLoopbackAlias, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return port > 0
            ? $"{RdpTargets.LegacyLoopbackHost}:{port}"
            : RdpTargets.LegacyLoopbackHost;
    }

    /// <summary>
    /// 凭据是否已保存。
    ///
    /// 只认自己用 CredWrite 写的那一条 —— 这是唯一能真正取回密码的来源。
    /// cmdkey 那条是给 mstsc 兜底用的，删掉之后它可能残留，拿它判断会出现
    /// "界面说已保存、实际连不上" 的假阳性，所以这里不用它。
    /// </summary>
    public static bool HasCredential(string? targetHost, string? targetUser = null) =>
        TryLoadPassword(targetHost, targetUser) is not null;

    private static bool CmdKey(params string[] arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo("cmdkey")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            // 用 ArgumentList 让 .NET 负责转义，密码里的空格/引号不会被拆坏
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            return process.WaitForExit(5000) && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    // ---------------- 连接与收尾 ----------------

    /// <summary>
    /// 临时生成的 .rdp 文件放在这里，每次连接覆盖写。
    /// 放 LocalAppData 而不是 ProgramData：写这里不需要管理员权限。
    /// </summary>
    private static string SessionFilePath => SessionFilePathFor(null);

    /// <summary>
    /// 某条通道（或默认）的 .rdp 文件路径。
    ///
    /// 多通道并行时每条通道必须各用一份文件名 —— 共用一个 session.rdp 会互相覆盖：
    /// 后连接的通道会把前一条的分辨率 / 主机写花，而 mstsc 是在**启动那一刻**读文件的，
    /// 于是先开的窗口可能拿到别人的设置。
    /// </summary>
    internal static string SessionFilePathFor(string? sessionKey)
    {
        var name = string.IsNullOrWhiteSpace(sessionKey) ? "session" : $"session-{SanitizeKey(sessionKey)}";
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori",
            name + ".rdp");
    }

    /// <summary>把通道 id 收敛成安全的文件名片段（只保留字母数字与 -_，其余替换为 _）。</summary>
    private static string SanitizeKey(string key)
    {
        var builder = new StringBuilder(key.Length);
        foreach (var ch in key)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        return builder.Length == 0 ? "channel" : builder.ToString();
    }

    /// <summary>
    /// 启动 mstsc 连接目标主机；凭据由凭据管理器自动提供。
    /// 目标是本机时走环回（切本机另一个账户），否则连到指定 IP / 主机名。
    /// 指定了分辨率（width/height 均 &gt; 0）时生成一份 .rdp 配置让 mstsc 按这个尺寸开窗口。
    /// </summary>
    /// <param name="targetHost">目标主机，可带端口。</param>
    /// <param name="message">结果说明。</param>
    /// <param name="width">窗口宽度，0 = 用 mstsc 默认。</param>
    /// <param name="height">窗口高度，0 = 用 mstsc 默认。</param>
    /// <param name="sessionKey">通道 id；多通道并行时用来分隔各自的 .rdp 文件。</param>
    public static bool Connect(
        string? targetHost, out string message, int width = 0, int height = 0, string? sessionKey = null)
        => Connect(targetHost, out message, out _, width, height, sessionKey, user: null);

    internal static bool Connect(string? targetHost, out string message, out MstscClientIdentity? client,
        int width, int height, string? sessionKey, string? user)
    {
        client = null;
        message = string.Empty;
        var host = RdpTargets.Normalize(targetHost);
        try
        {
            var trackClient = user is not null;
            if (user?.IndexOfAny(['\r', '\n', '\0']) >= 0 || host.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                message = "远程桌面目标或账户含有无效字符。";
                return false;
            }
            var (address, port) = SplitHostPort(host);
            // Normalize 已把环回写法收口到 127.0.0.2；这里再兜一次底，防止绕过归一化的调用点
            // 把 127.0.0.1 直接送进 mstsc（那会一直停在 Connecting / 白屏）。
            address = RdpTargets.ForMstscClient(address);
            var connectHost = port > 0 ? $"{address}:{port}" : address;

            // 有指定分辨率就写一份 .rdp，让 mstsc 按尺寸开窗口；
            // 自适应（0×0）时直接命令行连，交给 mstsc 用默认尺寸。
            string? sessionFile = null;
            if (trackClient || (width > 0 && height > 0))
            {
                sessionFile = WriteSessionFile(address, port, width, height, sessionKey, out var writeError, user);
                if (sessionFile is null)
                {
                    message = writeError;
                    return false;
                }
            }

            var hasSavedCredential = false;
            if (trackClient && !string.IsNullOrWhiteSpace(user))
            {
                var password = TryLoadPassword(host, user);
                if (password is not null)
                {
                    if (!SetMstscCredential(connectHost, user, password))
                    {
                        message = $"无法为「{user}」更新远程桌面凭据。请检查 Windows 凭据管理器后重试。";
                        return false;
                    }

                    hasSavedCredential = true;
                }
            }

            // 只有为当前目标账户确认写入了 MSTSC 凭据，才可关闭凭据提示。
            // 否则沿用 .rdp 文件里的目标用户名并要求用户确认密码，避免静默使用旧账户。
            if (sessionFile is not null && trackClient)
            {
                var content = BuildSessionContent(address, port, width, height, user, hasSavedCredential);
                File.WriteAllText(sessionFile, content, new UTF8Encoding(false));
            }

            var startInfo = new ProcessStartInfo(trackClient ? Path.Combine(Environment.SystemDirectory, "mstsc.exe") : "mstsc")
            {
                UseShellExecute = !trackClient,
            };

            if (sessionFile is not null)
            {
                startInfo.ArgumentList.Add(sessionFile);
            }
            else
            {
                startInfo.ArgumentList.Add($"/v:{connectHost}");
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                message = "无法启动远程桌面客户端（mstsc）。";
                return false;
            }

            if (trackClient)
            {
                client = MstscClientIdentity.TryCapture(process);
            }

            message = width > 0 && height > 0
                ? $"已启动远程桌面连接（{host}，{width} × {height}），正在登录目标账户。"
                : $"已启动远程桌面连接（{host}），正在登录目标账户。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"启动远程桌面失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 把 "192.168.1.20:3390" 拆成地址和端口；没带端口时端口为 0。
    /// IPv6 的冒号和端口分隔符长得一样，所以只认两种安全写法：
    /// <c>[::1]:3390</c>（有方括号）和 <c>192.168.1.20:3390</c>（只有一段地址）。
    /// 裸 IPv6 如 <c>::1</c> 里冒号不止一个，一律整体当主机名，不拆。
    /// </summary>
    internal static (string Address, int Port) SplitHostPort(string host)
    {
        var colon = host.LastIndexOf(':');
        if (colon <= 0)
        {
            return (host, 0);
        }

        // 有方括号：形如 [::1]:3390，冒号必须出现在 ] 之后才是端口分隔符
        var bracketEnd = host.LastIndexOf(']');
        if (bracketEnd >= 0)
        {
            if (colon < bracketEnd)
            {
                return (host, 0);
            }

            var portAfterBracket = host[(colon + 1)..];
            if (!int.TryParse(portAfterBracket, out var bracketPort) || bracketPort is <= 0 or > 65535)
            {
                return (host, 0);
            }

            return (host[1..bracketEnd], bracketPort);
        }

        // 没方括号但出现多个冒号：是裸 IPv6，整体当主机名
        if (host.IndexOf(':') != colon)
        {
            return (host, 0);
        }

        var portText = host[(colon + 1)..];
        if (!int.TryParse(portText, out var port) || port is <= 0 or > 65535)
        {
            return (host, 0);
        }

        return (host[..colon], port);
    }

    /// <summary>
    /// 拼一份 .rdp 配置，让 mstsc 按固定的 width × height 开窗口。
    ///
    /// 注意 mstsc 的合并规则：.rdp 里**没写**的项，它会拿上一次会话的设置来补。
    /// 所以「指定了分辨率却不生效」几乎都是漏写了下面这几个开关造成的 ——
    /// 光写 desktopwidth/desktopheight 是没用的，必须把会覆盖它们的项一起钉死。
    ///
    /// 抽成纯函数是为了能单独测；落盘由 <see cref="WriteSessionFile"/> 负责。
    /// </summary>
    internal static string BuildSessionContent(string address, int port, int width, int height, string? user = null)
        => BuildSessionContent(address, port, width, height, user, hasSavedCredential: true);

    private static string BuildSessionContent(
        string address, int port, int width, int height, string? user, bool hasSavedCredential)
    {
        var builder = new StringBuilder();
        builder.AppendLine("full address:s:" + address);
        if (port > 0)
        {
            builder.AppendLine($"server port:i:{port}");
        }

        // 【必须】显式声明窗口模式。
        // 不写 screen mode id 时 mstsc 会沿用默认的全屏模式（i:2），
        // 而全屏下远程桌面尺寸由客户端显示器决定 ——
        // desktopwidth / desktopheight 直接被忽略，画面永远铺满整个屏幕。
        builder.AppendLine("screen mode id:i:1");
        if (!string.IsNullOrWhiteSpace(user))
        {
            builder.AppendLine("username:s:" + user);
        }

        if (width > 0 && height > 0)
        {
            builder.AppendLine($"desktopwidth:i:{width}");
            builder.AppendLine($"desktopheight:i:{height}");
            builder.AppendLine("dynamic resolution:i:0");
            builder.AppendLine("smart sizing:i:1");
        }

        builder.AppendLine("use multimon:i:0");
        builder.AppendLine($"prompt for credentials:i:{(hasSavedCredential ? 0 : 1)}");
        builder.AppendLine("authentication level:i:2");

        return builder.ToString();
    }

    private static bool SetMstscCredential(string host, string user, string password)
    {
        CmdKey($"/generic:{host}", $"/user:{user}", $"/pass:{password}");
        return CmdKey($"/generic:TERMSRV/{host}", $"/user:{user}", $"/pass:{password}");
    }

    /// <summary>
    /// 把 .rdp 配置写到临时文件。
    /// 返回 null 表示写失败，错误原因在 error 里。
    /// </summary>
    /// <param name="sessionKey">通道 id；多通道并行时各自一份文件，避免互相覆盖。</param>
    internal static string? WriteSessionFile(
        string address, int port, int width, int height, string? sessionKey, out string error, string? user = null)
    {
        error = string.Empty;
        try
        {
            var path = SessionFilePathFor(sessionKey);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, BuildSessionContent(address, port, width, height, user), new UTF8Encoding(false));
            return path;
        }
        catch (Exception ex)
        {
            error = $"生成远程桌面配置文件失败：{ex.Message}";
            return null;
        }
    }

    /// <summary>清掉上一次生成、当前已不再使用的 .rdp 文件。</summary>
    public static void CleanupSessionFile()
    {
        try
        {
            if (File.Exists(SessionFilePath))
            {
                File.Delete(SessionFilePath);
            }
        }
        catch
        {
            // 删不掉就留着，下次连接会覆盖
        }
    }

    public static bool DisconnectSession(uint sessionId, out string message)
    {
        message = string.Empty;
        if (NativeMethods.WTSDisconnectSession(NativeMethods.WtsCurrentServerHandle, sessionId, false))
        {
            message = $"已断开会话 {sessionId}（后台仍在运行）。";
            return true;
        }

        message = $"断开会话 {sessionId} 失败。";
        return false;
    }

    public static bool LogoffSession(uint sessionId, out string message)
    {
        message = string.Empty;
        if (NativeMethods.WTSLogoffSession(NativeMethods.WtsCurrentServerHandle, sessionId, false))
        {
            message = $"已注销会话 {sessionId}。";
            return true;
        }

        message = $"注销会话 {sessionId} 失败（可能需要管理员权限）。";
        return false;
    }

    // ---------------- Agent 部署 ----------------

    public static string AgentShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupShortcutName);

    /// <summary>
    /// 代理程序副本的公共根目录。目标账户必须读得到，所以放 ProgramData ——
    /// 不能直接指向主控端的 exe：那个通常躺在 C:\Users\&lt;主控账户&gt;\ 下，
    /// 目标账户读不到，快捷方式会被拒绝启动。
    /// </summary>
    public static string AgentPayloadRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Yomori");

    /// <summary>首选副本目录。</summary>
    public static string AgentProgramDir => Path.Combine(AgentPayloadRoot, "agent");

    /// <summary>
    /// 备用副本目录。首选那份被运行中的代理锁着、又送不走它时改用它，
    /// 详见 <see cref="EnsureAgentPayload"/> 的说明。
    /// </summary>
    public static string AgentProgramDirSpare => Path.Combine(AgentPayloadRoot, "agent_b");

    /// <summary>精简代理的主程序名（独立工程 <c>src/Yomori.Agent</c> 的产物）。</summary>
    internal const string AgentExeName = "Yomori.Agent.exe";

    /// <summary>
    /// 旧式代理的主程序名：整目录复制时代，代理就是主控端自己的 exe。
    /// 只用于「识别并清掉旧部署」，新部署一律用 <see cref="AgentExeName"/>。
    /// </summary>
    internal const string LegacyAgentExeName = "Yomori.exe";

    /// <summary>
    /// 随包分发的精简代理目录：安装目录下的 <c>agent\</c>（打包脚本铺、安装包带）。
    ///
    /// 为什么不在部署时现场编译/挑文件：代理副本必须是「目标账户读得到、**不依赖主控端目录**」
    /// 的一整套程序，现场挑文件的规则一旦和主控端的依赖图脱节，就会变成
    /// 「主控端好用、目标账户 FileNotFound」这种最难查的故障。发布时由 CI 用独立的
    /// 工程（不含 WinUI）产出一份完整可运行的程序，部署只负责搬运。
    /// </summary>
    public static string ShippedAgentDir => ShippedAgentDirFor(AgentImpls.Default);

    /// <summary>某一套实现的随包载荷目录：<c>agent\</c>（.NET）或 <c>agent-rust\</c>（Rust）。</summary>
    public static string ShippedAgentDirFor(string? impl) =>
        Path.Combine(AppPaths.BaseDir, AgentImpls.ShippedDirName(impl));

    /// <summary>
    /// 副本目录里标记「这一份是哪套实现」的文件。
    ///
    /// <para>为什么需要它：两套载荷的 exe **同名**（<c>Yomori.Agent.exe</c>），
    /// 只看文件名分不出目录里躺的是哪一套。切换实现时若不整目录重建，
    /// .NET 那份的 300 多个依赖文件会一直留着（Rust 单文件不需要它们，纯属 140MB 垃圾），
    /// 反向切换时 Rust 的 exe 会被 .NET 的文件覆盖得面目不全。</para>
    ///
    /// <para>缺失时按 .NET 处理：P7 之前部署的副本一定是 .NET 那份，
    /// 不能因为升级后多了个标记文件就把所有人的代理判成"要重建"。</para>
    /// </summary>
    internal const string AgentImplMarkerName = "agent_impl.txt";

    /// <summary>读副本目录标记的实现；文件缺失或内容不可识别时返回 <c>dotnet</c>。</summary>
    internal static string ReadDeployedImpl(string dir)
    {
        try
        {
            var path = Path.Combine(dir, AgentImplMarkerName);
            return File.Exists(path)
                ? AgentImpls.Normalize(File.ReadAllText(path))
                : AgentImpls.DotNet;
        }
        catch
        {
            return AgentImpls.DotNet;
        }
    }

    public static string AgentProgramPath => Path.Combine(AgentProgramDir, AgentExeName);

    /// <summary>副本候选目录，按优先级排列（internal 供冒烟断言"两槽不同"）。</summary>
    internal static string[] PayloadSlotDirs() => new[] { AgentProgramDir, AgentProgramDirSpare };

    /// <summary>
    /// 代理"已部署"的两条判据之一：**登录自启已经在**。
    ///
    /// <para>P6 起主路径是计划任务（<see cref="AgentAutoStartTask"/>），`.lnk` 只剩迁移期的兜底。
    /// 两者都算 —— 升级用户还没重新部署时，`.lnk` 还在，不能把他说成"没部署"。</para>
    ///
    /// <para>⚠️ 这与"通道在线"是两件事（协议 §3.13）：这个只回答"登录后会不会自己起来"，
    /// 能不能开跑要看会话是否在线。</para>
    /// </summary>
    public static bool IsAgentDeployed() => IsAgentDeployed(null);

    /// <summary>同上，按账户判（该账户是否已有自启任务）。</summary>
    public static bool IsAgentDeployed(string? user)
    {
        _ = user;
        // P8.7：判据从「本机有任何一条 YomoriAgent_ 任务」改成「配置里每条通道各自那条都在」。
        // 旧判据在"只注册了当前通道"的部署上给出假阳性：切换到另一条通道就报「未开启登录自启」，
        // 而那条通道确实没有任务。逐条查询走 5 秒缓存（见 IsAgentAutoStartReady），
        // 界面刷新不会每次 spawn 一串 schtasks。
        return IsAgentAutoStartReady() || File.Exists(AgentShortcutPath);
    }

    /// <summary>
    /// 铺好代理程序副本，返回真正生效的那份主程序路径。
    /// 托管程序、依赖配置及 XAML 资源内容一致才跳过，省掉一次 140MB 的搬运。
    ///
    /// 这里要绕的坎：会话代理是**常驻进程**（登录后一直活着等指令），它把副本目录里的
    /// CoreMessagingXP.dll 之类的依赖持有着。此时 <c>File.Copy(overwrite: true)</c> 会抛
    /// 「The process cannot access the file ... because it is being used by another process」。
    /// 而且**连把整个目录改名都做不到** —— 实测只要目录内有文件被持有句柄，
    /// MoveFile 就返回 Access denied，无论对方用的是哪种共享模式（None / Read /
    /// Read+Delete / ReadWrite+Delete 全试过）。所以「先挪开旧目录再重建」这条路是死的。
    ///
    /// 可行的两步：
    ///   ① 先把旧代理送走（仅当它空闲），然后原地覆盖 —— 路径不变，最干净；
    ///   ② 送不走（跨会话杀不掉、或它正在跑任务）就改用备用目录 agent_b：
    ///      旧代理继续用它那份，新副本落在新路径，快捷方式改指新路径。
    /// </summary>
    /// <param name="sourceExe">主控端正在运行的主程序。</param>
    /// <param name="targetUser">目标账户，用于判断代理是不是正在执行任务。</param>
    /// <param name="impl">要铺哪一套实现（决定标记文件与形态重建判据）。</param>
    /// <param name="targetExe">最终生效的代理主程序完整路径。</param>
    /// <param name="error">失败原因。</param>
    /// <param name="note">过程说明（送走了旧代理 / 改用了备用目录）。</param>
    private static bool EnsureAgentPayload(
        string sourceExe, string? targetUser, string? impl,
        out string targetExe, out string error, out string note)
    {
        error = string.Empty;
        note = string.Empty;
        targetExe = AgentProgramPath;

        var sourceDir = Path.GetDirectoryName(sourceExe);
        if (string.IsNullOrEmpty(sourceDir))
        {
            error = $"无法确定主程序所在目录：{sourceExe}";
            return false;
        }

        // 主控端本身就是从公共副本目录跑起来的（整个程序装在那里）→ 不用复制
        if (IsUnder(sourceDir, AgentPayloadRoot))
        {
            return true;
        }

        var tried = new List<string>();
        var notes = new List<string>();
        var failure = string.Empty;
        var refusal = string.Empty;
        string? chosen = null;
        var agentStopped = false;

        var sourceExeName = Path.GetFileName(sourceExe);

        foreach (var slot in PayloadSlotDirs())
        {
            var exe = Path.Combine(slot, sourceExeName);

            // ① 业务 DLL / 配置 / PRI 内容一致才复用；manifest 改写后的 EXE 时间不代表版本。
            if (AgentPayloadIdentity.Matches(sourceExe, exe))
            {
                chosen = slot;
                break;
            }

            // ② 空槽 → 直接铺一份
            if (!Directory.Exists(slot))
            {
                if (CopyPayload(sourceDir, slot, impl, out var createError))
                {
                    chosen = slot;
                    notes.Add(DescribeSlot(slot));
                    break;
                }

                failure = createError;
                tried.Add(slot);
                continue;
            }

            // ③ 有旧副本、要更新。先看是不是被运行中的代理锁着。
            if (IsPayloadLocked(slot))
            {
                if (!agentStopped)
                {
                    agentStopped = true;
                    if (!StopAgentProcess(targetUser, out var stopNote, out refusal))
                    {
                        // 代理正在执行任务：不硬来，让用户自己决定什么时候部署
                        break;
                    }

                    if (stopNote.Length > 0)
                    {
                        notes.Add(stopNote);
                    }
                }

                // 还是锁着（多半是跨会话杀不掉）→ 退到下一个槽
                if (IsPayloadLocked(slot))
                {
                    tried.Add(slot);
                    continue;
                }
            }

            // ③.5 形态变了（旧部署是整目录复制的 Yomori.exe，新部署是精简的 Yomori.Agent.exe）
            //      → 必须整目录重建。只覆盖不但降不下占用，反而更糟：
            //      旧副本里那 150MB 界面栈不在新载荷清单里，永远不会被覆盖，会一直躺着。
            if (NeedsShapeRebuild(slot, sourceExeName, impl))
            {
                if (!TryDeleteDirectory(slot, out var deleteError))
                {
                    failure = deleteError;
                    tried.Add(slot);
                    continue;
                }

                if (CopyPayload(sourceDir, slot, impl, out var rebuildError))
                {
                    chosen = slot;
                    var rebuilt = DescribeSlot(slot);
                    notes.Add(rebuilt.Length > 0
                        ? rebuilt + "；旧的全量副本已按精简载荷重建"
                        : "旧的全量副本已按精简载荷重建");
                    break;
                }

                failure = rebuildError;
                tried.Add(slot);
                continue;
            }

            // ④ 没被锁 → 原地覆盖
            if (CopyPayload(sourceDir, slot, impl, out var copyError))
            {
                chosen = slot;
                notes.Add(DescribeSlot(slot));
                break;
            }

            failure = copyError;
            tried.Add(slot);
        }

        note = JoinNotes(notes);

        if (chosen is not null)
        {
            targetExe = Path.Combine(chosen, sourceExeName);
            OpenAgentDataDirs(chosen);
            return true;
        }

        if (refusal.Length > 0)
        {
            error = refusal;
            return false;
        }

        error = $"部署代理程序副本失败。已尝试：{string.Join("、", tried)}"
            + (failure.Length > 0 ? $"；最后一次报错：{failure}" : string.Empty)
            + "。若提示文件被占用，注销目标账户（其中的会话代理会随之结束）或重启后再试。";
        return false;
    }

    /// <summary>
    /// 给代理运行期数据目录（logs / runtime_stats）放开 BUILTIN\Users 完全控制，并让新建内容继承。
    ///
    /// 为什么需要：ProgramData 默认 ACL 只给了 Users「读 + 建新文件」，而文件归创建者所有
    /// （CREATOR OWNER）。多个账户共用同一份代理副本时，A 账户建的 last_abnormal_report.json
    /// 之类固定名文件，B 账户改不动 → 写统计抛 UnauthorizedAccessException。
    /// 代理本身还会按账户再分子目录（AppPaths.AgentMode），这里只是兜底，失败也不阻断部署。
    /// </summary>
    internal static void OpenAgentDataDirs(string agentDir)
    {
        foreach (var name in new[] { "logs", "runtime_stats" })
        {
            var dir = Path.Combine(agentDir, name);
            try
            {
                Directory.CreateDirectory(dir);

                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));

                new DirectoryInfo(dir).SetAccessControl(security);
            }
            catch
            {
                // 权限设置失败不阻断部署：按账户分家后通常已经够用
            }
        }
    }

    /// <summary>把若干说明拼成一句话（跳过空项）。</summary>
    private static string JoinNotes(List<string> notes)
    {
        var cleaned = new List<string>();
        foreach (var item in notes)
        {
            if (item.Length > 0)
            {
                cleaned.Add(item);
            }
        }

        return string.Join("；", cleaned);
    }

    /// <summary>用了备用目录就说一声，免得用户看到快捷方式指向 agent_b 犯嘀咕。</summary>
    private static string DescribeSlot(string slot) =>
        string.Equals(slot, AgentProgramDir, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $"首选副本目录被运行中的代理占用，已改用备用目录 {slot}";

    /// <summary>把主程序连同依赖铺到一个副本目录里。</summary>
    private static bool CopyPayload(string sourceDir, string targetDir, out string error)
        => CopyPayload(sourceDir, targetDir, null, out error);

    /// <summary>
    /// 同上，并写下「这一份是哪套实现」的标记。
    ///
    /// <para>标记必须在复制**之后**写：复制中途失败时目录里留着半套文件，
    /// 若标记已经落盘，下次部署会认为"实现对了"从而只做增量覆盖，
    /// 半套文件的缺漏就再也补不上。</para>
    /// </summary>
    private static bool CopyPayload(string sourceDir, string targetDir, string? impl, out string error)
    {
        error = string.Empty;

        try
        {
            Directory.CreateDirectory(targetDir);
            CopyDirectory(sourceDir, targetDir);

            if (impl is not null)
            {
                File.WriteAllText(
                    Path.Combine(targetDir, AgentImplMarkerName),
                    AgentImpls.Normalize(impl));
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 副本目录是不是被运行中的进程锁着（能不能覆盖）。
    ///
    /// 只看主程序一个文件就够：代理进程一跑起来，它的 exe 映像必然被持有，
    /// 而这个文件覆盖不了，整个部署就没有意义。只探一个也把对运行中代理的
    /// 干扰降到最低（探测要拿一次独占写句柄）。
    ///
    /// 两种文件名都要探：旧部署跑的是 <c>Yomori.exe</c>，新部署是 <c>Yomori.Agent.exe</c>，
    /// 升级当口可能正好是旧的那份在跑。
    /// </summary>
    internal static bool IsPayloadLocked(string dir)
    {
        foreach (var name in new[] { AgentExeName, LegacyAgentExeName })
        {
            var exe = Path.Combine(dir, name);
            if (!File.Exists(exe))
            {
                continue;
            }

            try
            {
                using var probe = new FileStream(exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 这个槽里的旧副本是不是「另一种形态」，需要整目录重建而不是覆盖。
    ///
    /// 判定只看主程序名：旧部署 = 主控端 exe 的整目录副本（<c>Yomori.exe</c> 在），
    /// 新部署 = 精简代理（<c>Yomori.Agent.exe</c> 在）。两者同名文件极少，
    /// 覆盖式更新会让旧形态独有的文件（WinUI / WindowsAppSDK / ONNX 那些）永久留存 ——
    /// 而这次改工程的全部目的就是把它们清掉。
    /// </summary>
    internal static bool NeedsShapeRebuild(string dir, string sourceExeName)
        => NeedsShapeRebuild(dir, sourceExeName, AgentImpls.DotNet);

    /// <summary>
    /// 副本目录要不要整目录重建。两个判据，任一成立就必须重建：
    ///
    /// <para>① 目录里没有本次要铺的主程序名 —— 空壳目录，或旧形态（<c>Yomori.exe</c>）。</para>
    ///
    /// <para>② 标记的实现与本次不符（P7）。两套载荷的 exe 同名，光看文件名分不出
    /// 目录里躺的是 .NET 那份还是 Rust 那份；不重建就会在 Rust 单文件目录里留下
    /// 一整套托管依赖，或者反过来让 Rust exe 与 .NET 的依赖混在一起，
    /// 体积与可观测性都说不清。缺失标记 = P7 之前的 .NET 部署，不与 Rust 冲突。</para>
    /// </summary>
    internal static bool NeedsShapeRebuild(string dir, string sourceExeName, string? impl)
    {
        var expected = Path.Combine(dir, sourceExeName);
        if (!File.Exists(expected))
        {
            return true;
        }

        return !string.Equals(ReadDeployedImpl(dir), AgentImpls.Normalize(impl), StringComparison.Ordinal);
    }

    /// <summary>
    /// 递归删除副本目录。先清只读属性：旧代理副本可能被 mt.exe 改写过资源，
    /// 个别文件带只读位，直接 Delete 会半途失败留下不完整的目录。
    /// </summary>
    private static bool TryDeleteDirectory(string dir, out string error)
    {
        error = string.Empty;

        try
        {
            if (!Directory.Exists(dir))
            {
                return true;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                    }
                }
                catch
                {
                    // 清不掉属性就让下面的删除自己报错，别在这里吞掉原因
                }
            }

            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            error = $"清空旧代理副本失败：{dir}\n{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 把常驻的旧代理送走，好让它占着的程序文件能被覆盖。
    ///
    /// 只在它空闲时动手：**正在执行任务就直接拒绝部署**（返回 false + 原因），
    /// 免得把用户跑了一半的活打断。跨会话 / 权限不足导致杀不掉不算错误 ——
    /// 调用方会退到备用副本目录，照样能部署成功。
    /// </summary>
    /// <param name="targetUser">目标账户，用于读它那路桥的状态。</param>
    /// <param name="note">成功时的说明（结束了几个进程）。</param>
    /// <param name="refusal">拒绝部署的原因。</param>
    private static bool StopAgentProcess(string? targetUser, out string note, out string refusal)
    {
        note = string.Empty;
        refusal = string.Empty;

        // 代理正在跑任务就别动它。它那路桥的目录按目标账户派生（见 RdpChannelPaths）。
        // "stopping" 也算忙：停止请求已收到、正在按三层顺序杀进程，
        // 这时候把代理杀掉，目标进程就没人收了（用户会看到"停了但游戏还在"）。
        var status = RdpBridge.For(RdpChannelPaths.Resolve(null, targetUser)).TryReadStatus();
        if (status is not null && status.Phase is "running" or "stopping")
        {
            // 光看 "running" 三个字不够：注销目标账户会把代理一起杀掉，而 status.json
            // 会永远停在最后一帧的 running（见 RdpModels 里那段说明）。要是就这么拦着，
            // 用户以后再也部署不了 —— 所以要求心跳也是新鲜的，才算真在跑任务。
            var heartbeat = RdpHeartbeat.Evaluate(status.UpdatedAt, status.Phase, DateTimeOffset.Now);
            if (heartbeat.Parsed && !heartbeat.IsStale)
            {
                var who = string.IsNullOrWhiteSpace(targetUser) ? "目标账户" : targetUser;
                var busy = status.Phase == "stopping" ? "正在按停止请求收尾" : "正在执行任务";
                refusal = $"{who} 的会话代理{busy}，现在部署会打断它。"
                    + "请等它彻底空下来，或先点「停止执行」，然后再部署。";
                return false;
            }
        }

        var killed = 0;
        foreach (var process in EnumerateAgentProcesses())
        {
            try
            {
                using (process)
                {
                    if (process.Id == Environment.ProcessId || !IsAgentProcess(process))
                    {
                        continue;
                    }

                    process.Kill();
                    process.WaitForExit(3000);
                    killed++;
                }
            }
            catch
            {
                // 单个进程杀不掉不影响整体：剩下的占用由备用目录兜住
            }
        }

        if (killed > 0)
        {
            note = $"已结束 {killed} 个正在运行的旧会话代理";
        }

        return true;
    }

    /// <summary>
    /// 代理副本里可能出现的进程名。
    ///
    /// 两个都要认：新部署跑 <c>Yomori.Agent.exe</c>，旧部署跑主控端那一份 <c>Yomori.exe</c>。
    /// 升级当口正是「旧的那份还在跑、新的要覆盖」的时刻，只认一个就会漏杀，
    /// 表现为「部署成功但重启后还是旧程序」。
    /// <para>⚠️ 按名字取到的进程**必须**再经 <see cref="IsAgentProcess"/> 按路径过滤：
    /// <c>Yomori</c> 这个名字也匹配用户正开着的主控端窗口，直接 Kill 就是把人家的界面干掉。</para>
    /// </summary>
    private static IEnumerable<Process> EnumerateAgentProcesses()
    {
        foreach (var name in new[] { "Yomori.Agent", "Yomori" })
        {
            Process[] batch;
            try
            {
                batch = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (var process in batch)
            {
                yield return process;
            }
        }
    }

    /// <summary>
    /// 这个进程是不是从代理副本目录里跑起来的。
    /// 加这道判断是为了别误杀用户另外开着的主控端窗口。
    /// </summary>
    private static bool IsAgentProcess(Process process)
    {
        try
        {
            var path = process.MainModule?.FileName;
            return !string.IsNullOrEmpty(path)
                && path.StartsWith(AgentPayloadRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // 读不到模块路径（跨会话且权限不足）时不敢乱杀，交给备用目录方案兜底
            return false;
        }
    }

    /// <summary>path 是否落在 root 目录之下（含等于）。</summary>
    private static bool IsUnder(string path, string root)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\');
        var fullRoot = Path.GetFullPath(root).TrimEnd('\\');

        return full.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>递归复制目录，跳过日志/配置这类运行时产物，避免把主控端的状态带过去。</summary>
    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var name = Path.GetFileName(file);

            // 运行时产物不复制：目标账户要自己生成
            if (name.Equals("config.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Copy(file, Path.Combine(targetDir, name), overwrite: true);
        }

        foreach (var directory in Directory.GetDirectories(sourceDir))
        {
            var name = Path.GetFileName(directory);

            // 日志和统计属于运行期数据，不搬
            if (name.Equals("logs", StringComparison.OrdinalIgnoreCase)
                || name.Equals("runtime_stats", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var child = Path.Combine(targetDir, name);
            Directory.CreateDirectory(child);
            CopyDirectory(directory, child);
        }
    }

    /// <summary>
    /// 把 Agent 注册成**登录自启任务计划**（ONLOGON + HIGHEST），目标账户登录后自动拉起Yomori代理。
    ///
    /// ❗❗ 为什么不能再用"公共启动目录快捷方式"——这是 app.manifest 改成
    ///     requireAdministrator 的直接后果，不是顺手重构：
    ///
    ///   requestedExecutionLevel 是**编译期静态**的，没法按参数豁免。而代理副本
    ///   （<see cref="EnsureAgentPayload"/>）是把主控端**整个目录原样复制**过去的同一个 exe，
    ///   manifest 一旦声明 requireAdministrator，代理也跟着被要求管理员权限。
    ///
    ///   快捷方式由 Explorer 在目标账户登录时拉起进程，此时**没有任何人能点 UAC** ——
    ///   代理就再也起不来。表现为"通道连上了但任务不执行"，而且极难定位：
    ///   部署环节一切正常、日志干净，只有任务就是不跑。
    ///
    ///   任务计划（/RL HIGHEST）正是微软给这种无人值守场景的正规做法：
    ///   它自己申请最高权限，**不触发 UAC 交互**，目标账户甚至不需要是管理员。
    /// </summary>
    /// <param name="message">结果说明。</param>
    /// <param name="bridgePath">桥目录；填了会写进任务参数，让 Agent 与主控端读写同一位置。</param>
    /// <param name="targetUser">目标账户，用于判断它的代理是不是正在执行任务。</param>
    /// <param name="agentPort">
    /// 该账户的代理端口（通道里的 <c>agent_port</c>）。给了就注册**计划任务**并以
    /// `--agent --connect:127.0.0.1:&lt;port&gt;` 拉起（最高权限）；没给就退回 `.lnk`
    /// 并明说"未提权"。端口写了就不能随便改 —— 换端口等于重新注册任务。
    /// </param>
    /// <param name="impl">
    /// 部署哪一套实现（<c>dotnet</c> / <c>rust</c>，见 <see cref="AgentImpls"/>）。<c>null</c> = .NET。
    ///
    /// <para>⚠️ Rust 载荷缺失时**直接失败**，绝不回退成"复制主控端整个目录"：
    /// 用户已经把开关拨到 Rust，回退等于静默把 .NET 那份又铺一遍，他看到的
    /// "部署成功"与"实际跑的是老实现"完全对不上，而两种实现的日志与状态长得几乎一样，
    /// 这种错很难在现场认出来。</para>
    /// </param>
    public static bool DeployAgent(
        out string message, string? bridgePath = null, string? targetUser = null, int agentPort = 0,
        string? impl = null)
    {
        message = string.Empty;
        impl = AgentImpls.Normalize(impl);

        // 顺手收掉改名前留下的旧自启项。放在最前面是因为它和"这次要不要重写自启项"无关：
        // 「新 lnk 已存在 → 保留不动」正是最常见的升级路径，而旧 lnk 恰好永远不会被那条路径碰到。
        //
        // P6：现在连**当前名**的 lnk 也要收掉。升级用户同时有 lnk 和计划任务 = 登录时起两个代理，
        // 抢同一路通道（IgnoreNew 只挡同一个任务，挡不住 lnk 拉起的那一份）。
        CleanupAllStartupShortcuts();

        // 代理载荷的来源有两种，优先用随包分发的精简版：
        //   ① <BaseDir>\agent\Yomori.Agent.exe —— 正式安装版 / CI 产物走这条。
        //      独立工程产出的纯后台程序，没有 WinUI / WindowsAppSDK / ONNX，
        //      约 73MB 而不是整套程序的 228MB（见 src/Yomori.Agent/Yomori.Agent.csproj）。
        //      P7 起 <c>agent_impl=rust</c> 改为取 <BaseDir>\agent-rust\（单文件、静态 CRT）。
        //   ② 没有 agent\ 子目录时回退旧行为：复制主控端整个目录、按 --rdp-agent 拉起
        //      Yomori.exe。开发期直接 dotnet build 就是这个情形（没有发布步骤就没有 agent\）。
        //      这只是兜底 —— 它正是这次要摆脱的 228MB，别把它当常态。
        var shippedAgentDir = ShippedAgentDirFor(impl);
        var shippedAgentExe = Path.Combine(shippedAgentDir, AgentExeName);
        var usingShippedAgent = File.Exists(shippedAgentExe);

        // Rust 载荷缺失 = 明确的配置错误，不许静默回退（见 impl 参数的说明）。
        if (!usingShippedAgent && AgentImpls.IsRust(impl))
        {
            message = $"配置要求部署 Rust 代理（agent_impl=rust），但安装目录下没有载荷：{shippedAgentExe}\n"
                + "要么这个版本还没随包带上 agent-rust\\，要么安装包不完整。"
                + "可以先把 agent_impl 改回 dotnet 并重新部署，或重新安装完整包。";
            return false;
        }

        var sourceExe = usingShippedAgent ? shippedAgentExe : Environment.ProcessPath;
        if (string.IsNullOrEmpty(sourceExe))
        {
            sourceExe = Path.Combine(AppPaths.BaseDir, LegacyAgentExeName);
        }

        if (!File.Exists(sourceExe))
        {
            message = $"找不到会话代理载荷：{sourceExe}\n"
                + $"安装目录下应有 {AgentImpls.ShippedDirName(impl)}\\{AgentExeName}；缺失说明安装包不完整，请重新安装。";
            return false;
        }

        // 关键一步：先把程序复制到所有用户都能读的公共目录。
        // 之前直接指向主控端 exe，目标账户没权限读那个目录，快捷方式静默失败，
        // 表现为"连上了但任务不执行"。
        if (!EnsureAgentPayload(sourceExe, targetUser, impl, out var exe, out var copyError, out var payloadNote))
        {
            message = copyError;
            return false;
        }

        // 提权这件事按载荷分两种，别混：
        //    ① 精简代理（Yomori.Agent.exe）：它自己的 manifest 就是 asInvoker，这里会直接
        //       判成「本就不要求管理员」，mt.exe 一次都不跑 —— 独立工程顺带削掉了
        //       这段「改不成就中止部署」的脆弱逻辑。
        //    ② 回退成全量副本时：代理就是主控端那个 exe，而主控端 manifest 是
        //       requireAdministrator（编译期静态，没法按参数豁免）。它由登录自启在目标账户
        //       登录时**无人值守**拉起，没人能点 UAC —— 不改写就永远起不来。
        //    两种情况都走同一个入口，让它自己判断现状，省得调用方维护分支。
        if (!TryDowngradeAgentManifest(exe, out var manifestNote))
        {
            message = $"{manifestNote}\n"
                + "代理副本的提权豁免没做成，为避免部署出一个起不来的代理，本次部署已中止。";
            return false;
        }

        if (!usingShippedAgent)
        {
            payloadNote = JoinNotes(new List<string>
            {
                payloadNote,
                "本次没有使用精简代理载荷（安装目录缺少 agent\\），已回退为复制整个程序目录"
            });
        }

        var notes = new StringBuilder();

        // 第一句就说清"这次铺的是哪一套实现"。切换 agent_impl 之后，两套实现的界面
        // 表现几乎一样，只有这句与版本号前缀（3.x = Rust / 2.x = .NET）能分辨，
        // 而部署结果是用户唯一一定会看到的地方。
        notes.Append($"代理实现：{AgentImpls.Display(impl)}");

        // 登录自启：**一次部署把所有通道的任务都建好**（2026-12-01 用户要求）。
        // 一条任务只承载一个代理进程，而每条通道各有自己的 agent_port，所以"多通道"
        // 必然是"多条任务"。以前这里只给当前选中的那一条通道注册，切到另一条通道后
        // 它永远没有自启，界面还会一直报"未开启登录自启"。
        var autoStart = RegisterAutoStartForAllChannels(exe, targetUser);

        if (autoStart.Registered.Count == 0)
        {
            // 一条都没建成（非管理员 / 端口未分配 / 被策略拦）：退回 .lnk 的单通道老办法。
            // 参数形状只有一个正确答案：--agent --connect:127.0.0.1:<port>。
            // .lnk 这条路以前写的是 --rdp-agent（文件桥时代），Rust 代理只认 --connect，
            // 拉起后立刻写一行「缺少 --connect」退出 —— 现象就是"装完、也启动了，代理永远离线"。
            var autoStartArguments = RdpTargets.BuildAgentAutoStartArguments(agentPort, bridgePath, impl);
            if (autoStartArguments is null)
            {
                notes.Append("登录自启未写入：拿不到可用的代理端口（Rust 代理必须带 --connect），"
                    + "先在通道页里连接一次通道，再点一次「部署会话代理」");
            }
            else if (!CreateStartupShortcut(exe, autoStartArguments, out var shortcutError))
            {
                message = shortcutError;
                return false;
            }
            else
            {
                notes.Append($"已写入登录自启项：{AgentShortcutPath}"
                    + "（只能承载一路通道；以管理员身份重新部署可改成按通道的计划任务）");
            }

            if (autoStart.Failures.Count > 0)
            {
                notes.Append("；").Append(string.Join("；", autoStart.Failures));
            }
        }
        else
        {
            // 任务才是唯一入口：同目录的 .lnk 留着会在每次登录时再拉一个代理抢同一路端口
            // （IgnoreNew 只挡同一个任务，挡不住快捷方式拉起的那一份）。
            CleanupAllStartupShortcuts();
            notes.Append($"已注册登录自启计划任务 {autoStart.Registered.Count} 条："
                + string.Join("、", autoStart.Registered));
            if (autoStart.Failures.Count > 0)
            {
                notes.Append("；部分通道未注册：").Append(string.Join("；", autoStart.Failures));
            }
        }

        if (manifestNote.Length > 0)
        {
            notes.Append("；").Append(manifestNote);
        }

        if (payloadNote.Length > 0)
        {
            notes.Append("；").Append(payloadNote);
        }

        if (IsOtherInstanceRunning())
        {
            notes.Append("；检测到还有其他Yomori进程在跑（多半是目标账户里那个常驻代理），"
                + "要让它换成新程序，需注销目标账户后重新连接");
        }

        message = notes.ToString();
        return true;
    }

    /// <summary>
    /// 只补「登录自启」这一项：副本必须已就位，且已存在的 .lnk 一律不动。
    ///
    /// <para>与 <see cref="DeployAgent"/> 的分工：那个会把整套代理副本重铺一遍，
    /// 而「副本在、只是自启项被删了」不该为此再搬运一次。这也是「开始执行前闸门」
    /// 在只缺自启时给用户点的那个动作。</para>
    ///
    /// <para>⚠️ 不重写已有自启项：它的参数里带着用户配的 <c>--bridge:</c>，
    /// 重写等于把桥目录改回默认值，远程通道会当场失效（与 <see cref="AutoDeployForInstall"/>
    /// 同一条纪律）。</para>
    /// </summary>
    /// <param name="bridgePath">指令桥目录；写进自启项参数，通常为设置页里保存的值。</param>
    /// <param name="message">结果说明（成功也可能带过程说明）。</param>
    /// <param name="agentPort">该账户的代理端口；给了就注册计划任务（提权版）。</param>
    /// <param name="targetUser">目标账户；决定任务挂在谁名下。</param>
    public static bool EnableAgentAutoStart(
        string? bridgePath, out string message, int agentPort = 0, string? targetUser = null)
    {
        message = string.Empty;

        var exe = FindDeployedAgentExeIn(AgentPayloadRoot);
        if (exe is null)
        {
            message = $"没有找到已部署的代理程序副本（{AgentPayloadRoot}）。\n"
                + "请先点「部署会话代理」，把程序副本铺好后再开启登录自启。";
            return false;
        }

        // P8.7：先按「配置里的所有通道」把任务补齐/覆盖一遍。
        // 覆盖是有意的 —— 端口改了、任务名加了通道后缀之后，旧任务要么连错端口，
        // 要么不会被任何判据认到，留着就是"看起来有自启、实际连不上"。
        var deployedImpl = ReadDeployedImpl(Path.GetDirectoryName(exe) ?? AgentProgramDir);
        var autoStart = RegisterAutoStartForAllChannels(exe, targetUser);

        if (autoStart.Registered.Count > 0)
        {
            // 任务在就把 .lnk 收掉，否则每次登录会起两个代理抢同一路端口
            CleanupAllStartupShortcuts();
            message = $"已注册登录自启计划任务 {autoStart.Registered.Count} 条："
                + string.Join("、", autoStart.Registered);
            if (autoStart.Failures.Count > 0)
            {
                message += "；部分通道未注册：" + string.Join("；", autoStart.Failures);
            }

            return true;
        }

        // 一条任务都没建成（非管理员 / 端口没分配 / 被策略拦）：退回 .lnk。
        // Rust 代理只认 --connect，拿不到端口时**不写**这个自启项 ——
        // 写一个注定起不来的，只会把「没自启」伪装成「自启了但连不上」。
        var fallbackArguments = RdpTargets.BuildAgentAutoStartArguments(agentPort, bridgePath, deployedImpl);
        var causes = autoStart.Failures.Count > 0
            ? $"\n（{string.Join("；", autoStart.Failures)}）"
            : string.Empty;

        if (fallbackArguments is null)
        {
            message = "登录自启未写入：拿不到可用的代理端口（Rust 代理必须带 --connect）。"
                + "\n先在通道页里连接一次通道，再点「部署会话代理」。" + causes;
            return false;
        }

        if (!CreateStartupShortcut(exe, fallbackArguments, out var error))
        {
            message = error + causes;
            return false;
        }

        message = $"已写入登录自启项：{AgentShortcutPath}（只能承载一路通道；"
            + "以管理员身份重新部署可改成按通道的计划任务）" + causes;
        return true;
    }

    /// <summary>
    /// 在副本候选槽里找已部署的代理主程序（只认新形态精简代理 Yomori.Agent.exe）。
    /// 路径可注入，供冒烟用临时目录断言；生产传 <see cref="AgentPayloadRoot"/>。
    /// </summary>
    internal static string? FindDeployedAgentExeIn(string payloadRoot)
    {
        if (string.IsNullOrWhiteSpace(payloadRoot))
        {
            return null;
        }

        foreach (var slot in new[]
                 {
                     Path.Combine(payloadRoot, "agent"),
                     Path.Combine(payloadRoot, "agent_b"),
                 })
        {
            var exe = Path.Combine(slot, AgentExeName);
            if (File.Exists(exe))
            {
                return exe;
            }

            // 没有随包 agent\ 时 DeployAgent 会回退成整目录复制的旧形态；
            // 自启项参数（--rdp-agent）两种形态通用，别让「只缺自启」时判成没部署。
            var legacy = Path.Combine(slot, LegacyAgentExeName);
            if (File.Exists(legacy))
            {
                return legacy;
            }
        }

        return null;
    }

    /// <summary>该账户对应的登录自启计划任务名（P6 起的主路径；不带通道后缀 = 迁移前形状）。</summary>
    public static string AgentTaskNameFor(string? user) => AgentAutoStartTask.TaskName(user);

    /// <summary>某条通道对应的登录自启任务名（带通道 id 后缀，P8.7 起每条通道一条）。</summary>
    public static string AgentTaskNameFor(string? user, string? channelId) =>
        AgentAutoStartTask.TaskName(user, channelId);

    /// <summary>代理回连的地址：恒为本机环回（主控监听在 127.0.0.1）。</summary>
    internal const string AgentConnectHost = RdpTargets.AgentLoopbackHost;

    /// <summary>
    /// 按「配置里的全部通道」注册登录自启计划任务 —— 一次部署覆盖所有通道（2026-12-01）。
    ///
    /// <para>为什么必须按通道分开：一条任务的命令行里只有一个 `--connect:host:port`，
    /// 而每条通道各有自己的 <c>agent_port</c>。以前这里只给"当前选中的那条通道"注册一条，
    /// 于是切到另一条通道后它永远没有自启，界面还会一直报「未开启登录自启」。</para>
    ///
    /// <para>降级理由逐条说出口（端口没分配 / 账户不在管理员组 / 被策略拦），
    /// 一条都没建成时调用方退回 `.lnk`。<c>schtasks /create</c> 返回成功不等于任务真的建成了，
    /// 所以每条都要 <see cref="AgentAutoStartTask.TryQuery"/> 复核一次
    /// （与「五步终止不信返回值」同一条纪律）。</para>
    /// </summary>
    /// <returns>registered 是给人看的「任务名 → 端口」，failures 是每条失败的原因。</returns>
    internal static (List<string> Registered, List<string> Failures) RegisterAutoStartForAllChannels(
        string exe, string? fallbackUser)
    {
        var registered = new List<string>();
        var failures = new List<string>();

        var targets = ConfiguredAutoStartTargets();
        if (targets.Count == 0)
        {
            // 配置里没有通道列表（老配置）：退回「当前通道一条」的老形状，
            // 但**不带**通道后缀 —— 那是迁移前已经存在的任务名，覆盖它才不会出现两个代理。
            var port = ResolveConfiguredAgentPort();
            if (port > 0)
            {
                targets.Add(new AgentAutoStartTask.AutoStartTarget(
                    fallbackUser ?? string.Empty, port, string.Empty));
            }
        }

        if (targets.Count == 0)
        {
            failures.Add("配置里没有可用的通道端口，未注册登录自启任务");
            return (registered, failures);
        }

        var workDir = Path.GetDirectoryName(exe) ?? AgentProgramDir;
        var elevateChecked = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in targets)
        {
            var label = $"{target.User}（{target.AgentPort}）";

            if (target.AgentPort <= 0)
            {
                failures.Add($"{label}：该通道还没有分配代理端口");
                continue;
            }

            if (!elevateChecked.TryGetValue(target.User, out var canElevate))
            {
                canElevate = CanElevateFor(target.User, out _);
                elevateChecked[target.User] = canElevate;
            }

            if (!canElevate)
            {
                failures.Add($"{label}：账户不在本机管理员组，`HighestAvailable` 对它无效");
                continue;
            }

            var arguments = RdpTargets.BuildAgentConnectArguments(AgentConnectHost, target.AgentPort);
            var ok = AgentAutoStartTask.TryRegister(
                         target.User, exe, arguments, workDir, target.ChannelId, out var error)
                     && AgentAutoStartTask.TryQuery(target.User, target.ChannelId);
            if (!ok)
            {
                failures.Add($"{label}：{(error.Length > 0 ? error : "注册返回成功但查不到任务")}");
                continue;
            }

            registered.Add($"{AgentAutoStartTask.TaskName(target.User, target.ChannelId)} → {target.AgentPort}");
        }

        // 迁移：删掉没有通道后缀的旧任务。它带着旧端口，留着会在每次登录时再拉起一个代理，
        // 和新任务抢同一路通道（`IgnoreNew` 只挡同名任务，挡不住另一条）。
        foreach (var user in targets.Select(t => t.User).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AgentAutoStartTask.TryDelete(user, out _);
        }

        // 配置里已经删掉的通道：它的任务不会再被任何地方引用，留着就是"看不见的第二个代理"。
        var keep = new HashSet<string>(
            targets.Select(t => AgentAutoStartTask.TaskName(t.User, t.ChannelId)),
            StringComparer.OrdinalIgnoreCase);
        foreach (var name in AgentAutoStartTask.EnumerateTaskNames())
        {
            if (!keep.Contains(name))
            {
                AgentAutoStartTask.DeleteByName(name);
            }
        }

        InvalidateAgentAutoStartCache();
        return (registered, failures);
    }

    /// <summary>
    /// 配置里的全部登录自启目标：每条**启用中**的通道一条。
    /// 读的是已保存的 config.json —— 与 <see cref="ResolveConfiguredAgentPort"/> 同一份来源，
    /// 保证"部署时写几条"和"预检时查几条"永远是同一组名字。
    /// </summary>
    internal static List<AgentAutoStartTask.AutoStartTarget> ConfiguredAutoStartTargets()
    {
        var targets = new List<AgentAutoStartTask.AutoStartTarget>();
        try
        {
            var config = ReadConfigFile();
            var rdp = config?.Rdp;
            if (rdp is null)
            {
                return targets;
            }

            foreach (var channel in rdp.Channels)
            {
                if (channel is null || !channel.Enabled || string.IsNullOrWhiteSpace(channel.User))
                {
                    continue;
                }

                targets.Add(new AgentAutoStartTask.AutoStartTarget(channel.User, channel.AgentPort, channel.Id));
            }

            if (targets.Count == 0 && !string.IsNullOrWhiteSpace(rdp.TargetUser))
            {
                targets.Add(new AgentAutoStartTask.AutoStartTarget(
                    rdp.TargetUser, rdp.TargetAgentPort, RdpChannel.LegacyDefaultId));
            }
        }
        catch
        {
            // 配置读不出来就当"没有目标"：调用方会退回单通道老形状或 .lnk
        }

        return targets;
    }

    /// <summary>
    /// 每条配置通道的登录自启任务是不是都**还在**。
    ///
    /// <para>判据从「有任何一条 YomoriAgent_ 任务」改成「每条通道各自那条任务都在」：
    /// 前者在"只注册了一条通道"的旧部署上会给出假阳性 —— 打开另一条通道就报未开启自启。</para>
    ///
    /// <para>5 秒缓存：这个方法会被界面刷新反复调用，每次 spawn 一条 `schtasks` 会把 UI 拖住。
    /// 部署/删除之后必须 <see cref="InvalidateAgentAutoStartCache"/>，否则界面上继续显示旧状态。</para>
    /// </summary>
    public static bool IsAgentAutoStartReady() => IsAgentAutoStartReady(out _);

    /// <inheritdoc cref="IsAgentAutoStartReady()"/>
    public static bool IsAgentAutoStartReady(out string missing)
    {
        lock (s_autoStartCacheGate)
        {
            if (s_autoStartCache is { } cached
                && (DateTime.UtcNow - cached.At).TotalSeconds < AutoStartCacheSeconds)
            {
                missing = cached.Missing;
                return cached.Ready;
            }
        }

        var ready = ComputeAutoStartReady(out missing);

        lock (s_autoStartCacheGate)
        {
            s_autoStartCache = (DateTime.UtcNow, ready, missing);
        }

        return ready;
    }

    private static bool ComputeAutoStartReady(out string missing)
    {
        missing = string.Empty;

        var targets = ConfiguredAutoStartTargets();
        if (targets.Count == 0)
        {
            // 没有通道列表就只能按老判据：任一任务或 .lnk 都算（升级用户还没重新部署）
            return AgentAutoStartTask.AnyTaskExists() || File.Exists(AgentShortcutPath);
        }

        var gaps = new List<string>();
        foreach (var target in targets)
        {
            if (!AgentAutoStartTask.TryQuery(target.User, target.ChannelId))
            {
                gaps.Add($"{target.User}（{target.AgentPort}）");
            }
        }

        missing = string.Join("、", gaps);
        return gaps.Count == 0;
    }

    public static void InvalidateAgentAutoStartCache()
    {
        lock (s_autoStartCacheGate)
        {
            s_autoStartCache = null;
        }
    }

    private static readonly object s_autoStartCacheGate = new();
    private static (DateTime At, bool Ready, string Missing)? s_autoStartCache;
    private const double AutoStartCacheSeconds = 5;

    /// <summary>
    /// 该账户能不能真的拿到管理员令牌。查不出来时**不拦部署**（只留一句说明）——
    /// 拦下来会让"账户名带域名/是 Microsoft 账户"这类正常情况部署不了；
    /// 而 `HighestAvailable` 在非管理员账户上本来也只是给普通令牌，不会更糟。
    /// </summary>
    private static bool CanElevateFor(string? user, out string note)
    {
        note = string.Empty;

        if (string.IsNullOrWhiteSpace(user))
        {
            note = "未指定目标账户，无法核对管理员身份；";
            return true;
        }

        var precheck = LocalGroupMembershipService.Inspect(user);
        if (!precheck.Plan.Allowed)
        {
            note = $"未能核对管理员身份（{precheck.Failure}）；";
            return true;
        }

        if (precheck.IsAlreadyMember == true)
        {
            return true;
        }

        note = $"账户「{user}」不在本机「{precheck.GroupName}」组，代理只能拿到普通权限；";
        return false;
    }

    /// <summary>
    /// 收掉**所有**登录自启快捷方式（含当前名）。
    ///
    /// <para>P6 的迁移纪律：升级用户可能同时留着 `.lnk` 和新注册的计划任务 ——
    /// 登录时两个一起拉起，两个代理抢同一路通道（`IgnoreNew` 只挡同一个任务，
    /// 挡不住快捷方式拉起的另一份）。所以铺任务之前必须把 `.lnk` 一并清掉。</para>
    /// </summary>
    private static void CleanupAllStartupShortcuts()
    {
        CleanupLegacyStartupShortcuts();

        try
        {
            if (File.Exists(AgentShortcutPath))
            {
                File.Delete(AgentShortcutPath);
            }
        }
        catch
        {
            // 删不掉（被占用 / 权限不够）：下一条登录最多多空试一次，不该让部署失败
        }
    }

    /// <summary>
    /// 删掉改名前留下的旧自启项（见 <see cref="LegacyStartupShortcutNames"/>）。
    ///
    /// 单文件删除，全程吞异常：删不掉（被占用 / 权限不够）最多让登录时多空试一次，
    /// 不该让「部署代理」整个失败 —— 那两件事的后果完全不在一个量级。
    /// </summary>
    private static void CleanupLegacyStartupShortcuts()
    {
        var directory = Path.GetDirectoryName(AgentShortcutPath);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        foreach (var name in LegacyStartupShortcutNames)
        {
            try
            {
                var stale = Path.Combine(directory, name);
                if (File.Exists(stale))
                {
                    File.Delete(stale);
                }
            }
            catch
            {
                // 忽略：见方法注释
            }
        }
    }

    /// <summary>
    /// 在公共启动目录写下代理自启项（所有账户登录时由 Explorer 拉起它）。
    ///
    /// 抽成独立方法是因为现在有两个调用方：手动部署（<see cref="DeployAgent"/>）与
    /// 安装时自动部署（<see cref="AutoDeployForInstall"/>）。两处的差别只在"要不要重写已有项"，
    /// 写快捷方式本身的手法必须完全一致 —— 分开写两份迟早会漂移（比如只在一处补了参数）。
    /// </summary>
    /// <param name="exe">代理主程序（已在公共副本目录里）。</param>
    /// <param name="arguments">启动参数，通常是 <c>--rdp-agent [--bridge:...]</c>。</param>
    /// <param name="error">失败原因（成功时为空串）。</param>
    private static bool CreateStartupShortcut(string exe, string arguments, out string error)
    {
        error = string.Empty;

        var shortcut = AgentShortcutPath;
        var directory = Path.GetDirectoryName(shortcut);
        if (!string.IsNullOrEmpty(directory))
        {
            // 公共启动目录只有管理员能写。这里必须自己接住异常，
            // 否则会以未处理异常的形式冒到 UI 线程之外（以前就是这样，失败了还看不出原因）。
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                error = $"无法写入公共启动目录：{directory}\n{ex.Message}";
                return false;
            }
        }

        var workDir = Path.GetDirectoryName(exe);
        var script = new StringBuilder()
            .AppendLine("$ws = New-Object -ComObject WScript.Shell")
            .AppendLine($"$sc = $ws.CreateShortcut('{shortcut.Replace("'", "''")}')")
            .AppendLine($"$sc.TargetPath = '{exe.Replace("'", "''")}'")
            .AppendLine($"$sc.Arguments = '{arguments.Replace("'", "''")}'")
            .AppendLine($"$sc.WorkingDirectory = '{(workDir ?? string.Empty).Replace("'", "''")}'")
            .AppendLine("$sc.Description = 'Yomori RDP 会话执行代理'")
            // 图标：直接取代理 exe 自己那张（ApplicationIcon 编译期嵌进 exe）。
            // 不设 IconLocation 时 .lnk 不带图标，任务管理器/启动文件夹里是个白纸图标；
            // 这里逗号后的 0 = 用 exe 里的第一个图标组。
            .AppendLine($"$sc.IconLocation = '{(exe + ",0").Replace("'", "''")}'")
            .AppendLine("$sc.Save()")
            .ToString();

        if (!RunPowerShell(script, out var shellError))
        {
            // 只有「写不进公共启动目录」才和权限有关。以前这里不分青红皂白地
            // 回一句「请以管理员身份运行Yomori后重试」，把文件占用之类的失败
            // 全说成权限问题，排查方向直接跑偏。现在原样带出真实报错。
            var hint = IsElevated
                ? "当前进程已经是管理员，因此这不是权限问题，请对照上面的具体报错。"
                : "当前进程不是管理员：写公共启动目录需要管理员权限。";

            error = $"创建启动项失败：{(shellError.Length > 0 ? shellError : "PowerShell 未给出错误信息")}\n"
                + $"启动项路径：{shortcut}\n{hint}";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 已部署的副本是不是与随包载荷**同一个代理版本**（判据是版本号，不是文件内容）。
    ///
    /// <para>【为什么改成只看版本号】（2026-10-30 决定）</para>
    /// 代理端有独立版本号（<see cref="AgentVersionInfo"/>，起始 2.0.0），每次发版由人决定
    /// 要不要动它。判据跟着它走，语义才是「代理没更新就不替换」——以前比内容哈希，
    /// 结果是「主程序装一次就把 73MB 代理副本重铺一遍」，哪怕代理一个字节没变。
    ///
    /// <para>【代价，写在这里免得以后有人当成 bug】</para>
    /// 改了代理代码却忘了给 <c>&lt;AgentVersion&gt;</c> +1，升级后代理不会替换。
    /// 这是刻意的取舍：宁可漏一次（用户会看到新功能没生效，重新点一次部署即可），
    /// 也不要为了兜住这种情况，把每次安装都变成一次 73MB 的搬运。
    /// 冒烟里有一条断言盯着版本号存在，CI 也把它传进安装包。
    ///
    /// <para>【读不到版本号时一律判「不最新」】</para>
    /// 老载荷（本改动之前编出来的 exe）没有这个版本号，只能替换一次；
    /// 复制过程中被截断/权限异常同理 —— 宁可多做一次，不可留下来路不明的旧代理。
    /// </summary>
    public static bool IsAgentPayloadCurrent() => IsAgentPayloadCurrent(null);

    /// <summary>
    /// 同上，按实现判。两套载荷的判据**不同**，不能共用一套：
    ///
    /// <para>· <c>dotnet</c>：比文件版本资源里的 <c>&lt;AgentVersion&gt;</c>（上面那段说明）。</para>
    ///
    /// <para>· <c>rust</c>：Rust 产物**没有 VERSIONINFO 资源**（没接 <c>build.rs</c> 嵌 rc，
    /// 静态 CRT 也不需要），<c>FileVersionInfo</c> 读出来是空串 —— 拿它判会恒 false，
    /// 每次安装都重铺一遍（288KB 虽然不贵，但"装一次就替换一次"会让安装日志每天都报更新）。
    /// 所以改比**整文件 SHA-256**：Rust 构建产物字节稳定（<c>opt-level=z</c> + <c>lto=fat</c>
    /// 下同一份源码同一份工具链产出同一份二进制），比内容正是"是不是同一份构建"的原义。</para>
    /// </summary>
    public static bool IsAgentPayloadCurrent(string? impl)
    {
        impl = AgentImpls.Normalize(impl);

        var shippedExe = Path.Combine(ShippedAgentDirFor(impl), AgentExeName);
        if (!File.Exists(shippedExe))
        {
            return false;
        }

        if (AgentImpls.IsRust(impl))
        {
            foreach (var slot in PayloadSlotDirs())
            {
                // 标记不符（目录里那套不是 Rust）直接跳过：形态重建交给 EnsureAgentPayload。
                if (!string.Equals(ReadDeployedImpl(slot), AgentImpls.Rust, StringComparison.Ordinal))
                {
                    continue;
                }

                if (AgentPayloadIdentity.Matches(shippedExe, Path.Combine(slot, AgentExeName)))
                {
                    return true;
                }
            }

            return false;
        }

        var shippedVersion = ReadAgentExeVersion(shippedExe);
        if (shippedVersion.Length == 0)
        {
            return false;
        }

        foreach (var slot in PayloadSlotDirs())
        {
            var deployedVersion = ReadAgentExeVersion(Path.Combine(slot, AgentExeName));
            if (deployedVersion.Length > 0 && AgentVersionInfo.Same(shippedVersion, deployedVersion))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 读一个代理 exe 的版本号（规范化成 <c>2.0.0</c> 这种形状）。读不到返回空串。
    ///
    /// <para>读的是**文件版本资源**而不是程序集元数据：安装器（Inno 的
    /// <c>GetVersionNumbersString</c>）与主控端要能按同一口径判断，
    /// 而安装器根本读不到托管程序集属性。两处数值来自 csproj 同一个属性，不会漂移。</para>
    /// </summary>
    public static string ReadAgentExeVersion(string exePath)
    {
        try
        {
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                return string.Empty;
            }

            return AgentVersionInfo.Normalize(FileVersionInfo.GetVersionInfo(exePath).FileVersion);
        }
        catch
        {
            // 文件被独占到读不出属性：当作没有版本号（调用方会判「需要替换」）
            return string.Empty;
        }
    }

    /// <summary>
    /// 安装程序在文件铺完后调用（<c>Yomori.exe --deploy-agent</c>）：把随包的代理载荷
    /// 部署到公共目录，让目标账户登录后立刻就能跑代理，不必等用户进程序点一次「部署会话代理」。
    ///
    /// 与 <see cref="DeployAgent"/> 刻意的两点不同：
    ///
    /// <para>① <b>已有自启项一律不动。</b>自启项的参数里带着 <c>--bridge:</c>，那是用户在
    /// 「通道管理」里配的（远程主机共享目录）。安装器不知道通道配置，重写它等于把桥目录
    /// 改回默认值 —— 远程通道当场失效，而且现象是"装了个新版本就再也不执行任务了"。
    /// 只有压根没有自启项时（全新安装，或"卸载后重装"）才新建，参数从 config.json 里
    /// 能唯一确定的 bridge_path 取，取不到就用默认（与手动部署在干净配置下完全一致）。</para>
    ///
    /// <para>② <b>不杀正在执行任务的代理。</b>安装是无人值守的，用户可能只是在装新版本；
    /// 这时把别人跑了一半的活打断不可接受。是否安全由调用方（<c>AgentAutoDeploy</c>）
    /// 先用桥状态确认，这里只负责搬运（<see cref="EnsureAgentPayload"/> 对"文件被占用"
    /// 本来就有退到备用目录的降级，不会硬来）。</para>
    /// </summary>
    /// <param name="message">结果说明（成功也可能带过程说明）。</param>
    public static bool AutoDeployForInstall(out string message, string? impl = null)
    {
        message = string.Empty;
        impl = AgentImpls.Normalize(impl);

        // 与手动部署同一个理由：旧自启项要在**任何分支之前**收掉，
        // 否则「已有自启项 → 原样保留」这个分支会连带把旧 lnk 也一起保留下来。
        CleanupLegacyStartupShortcuts();

        var shippedExe = Path.Combine(ShippedAgentDirFor(impl), AgentExeName);
        if (!File.Exists(shippedExe))
        {
            message = $"安装目录下缺少代理载荷：{shippedExe}\n"
                + $"安装包不完整（应当随包带上 {AgentImpls.ShippedDirName(impl)}\\ 子目录），请重新安装。";
            return false;
        }

        // targetUser 传 null：安装时不知道（也不该猜）目标账户。
        // 它的作用只是"部署前看看那一路桥上的代理是不是正忙着" —— 那件事由调用方
        // 扫全部桥统一做，比按一个猜出来的账户名查更准。
        if (!EnsureAgentPayload(shippedExe, null, impl, out var exe, out var copyError, out var payloadNote))
        {
            message = copyError;
            return false;
        }

        // 部署完如果还有代理进程活着，说明旧程序仍在内存里跑（部署换了磁盘上的文件，
        // 但进程不会自己换成新版）。这句话在安装日志里很关键：用户升级完发现"版本号变了、
        // 代理行为没变"时，能从这里知道要先注销目标账户。
        var runningNote = IsOtherInstanceRunning()
            ? "；检测到还有Yomori进程在跑（多半是目标账户里那个常驻代理），"
              + "要让它换成新程序，需注销目标账户后重新连接"
            : string.Empty;

        // 安装日志里必须能看出"这次铺的是哪一套"：切换 agent_impl 之后两套实现的
        // 现场表现几乎一致，只有版本号前缀（3.x = Rust / 2.x = .NET）能分辨。
        var implNote = $"代理实现：{AgentImpls.Display(impl)}（agent_impl={impl}）";

        // 安装期不知道目标账户，端口与桥目录都只能从 config.json 推。
        var agentPort = ResolveConfiguredAgentPort();
        var installUser = Environment.UserName;
        var bridgePath = ResolveConfiguredBridgePath();
        var autoStartArguments = RdpTargets.BuildAgentAutoStartArguments(agentPort, bridgePath, impl);

        if (AgentAutoStartTask.AnyTaskExists() || File.Exists(AgentShortcutPath))
        {
            string keep;
            if (AgentAutoStartTask.AnyTaskExists())
            {
                // 任务在（P6 主路径，参数已是 --connect 形状）。同目录的 .lnk 必须收掉：
                // 留着会在每次登录再拉一个代理，和任务抢同一路端口。
                CleanupAllStartupShortcuts();
                keep = $"自启任务已存在，保留原有参数未改动（{AgentTaskNameFor(installUser)}）";
            }
            else if (AgentImpls.IsRust(impl) && autoStartArguments is not null
                     && CreateStartupShortcut(exe, autoStartArguments, out _))
            {
                // 只剩 .lnk：Rust 实现下它极可能还是 --rdp-agent 时代的形状。那一份
                // 拉起来就退出（startup_error.log：缺少 --connect），必须按当前端口重写。
                keep = "旧登录自启项的参数已过期（缺 --connect），已按当前通道重写";
            }
            else
            {
                keep = "自启项已存在，保留原有参数未改动";
            }

            message = payloadNote.Length > 0
                ? $"代理程序副本已更新（{payloadNote}）；{keep}；{implNote}{runningNote}"
                : $"代理程序副本已是最新；{keep}；{implNote}{runningNote}";
            return true;
        }

        // P8.7：安装期一次把配置里**所有通道**的任务都建好。安装器是管理员身份，
        // 这是唯一一次"不需要用户再点一下"的机会；以前这里只登记当前账户一条，
        // 用户换了通道就要等下次手动部署，期间界面一直报「未开启登录自启」。
        var autoStart = RegisterAutoStartForAllChannels(exe, installUser);
        var autoStartCauses = autoStart.Failures.Count > 0
            ? string.Join("；", autoStart.Failures)
            : string.Empty;

        if (autoStart.Registered.Count > 0)
        {
            CleanupAllStartupShortcuts();
            message = $"已注册登录自启计划任务 {autoStart.Registered.Count} 条："
                + string.Join("、", autoStart.Registered)
                + (autoStartCauses.Length > 0 ? $"；部分通道未注册：{autoStartCauses}" : string.Empty)
                + $"；{implNote}"
                + (payloadNote.Length > 0 ? $"（{payloadNote}）" : string.Empty)
                + runningNote;
            return true;
        }

        if (autoStartArguments is null)
        {
            // 端口拿不到（多通道且配置里没有默认端口）→ 宁可不写自启项，也不写一个起不来的。
            message = "代理程序副本已更新，但登录自启未写入：拿不到可用的代理端口"
                + "（Rust 代理必须带 --connect）。安装完成后在通道页里连接一次通道，"
                + $"再点「部署会话代理」即可。{implNote}" + runningNote;
            return true;
        }

        if (!CreateStartupShortcut(exe, autoStartArguments, out var createError))
        {
            message = createError + (autoStartCauses.Length > 0 ? $"\n（{autoStartCauses}）" : string.Empty);
            return false;
        }

        var note = $"已写入登录自启项（端口 {agentPort}，即默认通道；目标账户登录后自动启动代理）。";

        if (autoStartCauses.Length > 0)
        {
            note += $"；{autoStartCauses}";
        }

        message = payloadNote.Length > 0
            ? $"{note}（{payloadNote}）；{implNote}{runningNote}"
            : $"{note}；{implNote}{runningNote}";
        return true;
    }

    /// <summary>
    /// 从已保存的 config.json 里找出"能唯一确定"的指令桥目录，供安装时重建自启项用。
    ///
    /// 为什么要读配置：自启项的参数带着 <c>--bridge:</c>，而安装器重装/升级时会把旧的
    /// 自启项清掉（卸载器只认安装时登记过的文件，自启项不在其中，但本产品自己的
    /// 卸载清理会删）。这时若一律按"无 --bridge"重建，配了共享目录的通道就静默失效。
    ///
    /// 规则保守到只做"不会猜错"的事：把所有通道的 bridge_path 收集起来，
    ///   · 一个非空都没有 → 返回 null（本机环回场景，默认就够）；
    ///   · 只有一个不同取值 → 用它；
    ///   · 有多个不同取值 → 返回 null 并在日志里说明（公共自启项本来就只有一个快捷方式，
    ///     多通道不同桥这种配置，任何自动选择都是在替用户瞎决定）。
    /// 任何异常（文件损坏、字段缺失）都退回 null —— 安装过程绝不能因读配置而中断。
    /// </summary>
    /// <returns>bridge_path；无法唯一确定时为 null。</returns>
    private static string? ResolveConfiguredBridgePath()
    {
        try
        {
            var config = ReadConfigFile();
            if (config?.Rdp is null)
            {
                return null;
            }

            var candidates = new List<string>();
            void Consider(string? value)
            {
                var text = (value ?? string.Empty).Trim();
                if (text.Length > 0
                    && !candidates.Exists(c => string.Equals(c, text, StringComparison.OrdinalIgnoreCase)))
                {
                    candidates.Add(text);
                }
            }

            Consider(config.Rdp.BridgePath);
            foreach (var channel in config.Rdp.Channels)
            {
                Consider(channel.BridgePath);
            }

            return candidates.Count == 1 ? candidates[0] : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 安装期能确定的代理端口：**默认通道那一路**（<c>rdp.target_agent_port</c>，
    /// Sanitize 后必在 23200–23999 内）。
    ///
    /// <para>【为什么不再要求「全表唯一」】原来的规则是"所有通道的 agent_port 取值唯一才用"，
    /// 多通道配置下必然不唯一 → 恒返回 0 → 自启只能降级成 <c>.lnk</c>，
    /// 而那条降级路径写的是 `--rdp-agent`（P0.5 之前），Rust 代理拉起来就退出。
    /// 现场因此变成「装完、也启动了，代理永远离线」，且安装日志写着「已完成」。</para>
    ///
    /// <para>登录自启本质上只承载**一个**代理进程，也就只能连一路；选默认通道是唯一
    /// 说得通的口径。其余通道请在通道页里各自连接（那条路会把端口传给部署逻辑，
    /// 见 <see cref="DeployAgent"/> 的 <c>agentPort</c> 参数）。这条限制要写进结果文案，
    /// 不能让人以为"自启了 = 所有通道都会自己连上"。</para>
    /// </summary>
    private static int ResolveConfiguredAgentPort()
    {
        try
        {
            var config = ReadConfigFile();
            if (config?.Rdp is null)
            {
                return 0;
            }

            var port = config.Rdp.TargetAgentPort;
            return port is >= RdpConfig.AgentPortStart and <= RdpConfig.AgentPortEnd ? port : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static AppConfig? ReadConfigFile()
    {
        var path = AppPaths.ConfigPath;
        if (!File.Exists(path))
        {
            return null;
        }

        var json = File.ReadAllText(path, Encoding.UTF8);
        return System.Text.Json.JsonSerializer.Deserialize<AppConfig>(
            json,
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
    }

    /// <summary>
    /// 把代理副本那份 exe 的内嵌 manifest 从 requireAdministrator 改回 asInvoker。
    ///
    /// 为什么非做不可：主控端要管理员（双击即弹 UAC，是用户要的行为），
    /// 代理**绝对不能**要 —— 它无人值守自启，弹 UAC 就等于永远起不来。
    /// 同一个 exe 同一份 manifest 改不了，所以只能在铺完副本后**就地改写**它的资源。
    ///
    /// 做法：mt.exe -manifest &lt;asInvoker 版&gt; -outputresource:&lt;exe&gt;#1。
    /// mt.exe 随 Microsoft.Windows.SDK.BuildTools 一起装，构建机上必有；
    /// 本机则在 Windows SDK 常见位置找。两条路都找不到 → 返回失败并中止部署，
    /// 绝不"先部署上去再说" —— 那会留下一个连上了却从不执行任务的代理，比部署失败更难查。
    ///
    /// ✅ 已实测（2026-10-06，440KB 的 Release 产物）：
    ///   · exit code 0，manifest 确实从 requireAdministrator 变成 asInvoker
    ///     （反向 -inputresource 抽出来核对过）
    ///   · 资源类型表前后一致 [RT_ICON(3), RT_GROUP_ICON(14), 16, 24]，
    ///     图标与组图标都还在 —— **不会丢图标**
    ///   · 文件从 440KB 变 312KB：这是 mt.exe 按默认对齐重写了整个 .rsrc 节，
    ///     **不是资源丢失**。别看到体积缩水就以为改坏了。
    /// </summary>
    /// <param name="note">实际做了什么（成功时也会说明"本就已是不提权"），失败时是原因。</param>
    /// <returns>false 表示没做成，调用方必须中止部署。</returns>
    private static bool TryDowngradeAgentManifest(string exe, out string note)
    {
        note = string.Empty;

        try
        {
            // 先看现状：已经是 asInvoker、或压根没声明要管理员，都不用动。
            var bytes = File.ReadAllBytes(exe);
            var asIsInvoker = System.Text.Encoding.UTF8.GetString(bytes).Contains("asInvoker", StringComparison.Ordinal);
            var wantsAdmin = System.Text.Encoding.UTF8.GetString(bytes).Contains("requireAdministrator", StringComparison.Ordinal);

            if (!wantsAdmin)
            {
                // P7：Rust 载荷没有嵌入 manifest（没有 build.rs 嵌 rc），两个标记都不含。
                // 没有 requestedExecutionLevel 的 exe 按 Windows 默认就是 asInvoker ——
                // 这种情况**绝不能**再让 mt.exe 去写一份：它会整段重写 .rsrc，
                // 而这份 exe 本就没有资源目录，改写的唯一结果是多出一个我们不需要的 manifest，
                // 顺带把"文件字节变了"这件事混进部署日志里。
                note = asIsInvoker
                    ? "代理副本本就不要求管理员"
                    : "代理副本没有声明 requireAdministrator（默认 asInvoker），无需改写";
                return true;
            }

            var mt = FindMtExe();
            if (string.IsNullOrEmpty(mt))
            {
                note = "找不到 mt.exe（Windows SDK 资源工具），无法改写代理副本的 manifest。"
                    + "请安装 Microsoft.Windows.SDK.BuildTools 后重试。";
                return false;
            }

            var manifestPath = WriteAgentManifestFile();
            if (manifestPath.Length == 0)
            {
                note = "无法写出代理专用的 asInvoker manifest 临时文件。";
                return false;
            }

            try
            {
                // -outputresource:<exe>;#1 —— 覆盖资源 ID 1（应用清单固定就是 1）。
                // ⚠️ 必须用 ArgumentList：手工拼字符串会被 .NET 再转义一次，
                //    路径里的反斜杠会把参数拆碎（当年 schtasks 的 /TR 就这么丢过参数，
                //    见 memory/2026-09-25.md 阶段十五）。
                //    但注意 ArgumentList **只保证"一个元素 = 一个 argv"**，
                //    拼错参数形状它救不了 —— 见下面关于 `#1` 的说明。
                var psi = new ProcessStartInfo(mt)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };

                psi.ArgumentList.Add("-manifest");
                psi.ArgumentList.Add(manifestPath);
                // 🔑🔑 `-outputresource:<exe>;#1` 必须作为**一个**参数传给 mt.exe。
                //
                // 错在哪：早先写成两个参数
                //     ArgumentList.Add($"-outputresource:{exe}");
                //     ArgumentList.Add("#1");            // <-- 独立参数
                // mt.exe 于是把 `#1` 当成未知选项：
                //     mt.exe : command line error c1010007: Unexpected/Unknown option "#1".
                // 退出码 31，整个代理部署被中止（"为避免部署出起不来的代理，本次部署已中止"）。
                //
                // ⚠️ `ArgumentList` 只保证"每个元素作为一个参数传给子进程"，
                //   **不保证 mt.exe 自己会把它当一个选项值** —— 拼错的是参数本身的形状，
                //   不是转义问题。所以"用 ArgumentList 就不会再拆参数"这个说法只对了一半：
                //   它解决的是 .NET 二次转义（路径里的反斜杠/分号），解决不了语义拼写。
                //
                // ✅ 实测（2026-10-07，440320 字节的 Release 产物，本机 mt.exe 10.0.26100.0）：
                //     写法 A（分开）：exit=31，c1010007，manifest 未改写
                //     写法 B（合并）：exit=0，回读 -inputresource 得 level="asInvoker"
                //   B 的体积 440320 -> 312320，这是 mt.exe 按默认对齐重写整个 .rsrc 节，
                //   **不是资源丢失**（见方法头注释）。
                psi.ArgumentList.Add($"-outputresource:{exe};#1");

                using var process = Process.Start(psi);
                if (process is null)
                {
                    note = "无法启动 mt.exe。";
                    return false;
                }

                var stdout = process.StandardOutput.ReadToEnd();
                var stderr = process.StandardError.ReadToEnd();
                process.WaitForExit();

                if (process.ExitCode != 0)
                {
                    note = $"mt.exe 改写代理 manifest 失败（exit {process.ExitCode}）："
                        + (stderr.Length > 0 ? stderr.Trim() : stdout.Trim());
                    return false;
                }
            }
            finally
            {
                // 临时 manifest 用完即删，别留在公共目录里让人摸不着头脑。
                try
                {
                    if (manifestPath.Length > 0 && File.Exists(manifestPath))
                    {
                        File.Delete(manifestPath);
                    }
                }
                catch
                {
                    // 删不掉不算失败，文件在副本目录里，下次部署会覆盖
                }
            }

            note = "已把代理副本的 manifest 改回 asInvoker（主控端保持 requireAdministrator 不变）";
            return true;
        }
        catch (Exception ex)
        {
            note = $"改写代理 manifest 时出错：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 找 mt.exe（Windows SDK 的资源工具，用来改 exe 内嵌 manifest）。
    ///
    /// 优先用 NuGet 缓存里随 Microsoft.Windows.SDK.BuildTools 装的那份 ——
    /// 版本与构建时一致，最可靠；找不到再退回 Windows SDK 的默认安装位置。
    ///
    /// ⚠️ 必须**按当前进程架构筛掉其它架构的 mt.exe**：那个包里同时躺着
    ///    arm64 / x64 / x86 三个 mt.exe，而目录枚举不保证先给哪个。
    ///    命中 arm64 的那份就会以"BadImageFormatException"失败，
    ///    或者更糟：恰好在 ARM64 机器上部署时挑到 x86 的，静默出错。
    ///    程序集本身是 x64（csproj 的 PlatformTarget），所以按 ProcessArchitecture 选最稳。
    /// </summary>
    private static string FindMtExe()
    {
        var wanted = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

        // ① NuGet 包缓存：…\microsoft.windows.sdk.buildtools\<版本>\bin\<版本>\<arch>\mt.exe
        var nugetRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

        if (Directory.Exists(nugetRoot))
        {
            var pkgDir = Path.Combine(nugetRoot, "microsoft.windows.sdk.buildtools");
            if (Directory.Exists(pkgDir))
            {
                var candidate = Directory.GetDirectories(pkgDir)
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                    .SelectMany(d => SafeEnumerateMtExe(d))
                    .FirstOrDefault(p => PathMatchesArchitecture(p, wanted));

                if (!string.IsNullOrEmpty(candidate))
                {
                    return candidate;
                }
            }
        }

        // ② Windows SDK 默认位置：C:\Program Files (x86)\Windows Kits\10\bin\<ver>\<arch>\mt.exe
        var kits = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "bin");

        if (Directory.Exists(kits))
        {
            var candidate = Directory.GetDirectories(kits)
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .SelectMany(d => SafeEnumerateMtExe(d))
                .FirstOrDefault(p => PathMatchesArchitecture(p, wanted));

            if (!string.IsNullOrEmpty(candidate))
            {
                return candidate;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// mt.exe 的路径里，架构那一层目录名要跟当前进程架构对得上。
    ///
    /// 认三种写法：目录名本身就是 arch（…\x64\mt.exe）、含 arch 的 bin 子目录，
    /// 以及万一路径里压根没有 arch 段（保守放行，让 mt.exe 自己去报错）。
    /// </summary>
    private static bool PathMatchesArchitecture(string mtPath, string wanted)
    {
        var dir = Path.GetDirectoryName(mtPath);
        if (string.IsNullOrEmpty(dir))
        {
            return false;
        }

        var leaf = Path.GetFileName(dir).ToLowerInvariant();
        if (leaf.Length > 0 && !char.IsDigit(leaf[0]) && !leaf.StartsWith("v", StringComparison.Ordinal))
        {
            // 末级目录名不是版本号也不是纯数字 → 它就是架构目录（x64 / x86 / arm64）
            return leaf == wanted;
        }

        var parent = Path.GetDirectoryName(dir);
        return !string.IsNullOrEmpty(parent)
            && string.Equals(Path.GetFileName(parent), wanted, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> SafeEnumerateMtExe(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "mt.exe", SearchOption.AllDirectories);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 写一份 asInvoker 版的 manifest 到代理副本目录，返回路径（失败返回空串）。
    /// </summary>
    private static string WriteAgentManifestFile()
    {
        var target = Path.Combine(
            Path.GetDirectoryName(AgentProgramPath) ?? AgentPayloadRoot, AgentManifestFileName);

        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
            + "<assembly manifestVersion=\"1.0\" xmlns=\"urn:schemas-microsoft-com:asm.v1\">\n"
            + "  <assemblyIdentity version=\"1.0.0.0\" name=\"Yomori.app\" />\n"
            + "  <trustInfo xmlns=\"urn:schemas-microsoft-com:asm.v2\">\n"
            + "    <security>\n"
            + "      <requestedPrivileges xmlns=\"urn:schemas-microsoft-com:asm.v3\">\n"
            + "        <!-- 代理专用：不要求管理员。代理由公共启动目录快捷方式无人值守拉起，\n"
            + "             弹 UAC 就等于永远起不来。内容与主控端 app.manifest 的差别仅在此行。 -->\n"
            + "        <requestedExecutionLevel level=\"asInvoker\" uiAccess=\"false\" />\n"
            + "      </requestedPrivileges>\n"
            + "    </security>\n"
            + "  </trustInfo>\n"
            + "</assembly>\n";

        try
        {
            // ASCII 写法：manifest 解析器对编码敏感，且这里没有任何需要非 ASCII 的内容。
            File.WriteAllText(target, xml, new System.Text.UTF8Encoding(false));
            return target;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>当前进程是否以管理员身份运行（写公共启动目录、放行防火墙都需要）。</summary>
    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 除本进程外，是否还有别的Yomori进程在跑 —— 通常是目标账户里那个常驻的会话代理。
    /// 部署完新副本后，这个旧进程仍然是旧程序（文件已加载进内存），只有注销重登才会换新。
    /// </summary>
    public static bool IsOtherInstanceRunning()
    {
        try
        {
            foreach (var process in EnumerateAgentProcesses())
            {
                using (process)
                {
                    if (process.Id != Environment.ProcessId)
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // 查不到就算了，这只是给用户的提示信息
        }

        return false;
    }

    public static bool RemoveAgent(out string message)
    {
        var problems = new List<string>();

        // ① 先删计划任务。顺序不能换：任务还在时删副本目录会被"正在运行"顶住，
        //    而且任务计划可能在删的过程中把代理又拉起来一次。
        var taskProblem = AgentAutoStartTask.DeleteAll();
        if (taskProblem.Length > 0)
        {
            problems.Add($"删除登录自启任务失败：{taskProblem}");
        }

        // ② 旧的快捷方式（迁移期可能还留着，P6 之前部署的机器都是它）
        try
        {
            if (File.Exists(AgentShortcutPath))
            {
                File.Delete(AgentShortcutPath);
            }
        }
        catch (Exception ex)
        {
            problems.Add($"删除启动项快捷方式失败：{ex.Message}");
        }

        // ③ 桥目录里**属于我们自己的固定文件**，含 agent.key
        problems.AddRange(CleanupBridgeArtifacts());

        // ④ 程序副本（可能有首选 + 备用两份），免得公共目录里留着旧文件
        foreach (var slot in PayloadSlotDirs())
        {
            if (!Directory.Exists(slot))
            {
                continue;
            }

            try
            {
                Directory.Delete(slot, recursive: true);
            }
            catch (Exception ex)
            {
                // 代理还常驻着就会这样：文件被占用，删不掉。
                // 这次先留着（注销目标账户后就能删），不算致命。
                problems.Add($"{slot} 正被运行的进程占用，未能删除：{ex.Message}");
            }
        }

        if (problems.Count == 0)
        {
            message = "已移除 RDP 会话代理的登录自启任务、程序副本与代理密钥。";
            return true;
        }

        message = "已处理；" + string.Join("；", problems)
            + "。注销目标账户后重试一次即可清干净。";
        return false;
    }

    /// <summary>
    /// 删掉桥目录里属于本产品的固定文件。
    ///
    /// <para>为什么必须删 <c>agent.key</c>：它是通道密码派生出来的密钥，留在盘上等于把一份
    /// 长期有效的凭据放在公共目录。ACL 只挡普通用户 —— 管理员和后续任何提权程序都读得到；
    /// 而卸载之后用户可能已经改了密码，甚至这个账户已经删了。</para>
    ///
    /// <para>⚠️ 只删下列**固定文件名**，绝不 `DelTree` 整个 `rdp\&lt;slug&gt;\`：
    /// 那底下还有 `screenshots\`、运行日志等可能被用户当资料的东西。</para>
    /// </summary>
    private static List<string> CleanupBridgeArtifacts()
    {
        var problems = new List<string>();

        string root;
        try
        {
            root = RdpChannelPaths.BridgeRoot();
        }
        catch (Exception ex)
        {
            problems.Add($"定位桥目录失败：{ex.Message}");
            return problems;
        }

        if (!Directory.Exists(root))
        {
            return problems;
        }

        var fixedNames = new[]
        {
            "agent.key", "status.json", "command.json", "stop.json", "stats.json",
        };

        foreach (var directory in SafeEnumerateDirectories(root))
        {
            foreach (var name in fixedNames)
            {
                TryDeleteBridgeFile(Path.Combine(directory, name), problems);
            }

            // 实时日志是滚动出来的，名字带序号 —— 按模式清，但**只在桥目录的第一层**
            foreach (var file in SafeEnumerateFiles(directory, "live-log-*.ndjson"))
            {
                TryDeleteBridgeFile(file, problems);
            }
        }

        return problems;
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string root)
    {
        try
        {
            return Directory.EnumerateDirectories(root);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string directory, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static void TryDeleteBridgeFile(string path, List<string> problems)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            problems.Add($"{path} 未能删除：{ex.Message}");
        }
    }

    // ---------------- 预检汇总 ----------------

    public static RdpReadiness CheckReadiness(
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
            DescribeEdition(readiness);
            readiness.UserExists = UserExists(targetUser);
            readiness.RemoteDesktopEnabled = IsRemoteDesktopEnabled();

            // 三层事实分开记，界面才有办法说清"下一步该干什么"：
            //   副本在不在（要重铺） / 每条通道的自启任务在不在（只补任务） / 此刻连没连上（要重登）
            readiness.AgentPayloadPresent = FindDeployedAgentExeIn(AgentPayloadRoot) is not null;
            readiness.AgentAutoStartReady = IsAgentAutoStartReady(out var autoStartMissing);
            readiness.AgentAutoStartMissing = autoStartMissing;
            readiness.AgentDeployed = readiness.AgentPayloadPresent && readiness.AgentAutoStartReady;

            // "已部署"（自启项在不在）与"在线"（会话是否建立且 20 s 内有消息）是两回事；
            // 第三层是"进程在不在"（协议 §7.4）：三者组合成四种状态，处置方式各不相同。
            readiness.AgentOnline = IsAgentOnline(bridge.TryReadStatus(), targetUser, DateTimeOffset.Now);
            if (!readiness.AgentOnline)
            {
                readiness.AgentProcessRunning = IsAgentProcessRunning();

                // R14：代理进程没了，但它当时可能正在跑任务 —— 它托管的那棵树（脚本、游戏）
                // 没有任何组件会去收。这条提醒是用户唯一的通知来源，必须说清"要手动收尾"，
                // 而不是只说"代理离线"（离线也可能是目标账户根本没登录，那种情况没残留）。
                var lastPhase = AgentLastPhaseProbe?.Invoke(targetUser) ?? string.Empty;
                if (!readiness.AgentProcessRunning && lastPhase is "running" or "stopping")
                {
                    readiness.Notes.Add(
                        "会话代理已退出，而它退出时任务还在执行：那一轮启动的脚本/游戏不会被自动结束，"
                        + "请到目标会话里手动收尾（否则下次执行可能撞上残留进程）。");
                }
            }
            else
            {
                readiness.AgentLinkSummary = AgentLinkSummaryProbe?.Invoke(targetUser) ?? string.Empty;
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

        readiness.CredentialSaved = credentialSaved && HasCredential(host, targetUser);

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

    // ---------------- 代理在线判定 ----------------

    /// <summary>
    /// 「某账户的代理此刻是否在线」的运行期探测口（P7）。
    ///
    /// <para>TCP 迁移后代理<b>不再写 status.json</b>（协议 §3.11 决策 10），
    /// 桥里那份状态停在迁移前的最后一帧 —— 只读它会把在线的代理判成离线。
    /// 真判据在会话层（<see cref="AgentSessionGateway.IsOnline"/>：会话已建立且 20 s 内有消息），
    /// 而那是实例引用，静态方法够不到，所以由主控在启动时把这个口子接上。</para>
    ///
    /// <para>返回 <c>null</c> = "这道口子还没接上或给不出结论"，调用方回退桥判定
    /// （开发期单测 / 冒烟就是这种情形，保留旧语义不破坏既有断言）。</para>
    /// </summary>
    public static Func<string?, bool?>? AgentOnlineProbe { get; set; }

    /// <summary>
    /// 会话层给出的代理连接信息（版本 / 实现 / 完整性），用于「已连接」那一行。
    /// 与 <see cref="AgentOnlineProbe"/> 同一处注入；取不到就显示空。
    /// </summary>
    public static Func<string?, string>? AgentLinkSummaryProbe { get; set; }

    /// <summary>
    /// 会话层记下的「最后看到的 phase」（会话断开也不清）。
    ///
    /// <para>用途只有一个：代理被杀时判断“它当时是不是正在跑任务”（R14）。代理进程一走，
    /// 它托管的脚本/游戏就没人收拾了 —— 这条线索是主控唯一还能说出这句话的依据。
    /// 取不到返回空串。</para>
    /// </summary>
    public static Func<string?, string>? AgentLastPhaseProbe { get; set; }

    /// <summary>
    /// 判断目标会话的代理是不是在线。
    ///
    /// <para>两种来源按优先级：会话层探测口（TCP 的真判据）→ 桥里的 status.json
    /// （迁移前的老部署，或探测口没接上时的兜底）。</para>
    /// </summary>
    /// <param name="status">桥里的状态快照（通常来自 RdpBridge.TryReadStatus）。</param>
    /// <param name="targetUser">目标账户名，支持 "Player2" / "Machine\Player2"。</param>
    /// <param name="now">当前时刻，便于测试注入。</param>
    public static bool IsAgentOnline(RdpStatus? status, string? targetUser, DateTimeOffset now)
    {
        var probed = AgentOnlineProbe?.Invoke(targetUser);
        if (probed is not null)
        {
            return probed.Value;
        }

        if (status is null)
        {
            return false;
        }

        if (!string.Equals(BareName(status.AgentUser), BareName(targetUser), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 只有"运行中 / 空闲"算在线；done / stopped / error 是终态，不算。
        if (status.Phase is not ("running" or "idle"))
        {
            return false;
        }

        // 只判活、不绑定某条指令 → 归属参数留空；宽限期对"在线判定"没有意义，也不传。
        var heartbeat = RdpHeartbeat.Evaluate(status.UpdatedAt, status.Phase, now);
        return heartbeat.Parsed && !heartbeat.IsStale;
    }

    /// <summary>
    /// 代理进程在不在（跨会话枚举，任何账户的任何一份都算）。
    ///
    /// <para>只用来把「代理根本没起来」和「起来了但没连上」分开（协议 §7.4 第二种状态）：
    /// 前者要去看自启项/登录状态，后者要去看端口、密钥与版本 —— 处置方式完全不同，
    /// 合并成一句"代理未在线"会让排障直接走进死路。</para>
    ///
    /// <para>主控是管理员，能看见别的会话里的进程；查不到不代表没跑，
    /// 所以这里只在**明确枚举到**时返回 true，异常一律当作"不知道"（false），
    /// 由调用方在文案里留出"可能没起来"的余地。</para>
    /// </summary>
    public static bool IsAgentProcessRunning()
    {
        try
        {
            // 两套实现的映像名不同（Yomori.Agent.exe / yomori-agent.exe），必须都认。
            // 只查 .NET 那个名字的话，切到 Rust 之后这个判据恒为 false，
            // 界面会把"正在跑但没连上"显示成"未启动"—— R14 的残留提示也跟着失效。
            foreach (var name in AgentImpls.AllProcessNames)
            {
                var processes = Process.GetProcessesByName(name);
                try
                {
                    if (processes.Length > 0)
                    {
                        return true;
                    }
                }
                finally
                {
                    foreach (var process in processes)
                    {
                        process.Dispose();
                    }
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 轮询桥目录，等目标会话里的代理上线（<see cref="IsAgentOnline"/> 为真）。
    /// 超时用配置的连接超时；返回 false 表示超时前代理始终没上线。
    ///
    /// 为什么是"等它上线"而不是"主动拉起"：
    ///   代理现在随目标账户登录自启并常驻等指令，主控端只需确认它在不在。
    ///   若目标账户本来就登录着（登录启动项不会重跑），代理自然不在线 ——
    ///   这时只能引导用户注销后重新连接，让登录动作把代理带起来。
    /// </summary>
    public static bool WaitForAgentOnline(
        string? targetUser, string? bridgePath, int timeoutSeconds, CancellationToken token)
    {
        var bridge = RdpBridge.For(RdpChannelPaths.Resolve(bridgePath, targetUser));
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, timeoutSeconds));

        while (DateTime.UtcNow < deadline)
        {
            if (token.IsCancellationRequested)
            {
                return false;
            }

            if (IsAgentOnline(bridge.TryReadStatus(), targetUser, DateTimeOffset.Now))
            {
                return true;
            }

            Thread.Sleep(1000);
        }

        return IsAgentOnline(bridge.TryReadStatus(), targetUser, DateTimeOffset.Now);
    }

    /// <summary>
    /// 保证 CodePagesEncodingProvider 只注册一次（幂等 + 异常安全）。
    ///
    /// .NET 8 默认【不含】GBK / CP936 这类代码页编码 —— 不注册提供程序时
    /// <c>Encoding.GetEncoding(936)</c> 会抛 NotSupportedException，最终只能退到 UTF8，
    /// 而 UTF8 恰好就是改前 <see cref="Encoding.Default"/> 的行为，等于没修。
    /// 用 <see cref="Lazy{T}"/> 自注册：主工程（自定义 Main）与 _smoke 两个入口谁先用编码谁触发，
    /// 不必各自记得手动注册；注册本身幂等，重复调用无副作用。
    /// </summary>
    private static readonly Lazy<bool> CodePagesProviderRegistered = new(() =>
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return true;
        }
        catch
        {
            // 注册失败（极罕见）时不抛异常，交给下面的降级链兜底
            return false;
        }
    });

    /// <summary>
    /// 子进程输出用的系统 ANSI 编码（中文 Windows 上是 GBK / 代码页 936）。
    ///
    /// 注意：.NET Core / .NET 8 下 <see cref="Encoding.Default"/> 是 UTF-8，
    /// 【不是】系统 ANSI 代码页 —— 用它去读 netsh / cmdkey / net 这类原生工具的 GBK 输出，
    /// 结果全是乱码，错误信息就没法看了。
    /// 所以这里先确保代码页提供程序已注册，再显式按当前区域设置取 ANSI 代码页，并逐级降级。
    /// </summary>
    private static Encoding ConsoleOutputEncoding()
    {
        // 关键：必须先注册提供程序，否则下面第一级 GetEncoding(936) 直接抛，掉到 UTF8（= 没修）
        _ = CodePagesProviderRegistered.Value;

        try
        {
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
        }
        catch
        {
            try
            {
                // 取不到 ANSI 代码页（罕见的区域设置 / 代码页未安装）时退回系统 OEM 代码页
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            catch
            {
                // 最后兜底：至少不抛异常，让命令本身的结果仍可用
                return Encoding.UTF8;
            }
        }
    }

    private static bool RunHidden(string fileName, string arguments)
    {
        return RunHidden(fileName, arguments, out _, out _);
    }

    /// <summary>
    /// 静默执行外部命令并带回输出。
    /// 用系统 ANSI 代码页读输出 —— netsh / cmdkey 这类原生工具在中文 Windows 上输出 GBK，
    /// 用 UTF-8 读会变成乱码，错误信息就没法看了（见 <see cref="ConsoleOutputEncoding"/>）。
    /// </summary>
    private static bool RunHidden(string fileName, string arguments, out string stdout, out string stderr)
    {
        stdout = string.Empty;
        stderr = string.Empty;

        try
        {
            var startInfo = new ProcessStartInfo(fileName)
            {
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.StandardOutputEncoding = ConsoleOutputEncoding();
            startInfo.StandardErrorEncoding = ConsoleOutputEncoding();

            return RunCore(startInfo, out stdout, out stderr);
        }
        catch (Exception ex)
        {
            stderr = ex.Message;
            return false;
        }
    }

    private static bool RunCore(ProcessStartInfo startInfo, out string stdout, out string stderr)
    {
        stdout = string.Empty;
        stderr = string.Empty;

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            stderr = "进程启动返回空句柄。";
            return false;
        }

        // 先异步收完输出再等退出，避免管道写满造成死锁
        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(15000))
        {
            try { process.Kill(true); } catch { }
            stderr = "命令执行超时。";
            return false;
        }

        stdout = outTask.GetAwaiter().GetResult();
        stderr = errTask.GetAwaiter().GetResult();
        return process.ExitCode == 0;
    }

    /// <summary>
    /// 跑一段 PowerShell 脚本（目前只用于生成启动项快捷方式）。
    /// 失败时把 stderr / 退出码原样带出来 —— 以前这里无声地返回 false，
    /// 上层只好编一句「请以管理员身份运行」，真实原因全丢，排查直接跑偏。
    /// </summary>
    private static bool RunPowerShell(string script, out string detail)
    {
        detail = string.Empty;

        try
        {
            var startInfo = new ProcessStartInfo("powershell")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(script);
            startInfo.StandardOutputEncoding = ConsoleOutputEncoding();
            startInfo.StandardErrorEncoding = ConsoleOutputEncoding();

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                detail = "无法启动 PowerShell 进程。";
                return false;
            }

            // 先异步收完输出再等退出，避免管道写满造成死锁
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(20000))
            {
                try { process.Kill(true); } catch { }
                detail = "PowerShell 执行超时（20 秒）。";
                return false;
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();

            if (process.ExitCode == 0)
            {
                return true;
            }

            var picked = FirstLines(stderr, 4);
            if (picked.Length == 0)
            {
                picked = FirstLines(stdout, 4);
            }

            detail = $"PowerShell 退出码 {process.ExitCode}"
                + (picked.Length > 0 ? $"：{picked}" : "（无输出）");
            return false;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    /// <summary>取前几行拼成一行，避免把一整段堆进对话框。</summary>
    private static string FirstLines(string text, int count)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var picked = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            if (picked.Count >= count)
            {
                break;
            }

            var line = raw.Trim();
            if (line.Length > 0)
            {
                picked.Add(line);
            }
        }

        return string.Join(" / ", picked);
    }
}
