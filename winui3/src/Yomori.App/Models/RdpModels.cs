// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yomori.Helpers;
using Yomori.Services;

namespace Yomori.Models;

/// <summary>
/// 远程桌面连接方式（计划书 §5.6 client_mode）：
/// mstscax = 系统 ActiveX 控件内嵌并直接接收输入；
/// mstscax_capture（默认）= 同一套 ActiveX 控件跑在独立宿主进程，但宿主是「无边框 + DWM 隐身」
///   的顶层窗口，主控用 WGC 把它的画面取成纹理画进 WinUI（可在画面上叠 XAML，见纹理模式计划书）；
/// embedded = FreeRDP 内嵌画面；mstsc = 系统自带远程桌面独立窗口（永久回退路径）。
/// 注意「默认」与「非法值回退」是两回事：Normalize 对空值/非法值仍回退 mstsc。
/// </summary>
public static class ClientModes
{
    public const string Mstsc = "mstsc";
    public const string Embedded = "embedded";
    public const string Mstscax = "mstscax";
    public const string DirectGpu = "direct_gpu";

    /// <summary>
    /// 第四种方式：ActiveX 纹理模式。
    ///
    /// <para><b>为什么单列一个值</b>：它与 <see cref="Mstscax"/> 共用控件、连接参数与宿主进程，
    /// 但呈现路径完全不同 —— 宿主窗口不上屏（DWM cloak）、不是主控的子窗口，画面由主控
    /// 经 Windows.Graphics.Capture 采成 GPU 纹理再画进 WinUI。两者不能混用同一套
    /// 「原生 HWND 跟随布局」的代码，所以值必须分开，路由时按族判断。</para>
    /// </summary>
    public const string MstscaxCapture = "mstscax_capture";

    public static readonly IReadOnlyList<KeyValuePair<string, string>> Items =
        new List<KeyValuePair<string, string>>
        {
            new(Mstsc, "独立远程桌面窗口（mstsc，稳定）"),
            new(Mstscax, "内嵌远程桌面控件（mstscax，可操作）"),
            new(MstscaxCapture, "内嵌远程桌面控件（mstscax 纹理，画面可叠加界面，默认）"),
            new(DirectGpu, "内嵌显存直传（DXGI 共享显存，零拷贝）"),
            new(Embedded, "内嵌到Yomori窗口（FreeRDP）"),
        };

    public static string Normalize(string? value)
    {
        var text = (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            // 兼容早期写成中划线 / 驼峰的尝试值，统一收敛
            "mstscax-capture" => MstscaxCapture,
            "mstscaxtexture" => MstscaxCapture,
            "direct-gpu" => DirectGpu,
            var raw => raw,
        };

        return text switch
        {
            Embedded => Embedded,
            Mstscax => Mstscax,
            MstscaxCapture => MstscaxCapture,
            DirectGpu => DirectGpu,
            _ => Mstsc,
        };
    }

    /// <summary>是否使用 ActiveX 控件（mstscax 原生嵌入 或 mstscax 纹理）——决定连接路由。</summary>
    public static bool UsesMstscax(string? value)
    {
        var mode = Normalize(value);
        return mode == Mstscax || mode == MstscaxCapture;
    }

    /// <summary>是否使用 RdpView 渲染表面（FreeRDP 内嵌 或 显存直传）。</summary>
    public static bool UsesEmbeddedSurface(string? value)
    {
        var mode = Normalize(value);
        return mode == Embedded || mode == DirectGpu;
    }

    /// <summary>是否为本机显存直传模式（跨会话 DXGI 共享纹理 + RDPEGFX FrameAck 流控停帧）。</summary>
    public static bool IsDirectGpu(string? value) => Normalize(value) == DirectGpu;

    // A display preference change must use the same Direct GPU compatibility rule in WinUI and MCP.
    public static string ResolveRenderBackend(string? mode, string? backend) =>
        IsDirectGpu(mode) ? RenderBackends.Auto : RenderBackends.Normalize(backend);

    /// <summary>是否 mstscax 纹理模式（宿主窗口 DWM 隐身 + WGC 取纹理）。</summary>
    public static bool IsCaptureTexture(string? value) => Normalize(value) == MstscaxCapture;

    /// <summary>连接方式的短标签（日志 / 状态文案用）。</summary>
    public static string Label(string? value) => Normalize(value) switch
    {
        Embedded => "FreeRDP 内嵌",
        DirectGpu => "显存直传",
        Mstscax => "mstscax 控件",
        MstscaxCapture => "mstscax 纹理",
        _ => "mstsc 独立窗口",
    };
}

/// <summary>
/// 内嵌画面的渲染后端（计划书 §5.2 / §6 M4 的两种实现）：
/// auto = 默认 D3D11 SwapChainPanel，初始化失败自动回退 SoftwareBitmap；
/// software = 强制 SoftwareBitmap，完全不碰 D3D / 交换链 / GPU。
///
/// 为什么值得暴露给用户：D3D 路线在本机显卡 / 虚拟显示驱动组合异常时可能整窗假死
/// （D3D 调用与 GPU/合成器互锁，进程活着但消息泵停摆）。此时用户自己能切到软渲染
/// 就能立刻恢复可用，不必等新版本 —— 这也是 2026-10-12 那次卡死排查后补的逃生门。
/// </summary>
public static class RenderBackends
{
    public const string Auto = "auto";
    public const string Software = "software";

    public static readonly IReadOnlyList<KeyValuePair<string, string>> Items =
        new List<KeyValuePair<string, string>>
        {
            new(Auto, "D3D11 硬件加速（默认，失败自动回退软渲染）"),
            new(Software, "软渲染 SoftwareBitmap（不用 D3D/GPU，最稳但更吃 CPU）"),
        };

    public static string Normalize(string? value)
    {
        var text = (value ?? string.Empty).Trim().ToLowerInvariant();
        return text == Software ? Software : Auto;
    }

    public static string Label(string? value) => Normalize(value) switch
    {
        Software => "软渲染",
        _ => "D3D11",
    };
}

/// <summary>
/// 内嵌画面的视频解码方式（decode_backend）。
/// auto = 优先尝试硬件视频解码，失败由原生侧回退软件/非 AVC 图形路径；
/// software = 禁用硬件视频解码，用于诊断、对照和完全避开 GPU 的逃生路径。
/// </summary>
public static class DecodeBackends
{
    public const string Auto = "auto";
    public const string Software = "software";

    public static readonly IReadOnlyList<KeyValuePair<string, string>> Items =
        new List<KeyValuePair<string, string>>
        {
            new(Auto, "自动（优先硬件，失败回退软件）"),
            new(Software, "软件（禁用硬件视频解码）"),
        };

    public static string Normalize(string? value)
    {
        var text = (value ?? string.Empty).Trim().ToLowerInvariant();
        return text == Software ? Software : Auto;
    }

    public static string Label(string? value) => Normalize(value) switch
    {
        Software => "软件解码",
        _ => "自动（优先硬件）",
    };
}

/// <summary>
/// 传给版本化原生入口的连接策略。数值是 ycn_rdp_connect_ex 的冻结契约：
/// 0 = 旧的非 AVC 路径，1 = 自动优先 AVC 硬解，2 = AVC 软件解码并禁止硬件。
/// </summary>
public static class RdpDecodePolicy
{
    public const uint LegacyNonAvc = 0;
    public const uint Auto = 1;
    public const uint Software = 2;

    /// <summary>
    /// 按用户配置解析本次连接策略。完全避开 GPU 的渲染/命令行逃生门优先于
    /// decode_backend；非法或缺失的配置由各自 Normalize 收敛。
    /// </summary>
    public static uint Resolve(string? decodeBackend, string? renderBackend, bool noD3D)
    {
        if (noD3D
            || RenderBackends.Normalize(renderBackend) == RenderBackends.Software
            || DecodeBackends.Normalize(decodeBackend) == DecodeBackends.Software)
        {
            return Software;
        }

        return Auto;
    }

    public static string Label(uint policy) => policy switch
    {
        LegacyNonAvc => "旧非 AVC",
        Software => "软件解码（禁硬解）",
        _ => "自动（优先硬件）",
    };
}

/// <summary>RDP 会话在任务全部结束后的处理方式。</summary>
// SessionFinishModes 已迁到 Models/TaskTypeModels.cs —— 收尾从通道级搬到了任务级
// （见 llmdoc/tasks/edit.mdx）。这里保留位置说明，避免以后有人在本文件重定义一份。

/// <summary>远程桌面分辨率档位。0 表示“自适应”，即按Yomori窗口里的画面区域大小来定。</summary>
public static class RdpResolutions
{
    public const int Auto = 0;
    public const string CustomKey = "custom";

    public const int MinWidth = 640;
    public const int MaxWidth = 4096;
    public const int MinHeight = 480;
    public const int MaxHeight = 4096;

    /// <summary>
    /// 新建通道的默认窗口尺寸（1920 × 1080）。
    /// 不用「自适应」当默认：自适应会跟着画面区域变，同一套任务在不同显示器上
    /// 分辨率不同，脚本按坐标点击就会错位；固定 1080p 让每条通道的桌面尺寸可预期。
    /// </summary>
    public const int DefaultWidth = 1920;

    /// <inheritdoc cref="DefaultWidth"/>
    public const int DefaultHeight = 1080;

    public static readonly IReadOnlyList<KeyValuePair<string, string>> Items =
        new List<KeyValuePair<string, string>>
        {
            new("auto", "自动（由远程桌面客户端决定，通常全屏）"),
            new("1280x720", "1280 × 720"),
            new("1366x768", "1366 × 768"),
            new("1600x900", "1600 × 900"),
            new("1920x1080", "1920 × 1080"),
            new("2560x1440", "2560 × 1440"),
        };

    public static readonly IReadOnlyList<KeyValuePair<string, string>> ChannelItems =
        Items.Append(new KeyValuePair<string, string>(CustomKey, "自定义")).ToArray();

    /// <summary>把 "1280x720" 之类的选择值拆成宽高；"auto" 或无法识别的一律返回 (0,0)。</summary>
    public static (int Width, int Height) Parse(string? value)
    {
        var text = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length == 0 || text == "auto")
        {
            return (Auto, Auto);
        }

        var parts = text.Split('x', '*', '×');
        if (parts.Length != 2
            || !int.TryParse(parts[0], out var width)
            || !int.TryParse(parts[1], out var height))
        {
            return (Auto, Auto);
        }

        return (Clamp(width, MinWidth, MaxWidth), Clamp(height, MinHeight, MaxHeight));
    }

    /// <summary>把宽高还原成下拉框的选择值。</summary>
    public static string ToValue(int width, int height, bool allowCustom = false)
    {
        if (width <= 0 || height <= 0)
        {
            return "auto";
        }

        var key = $"{width}x{height}";
        if (Items.Any(i => i.Key == key))
        {
            return key;
        }

        return allowCustom ? CustomKey : "auto";
    }

    /// <summary>给配置里存的宽高做范围收敛（0 表示自适应，保持不变）。</summary>
    public static int Normalize(int value, int min, int max)
    {
        if (value <= 0)
        {
            return Auto;
        }

        return Math.Clamp(value, min, max);
    }

    /// <summary>
    /// 自适应档位下按画面区域算分辨率。
    /// 传入的是 XAML 的有效像素，要乘上缩放比才是物理像素；结果取偶数并落在合法区间内。
    /// </summary>
    public static (int Width, int Height) FitToArea(double widthDip, double heightDip, double scale)
    {
        var width = (int)Math.Round(widthDip * scale);
        var height = (int)Math.Round(heightDip * scale);

        // RDP 对奇数尺寸容易出黑边，统一向下取偶数
        width -= width % 2;
        height -= height % 2;

        if (width < MinWidth || height < MinHeight)
        {
            return (MinWidth, MinHeight);
        }

        return (Math.Min(width, MaxWidth), Math.Min(height, MaxHeight));
    }

    public static string Label(int width, int height) =>
        width <= 0 || height <= 0 ? "自适应" : $"{width} × {height}";

    private static int Clamp(int value, int min, int max)
    {
        if (value <= 0)
        {
            return Auto;
        }

        return Math.Clamp(value, min, max);
    }
}

/// <summary>
/// 远程桌面目标主机的写法约定与归一化。
/// 既支持本机环回（127.0.0.2，切本机另一个账户），也支持局域网 / 公网 IP 或主机名。
/// </summary>
public static class RdpTargets
{
    /// <summary>
    /// 默认值：本机环回别名 127.0.0.2。
    ///
    /// <para>不用 127.0.0.1 的原因见 <see cref="MstscLoopbackAlias"/>：Windows 的 RDP 客户端
    /// 会识别「连向本机 127.0.0.1」并拒绝/挂起，配成 127.0.0.1 的通道会一直停在连接中。
    /// 因此 <see cref="Normalize"/> 把一切环回写法统一改写成这个别名 —— 界面上、
    /// 配置里都不再允许出现 127.0.0.1。</para>
    /// </summary>
    public const string DefaultHost = "127.0.0.2";

    /// <summary>旧版本使用的环回写法。只在凭据键回退时出现，界面与配置都不应再写入它。</summary>
    public const string LegacyLoopbackHost = "127.0.0.1";

    /// <summary>
    /// mstsc / mstscax 连本机时实际使用的环回别名（即 <see cref="DefaultHost"/>）。
    ///
    /// Windows 的 RDP 客户端会识别「连向本机 127.0.0.1」并拒绝/挂起（界面一直停在
    /// Connecting，画面纯白），这正是安装版升级后旧配置里 127.0.0.1 连不上、
    /// 而手动填 127.0.0.2 就正常的原因。127.0.0.2 同属 127/8 环回段，
    /// 流量仍只在本机内部，只是绕开了客户端的自连检测。
    /// </summary>
    public const string MstscLoopbackAlias = DefaultHost;

    /// <summary>
    /// 把交给 mstsc / mstscax 的目标地址换成可用的环回别名。
    ///
    /// 归一化之后的地址已经是别名了，这里只是兜底：任何绕过 <see cref="Normalize"/>
    /// 的调用点（旧代码、直接读配置的调试脚本）仍能拿到可连的地址。
    /// 只处理地址本身（不含端口）。
    /// </summary>
    public static string ForMstscClient(string? address)
    {
        var text = (address ?? string.Empty).Trim();
        return IsLoopbackName(text) ? MstscLoopbackAlias : text;
    }

    /// <summary>Agent 模式的命令行开关。</summary>
    public const string AgentArgument = "--rdp-agent";

    /// <summary>指定指令桥目录的命令行前缀，例如 --bridge:\\192.168.1.20\YomoriBridge</summary>
    public const string BridgeArgumentPrefix = "--bridge:";

    /// <summary>命令行里是否带了 --rdp-agent。</summary>
    public static bool IsAgentInvocation(IReadOnlyList<string> args) =>
        args.Any(a => string.Equals(a, AgentArgument, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 从命令行里取出 --bridge: 后面的桥目录；没带则返回 null（用默认 ProgramData 目录）。
    /// 远程目标场景下，部署 Agent 时会把这个参数写进快捷方式，
    /// 让对方机器的 Agent 与主控端读写同一个共享位置。
    /// </summary>
    public static string? ExtractBridgePath(IReadOnlyList<string> args)
    {
        foreach (var argument in args)
        {
            if (argument.StartsWith(BridgeArgumentPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = argument[BridgeArgumentPrefix.Length..].Trim().Trim('"');
                return value.Length == 0 ? null : value;
            }
        }

        return null;
    }

    /// <summary>生成 Agent 快捷方式的命令行参数（带桥目录时一并带上）。</summary>
    public static string BuildAgentArguments(string? bridgePath)
    {
        var text = (bridgePath ?? string.Empty).Trim();
        return text.Length == 0 ? AgentArgument : $"{AgentArgument} {BridgeArgumentPrefix}{text}";
    }

    /// <summary>TCP 会话参数前缀，取代 --bridge:。计划任务参数是 --agent --connect:host:port。</summary>
    public const string ConnectArgumentPrefix = "--connect:";

    /// <summary>新版代理开关。与 --rdp-agent 同时识别，便于迁移期旧快捷方式仍能工作。</summary>
    public const string AgentArgumentNew = "--agent";

    /// <summary>命令行里是否以任何一种形式声明了代理模式。</summary>
    public static bool IsAgentInvocationNew(IReadOnlyList<string> args) =>
        args.Any(a => string.Equals(a, AgentArgument, StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, AgentArgumentNew, StringComparison.OrdinalIgnoreCase));

    /// <summary>解析 --connect:host:port，未带则返回 null。</summary>
    public static (string Host, int Port)? ExtractConnectEndpoint(IReadOnlyList<string> args)
    {
        foreach (var argument in args)
        {
            if (!argument.StartsWith(ConnectArgumentPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var value = argument[ConnectArgumentPrefix.Length..].Trim().Trim('"');
            var split = value.LastIndexOf(':');
            if (split <= 0 || split == value.Length - 1) continue;
            if (!int.TryParse(value[(split + 1)..], out var port) || port <= 0 || port > 65535) continue;

            return (value[..split], port);
        }

        return null;
    }

    /// <summary>生成计划任务用的代理参数。</summary>
    public static string BuildAgentConnectArguments(string host, int port) =>
        $"{AgentArgumentNew} {ConnectArgumentPrefix}{host}:{port}";

    /// <summary>代理回连的地址：恒为本机环回（主控监听在 127.0.0.1）。</summary>
    internal const string AgentLoopbackHost = "127.0.0.1";

    /// <summary>
    /// 登录自启项（计划任务的降级形态）里写的启动参数。
    ///
    /// <para>【为什么不能再用 <see cref="BuildAgentArguments"/>】TCP 之后代理只认
    /// `--agent --connect:127.0.0.1:&lt;port&gt;`。文件桥时代的 `--rdp-agent`（以及
    /// `--bridge:`）在 Rust 代理上只会写一行「缺少 --connect:host:port 参数，代理未启动」
    /// 然后退出 —— 现场是"装完、登录时也看到进程闪了一下，但界面永远离线"，
    /// 而安装日志里部署那一段还写着「已完成」。0.15 之前三条降级路径都还在用它。</para>
    ///
    /// <para>【端口拿不到时】Rust 返回 <c>null</c>，调用方**不要**写自启项：
    /// 写一个注定起不来的东西比不写更坏 —— 它把"没自启"伪装成"自启了但连不上"。
    /// .NET 实现仍可退回旧参数（它两种形状都认，P0.5 的迁移期就是靠这个）。</para>
    /// </summary>
    internal static string? BuildAgentAutoStartArguments(int port)
    {
        // 端口范围与 RdpConfig.AgentPortStart/End 一致；越界按"没拿到"处理，
        // 免得把 0 / -1 这种值写进 --connect 让代理连一个不存在的端口。
        if (port is >= 23200 and <= 23999)
        {
            return BuildAgentConnectArguments(AgentLoopbackHost, port);
        }

        return null;
    }

    /// <summary>
    /// 归一化用户填写的目标主机：去空白、去 rdp:// 前缀、去结尾斜杠；
    /// 空值回落到本机环回；一切环回写法统一换成 127.0.0.2。
    /// 保留端口（例如 192.168.1.20:3390、127.0.0.2:3390）。
    ///
    /// <para>这是主机写入的唯一入口 —— 界面输入、config.json 反序列化、按钮填值、
    /// 空值回落全部经过它，所以「127.0.0.1 填不进来」在这一层就成立，不用每个调用点各挡一遍。</para>
    /// </summary>
    public static string Normalize(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return DefaultHost;
        }

        if (text.StartsWith("rdp://", StringComparison.OrdinalIgnoreCase))
        {
            text = text["rdp://".Length..];
        }

        text = text.Trim().TrimEnd('/', '\\').Trim();
        return text.Length == 0 ? DefaultHost : CanonicalLoopback(text);
    }

    /// <summary>是否是本机环回的写法之一（不含端口）。</summary>
    private static bool IsLoopbackName(string? host)
    {
        var text = (host ?? string.Empty).Trim();
        return text.Equals(LegacyLoopbackHost, StringComparison.OrdinalIgnoreCase)
            || text.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || text.Equals("::1", StringComparison.Ordinal)
            || text.Equals(".", StringComparison.Ordinal);
    }

    /// <summary>
    /// 把环回写法（含端口）换成 <see cref="MstscLoopbackAlias"/>：
    /// 127.0.0.1 / localhost / ::1 / [::1] / . 各种写法都收口到同一个地址，
    /// 端口原样保留。非环回地址一律原样返回。
    /// </summary>
    private static string CanonicalLoopback(string text)
    {
        // 方括号写法：[::1] 或 [::1]:3390 —— 冒号在 ] 之后才是端口分隔符
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close > 0 && IsLoopbackName(text[1..close]))
            {
                return MstscLoopbackAlias + text[(close + 1)..];
            }

            return text;
        }

        // 只有一个冒号才当「地址:端口」；多个冒号是裸 IPv6，整体当主机名
        var colon = text.LastIndexOf(':');
        if (colon > 0 && colon == text.IndexOf(':'))
        {
            return IsLoopbackName(text[..colon]) ? MstscLoopbackAlias + text[colon..] : text;
        }

        return IsLoopbackName(text) ? MstscLoopbackAlias : text;
    }

    /// <summary>目标是否指向本机（决定预检能不能查账户 / 会话 / Agent）。</summary>
    public static bool IsLocal(string? host) => IsLocal(host, correlation: null);

    internal static bool IsLocal(string? host, string? correlation)
    {
        var machine = Environment.MachineName;
        return IsLocal(host, machine, Array.Empty<string>()) ||
            IsLocal(host, machine, EnumerateLocalAddresses(Dns.GetHostName, Dns.GetHostAddresses, correlation));
    }

    /// <summary>
    /// 纯逻辑判定：把 host 与本机名、本机 IP 列表比对。
    /// 抽成可注入参数的形式，方便不联网、不依赖注册表地做单元测试。
    /// </summary>
    public static bool IsLocal(string? host, string machineName, IReadOnlyCollection<string> localAddresses)
    {
        var text = Normalize(host);
        if (text.Length == 0)
        {
            return true;
        }

        // 去掉端口再比对，端口不影响"是不是本机"。
        // 注意裸 IPv6（::1、fe80::1）本身含多个冒号，不能被当成 "IP:端口" 拆开；
        // 只有方括号包裹的写法（[::1]:3390）才带端口。
        var hostPart = text;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            hostPart = close > 0 ? text[1..close] : text.TrimStart('[');
        }
        else
        {
            var firstColon = text.IndexOf(':');
            if (firstColon > 0 && firstColon == text.LastIndexOf(':'))
            {
                hostPart = text[..firstColon];
            }
        }

        hostPart = hostPart.Trim('[', ']').Trim();

        if (hostPart.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            hostPart.Equals(".", StringComparison.Ordinal) ||
            hostPart.Equals("::1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (hostPart.StartsWith("127.", StringComparison.Ordinal))
        {
            return true;
        }

        if (hostPart.Equals(machineName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var address in localAddresses)
        {
            if (hostPart.Equals(address, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly object LocalAddressDiagnosticGate = new();
    private static readonly FailureLog.RepeatedFailure LocalAddressFailure = new("rdp-target.local-addresses");

    /// <summary>本机所有 IPv4 / IPv6 地址（含环回），用于判断目标是否本机。</summary>
    public static List<string> EnumerateLocalAddresses() => EnumerateLocalAddresses(Dns.GetHostName, Dns.GetHostAddresses);

    internal static List<string> EnumerateLocalAddresses(Func<string> getHostName, Func<string, IPAddress[]> getAddresses,
        string? correlation = null)
    {
        var result = new List<string>();
        try
        {
            foreach (var entry in getAddresses(getHostName()))
            {
                result.Add(entry.ToString());
            }
            lock (LocalAddressDiagnosticGate) LocalAddressFailure.End(recovered: true);
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-models.enumerate-local-add.966d75fb", handledRoute: true);
            lock (LocalAddressDiagnosticGate) LocalAddressFailure.Report(error, correlation);
        }

        return result;
    }
}

/// <summary>
/// 会话代理的心跳判定。
///
/// 为什么需要它：Agent 和它启动的脚本都活在目标会话里，会话被注销时会被系统连带终止，
/// 于是 status.json 永远停在最后一帧、Phase 一直是 running。
/// 只看"运行中"三个字，根本分不清任务是在跑还是代理已经死了 ——
/// 所以主控端必须靠"多久没更新"来判断存活。
/// 抽成纯函数是为了能脱离 WinUI 做确定性单测。
/// </summary>
public static class RdpHeartbeat
{
    /// <summary>
    /// 多久没收到心跳就判定失联（秒）。
    /// Agent 正常每秒重写一次 status.json，给 20 秒是为了留足磁盘抖动余量、避免误报。
    /// </summary>
    public const int TimeoutSeconds = 20;

    /// <summary>
    /// 从「下发指令」到「代理真正接管」的心跳启动宽限期（秒）。
    ///
    /// 为什么必须有：代理不是立刻就能回传心跳的 ——
    ///   mstsc 打开远程桌面并完成登录 + 公共启动目录拉起代理 + WinUI 3 初始化，
    ///   现场实测整体约 25 秒（21:33:43 下发指令 → 21:34:02 代理才起来）。
    /// 这段时间里 status.json 要么还是上一轮指令写下的残留、要么根本没有本指令的状态，
    /// 若只看时间戳就会把「代理还没接管」误判成「代理已失联」。
    /// 取 90 秒：远大于实测的 25 秒（覆盖慢机器 / 慢网络），又短到不会把真失联长期掩盖。
    /// </summary>
    public const int StartupGraceSeconds = 90;

    /// <summary>
    /// 启动宽限期的下限（秒）。即便用户把连接超时调得很短，宽限期也不低于这个值，
    /// 否则会短于实测的代理接管耗时（约 25 秒），又变成误报。
    /// </summary>
    public const int MinStartupGraceSeconds = 30;

    /// <summary>心跳判定结果。</summary>
    /// <param name="Parsed">UpdatedAt 能否解析（解析不出来说明状态文件损坏或字段缺失）。</param>
    /// <param name="IsStale">是否已失联。</param>
    /// <param name="Text">给界面用的描述文本。</param>
    /// <param name="AgeSeconds">距最后一次心跳的秒数。</param>
    /// <param name="UpdatedAt">最后一次心跳的时间点。</param>
    /// <param name="AwaitingAgent">
    /// 桥里的状态不属于当前指令（归属不匹配 / 还没有本指令的状态），
    /// 处于「等待目标会话接管」的过渡态 —— 此时绝不报失联。
    /// </param>
    /// <param name="InGracePeriod">是否落在「下发指令后的启动宽限期」内。</param>
    public readonly record struct Result(
        bool Parsed, bool IsStale, string Text, long AgeSeconds, DateTimeOffset UpdatedAt,
        bool AwaitingAgent = false, bool InGracePeriod = false);

    /// <summary>
    /// 把连接超时（秒）折算成启动宽限期：夹在 [MinStartupGraceSeconds, StartupGraceSeconds] 之间。
    /// 上限保证真失联不会被长期掩盖，下限保证代理接管耗时被覆盖。
    /// </summary>
    public static int ResolveGraceSeconds(int connectTimeoutSeconds) =>
        Math.Clamp(connectTimeoutSeconds, MinStartupGraceSeconds, StartupGraceSeconds);

    /// <summary>
    /// 依据 status.json 的 UpdatedAt 与 Phase 判定心跳健康度。
    /// now 由调用方注入，便于测试。
    ///
    /// 传入 <paramref name="expectedCommandId"/> / <paramref name="statusCommandId"/> /
    /// <paramref name="issuedAt"/> 后，判定会先做「指令归属」校验：
    ///   归属不匹配（或状态还是空的）→ 视为「等待目标会话接管」，绝不报失联。
    /// 这几个参数都可省略 —— 省掉时退化为「只看时间戳」的纯时间判定，
    /// 方便脱离主控端对时间逻辑做确定性单测。
    /// </summary>
    public static Result Evaluate(
        string? updatedAt,
        string? phase,
        DateTimeOffset now,
        string? expectedCommandId = null,
        string? statusCommandId = null,
        DateTimeOffset? issuedAt = null,
        int graceSeconds = 0)
    {
        // ① 归属校验：桥里的状态不是当前指令写的（残留着上一轮指令的 status.json，
        //    或者本指令的状态还没落地）。这是「等待目标会话接管」的正常过渡态，
        //    无论时间戳多旧都【绝不】报失联，否则就会出现"日志说断开、其实脚本在跑"的假阳性。
        if (!string.IsNullOrEmpty(expectedCommandId)
            && !string.Equals(expectedCommandId, statusCommandId, StringComparison.Ordinal))
        {
            return new Result(false, false, "等待目标会话接管…", 0, default, AwaitingAgent: true);
        }

        if (!DateTimeOffset.TryParse(updatedAt, out var updated))
        {
            return new Result(false, false, "未知", 0, default);
        }

        var age = now - updated;
        if (age < TimeSpan.Zero)
        {
            // 两端时钟有偏差时不报负数
            age = TimeSpan.Zero;
        }

        var seconds = (long)age.TotalSeconds;

        // ② 启动宽限期：从下发指令时刻算起，N 秒内一律不报失联
        //    （此时代理可能还在登录 / 初始化，状态本身就是陈旧的）。
        if (issuedAt is { } issued && graceSeconds > 0)
        {
            var sinceIssued = now - issued;
            if (sinceIssued < TimeSpan.Zero)
            {
                sinceIssued = TimeSpan.Zero;
            }

            // 临界点（恰好等于 N 秒）仍算在宽限期内，与 TimeoutSeconds 的边界口径保持一致
            if (sinceIssued.TotalSeconds <= graceSeconds)
            {
                var text = seconds < 1 ? "等待目标会话接管…" : $"{FormatHelper.FormatSeconds(seconds)}前（启动中）";
                return new Result(true, false, text, seconds, updated, InGracePeriod: true);
            }
        }

        // ③ 还在按秒写，或者刚写完 → 正常
        if (age.TotalSeconds <= TimeoutSeconds)
        {
            return new Result(true, false, seconds < 1 ? "刚刚" : $"{FormatHelper.FormatSeconds(seconds)}前",
                seconds, updated);
        }

        // ④ 已经收尾的终态不需要再报失联
        var active = phase is "running" or "idle";
        if (!active)
        {
            return new Result(true, false, $"{FormatHelper.FormatSeconds(seconds)}前（已结束）", seconds, updated);
        }

        return new Result(true, true, $"已失联 {FormatHelper.FormatSeconds(seconds)}", seconds, updated);
    }
}

/// <summary>
/// RDP 相关设置。注意：目标账户密码不会写入 config.json，
/// 只通过 Windows 凭据管理器（cmdkey）保存，配置里仅记录"是否已保存"。
/// </summary>
public sealed class RdpConfig : ObservableObject, ICloneable
{
    /// <summary>TCP 代理端口起点；23100 已被主控 MCP 服务占用。</summary>
    public const int AgentPortStart = 23200;
    public const int AgentPortEnd = 23999;

    private bool _enabled = true;
    private string _targetHost = RdpTargets.DefaultHost;
    private string _bridgePath = string.Empty;
    private string _targetUser = string.Empty;
    private int _targetAgentPort = AgentPortStart;
    private string _sessionFinish = SessionFinishModes.Keep;
    private bool _notifyOnTaskDone = true;
    private bool _notifyOnChannelDone = true;
    private bool _notifyOnAllDone = true;
    private bool _notifyLocalTaskDone = true;
    private bool _autoReturnToControllerSession;
    private bool _uuSessionFixEnabled;
    private bool _channelPasswordNeverExpires = true;
    internal const int MinConnectTimeout = 15;
    internal const int MaxConnectTimeout = 600;
    private int _connectTimeoutSeconds = 120;
    private bool _credentialSaved;
    private bool _embedRemoteDesktop;
    private string _clientMode = ClientModes.MstscaxCapture;
    private bool _audioEnabled = true;
    private bool _gfxEnabled = true;
    private bool _lowChromaAvc444;
    private string _decodeBackend = DecodeBackends.Auto;
    private string _renderBackend = RenderBackends.Auto;
    private int _desktopWidth = RdpResolutions.DefaultWidth;
    private int _desktopHeight = RdpResolutions.DefaultHeight;
    private List<RdpChannel> _channels = new();

    /// <summary>
    /// 是否在目标账户的会话里执行任务。
    ///
    /// <para><b>2026-10-26 起恒为 <c>true</c></b>：通道管理页上的总开关去掉了，有通道就按通道下发，
    /// 没配通道的任务照旧跑本地。因此 <see cref="Sanitize"/> 会把任何来源的 <c>false</c>（旧 config.json
    /// 里存过这个键）一律改写回 <c>true</c> —— 否则升级用户的配置会永远把自己钉在「全部本地执行」，
    /// 而界面上再没有回头路。</para>
    /// <para>字段与 JSON 键保留有两个原因：旧配置里的 <c>enabled</c> 键不会掉进 ExtensionData；
    /// 下游的 <c>RdpChannelPlanner</c> / <c>TaskScopePlanner</c> / <c>StatsSourcePlanner</c>
    /// 仍把它当入参传（纯函数保留这条分支，冒烟可继续验证"总开关关掉时全走本地"）。</para>
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled
    {
        get => _enabled;
        set => SetProperty(ref _enabled, value);
    }

    /// <summary>
    /// 远程桌面目标主机：IP、主机名，可带端口（例如 192.168.1.20:3390）。
    /// 默认 127.0.0.2（本机环回别名，用来切本机另一个账户）。
    /// </summary>
    [JsonPropertyName("target_host")]
    public string TargetHost
    {
        get => _targetHost;
        set => SetProperty(ref _targetHost, RdpTargets.Normalize(value));
    }

    /// <summary>
    /// 指令桥目录。留空表示用本机 ProgramData（只适用于目标是本机另一个账户的情况）。
    /// 目标为远程主机时必须填一个两端都能读写的位置，例如 \\192.168.1.20\YomoriBridge 或 Z:\YomoriBridge。
    /// </summary>
    [JsonPropertyName("bridge_path")]
    public string BridgePath
    {
        get => _bridgePath;
        set => SetProperty(ref _bridgePath, (value ?? string.Empty).Trim());
    }

    /// <summary>目标 Windows 账户名，例如 "GamePC\Player2" 或 "Player2"。</summary>
    [JsonPropertyName("target_user")]
    public string TargetUser
    {
        get => _targetUser;
        set => SetProperty(ref _targetUser, value);
    }

    /// <summary>
    /// 旧版单通道设置（没有通道列表时）用的 TCP 监听端口。
    /// 与通道端口同池分配，避免两个代理抢同一个端口。
    /// </summary>
    [JsonPropertyName("target_agent_port")]
    public int TargetAgentPort
    {
        get => _targetAgentPort;
        set => SetProperty(ref _targetAgentPort,
            value is >= AgentPortStart and <= AgentPortEnd ? value : AgentPortStart);
    }

    /// <summary>凭据是否已存入 Windows 凭据管理器。</summary>
    [JsonPropertyName("credential_saved")]
    public bool CredentialSaved
    {
        get => _credentialSaved;
        set => SetProperty(ref _credentialSaved, value);
    }

    /// <summary>
    /// <b>仅用于导出</b>：旧版单通道布局（顶层 <c>target_user</c>，无 <c>channels</c>）的明文密码。
    /// 语义与 <see cref="RdpChannel.ExportPassword"/> 一致，见那里的说明。
    /// </summary>
    [JsonPropertyName("password")]
    public string ExportPassword { get; set; } = string.Empty;

    /// <summary>
    /// 【迁移垫片，不参与执行】旧版全局的"跑完怎么处置会话"。
    ///
    /// <para>收尾已迁到任务的收尾行。这个字段只为让**升级前的配置**读得懂：老配置只有
    /// 这一处写着 <c>logoff</c> / <c>disconnect</c>，<c>MigrateLegacyChannel</c> 会把它带进
    /// 默认通道、再由 <c>MigrateSessionFinishToTasks</c> 搬进收尾任务，最后归位成 <c>keep</c>。</para>
    ///
    /// <para>⚠️ 不要在任何界面或执行路径上读它。</para>
    /// </summary>
    [JsonPropertyName("session_finish")]
    public string SessionFinish
    {
        get => _sessionFinish;
        set => SetProperty(ref _sessionFinish, SessionFinishModes.Normalize(value));
    }

    /// <summary>
    /// 连接本机通道后，自动把主控进程所在会话切回物理控制台。
    ///
    /// <para>默认 <c>false</c>：这是会改变当前桌面归属的动作，必须由用户显式开启。
    /// 开关语义是「本机行为」，不随配置导入导出走 —— 换台机器时不该被动把别人的桌面顶掉。</para>
    /// </summary>
    [JsonPropertyName("auto_return_to_controller_session")]
    public bool AutoReturnToControllerSession
    {
        get => _autoReturnToControllerSession;
        set => SetProperty(ref _autoReturnToControllerSession, value);
    }

    /// <summary>
    /// 是否启用「UU 远程修复」。
    ///
    /// <para>与 <see cref="AutoReturnToControllerSession"/> 不同，这一项**要落盘**：
    /// 它表示用户的长期意愿。勾选本身不立即执行，而是在「开始执行 / 连接通道」这类
    /// 可能改变控制台归属的操作之后，延迟一小段时间再应用 —— 避免与连接过程抢时序。</para>
    ///
    /// <para>注意：修复只存活在 UU 服务进程的内存里，服务重启后会失效；
    /// 下一次连接操作会自动补装，所以不需要额外的守护逻辑。</para>
    /// </summary>
    [JsonPropertyName("uu_session_fix_enabled")]
    public bool UuSessionFixEnabled
    {
        get => _uuSessionFixEnabled;
        set => SetProperty(ref _uuSessionFixEnabled, value);
    }

    /// <summary>
    /// 默认勾选：自动把「已添加进 Yomori 的本机本地通道账户」设为密码永不过期
    /// （UF_DONT_EXPIRE_PASSWD）。
    ///
    /// <para>默认 true 靠字段初始化器保证：老 config.json 里没有这个键，反序列化后仍是开启，
    /// 升级用户无需手工拨动；用户显式存了 false 也不会被 <see cref="Sanitize"/> 拨回 ——
    /// 所以这里**绝不能**在 Sanitize 里写 <c>= true</c>。</para>
    ///
    /// <para>这一项只是「是否自动维护」的长期意愿，不是标志位本身的状态快照。
    /// 真正的状态在 Windows 账户上，由 <c>LocalUserPasswordPolicy</c> 读回并幂等对齐。</para>
    /// </summary>
    [JsonPropertyName("channel_password_never_expires")]
    public bool ChannelPasswordNeverExpires
    {
        get => _channelPasswordNeverExpires;
        set => SetProperty(ref _channelPasswordNeverExpires, value);
    }

    /// <summary>每完成一个任务都弹系统通知。</summary>
    [JsonPropertyName("notify_on_task_done")]
    public bool NotifyOnTaskDone
    {
        get => _notifyOnTaskDone;
        set => SetProperty(ref _notifyOnTaskDone, value);
    }

    /// <summary>某条通道（一整条会话通道）跑完后，在主控端弹一条该通道的收尾通知。</summary>
    [JsonPropertyName("notify_on_channel_done")]
    public bool NotifyOnChannelDone
    {
        get => _notifyOnChannelDone;
        set => SetProperty(ref _notifyOnChannelDone, value);
    }

    /// <summary>全部通道都跑完后，在主控端弹一条整轮汇总通知。</summary>
    [JsonPropertyName("notify_on_all_done")]
    public bool NotifyOnAllDone
    {
        get => _notifyOnAllDone;
        set => SetProperty(ref _notifyOnAllDone, value);
    }

    /// <summary>本地（非 RDP）执行时，每完成一个任务也弹通知。</summary>
    [JsonPropertyName("notify_local_task_done")]
    public bool NotifyLocalTaskDone
    {
        get => _notifyLocalTaskDone;
        set => SetProperty(ref _notifyLocalTaskDone, value);
    }

    /// <summary>等待目标会话建立的超时时间（秒）。</summary>
    [JsonPropertyName("connect_timeout_seconds")]
    public int ConnectTimeoutSeconds
    {
        get => _connectTimeoutSeconds;
        set => SetProperty(ref _connectTimeoutSeconds, Math.Clamp(value, MinConnectTimeout, MaxConnectTimeout));
    }

    /// <summary>
    /// 已废弃：保留键位只是为了兼容旧配置文件。
    /// 现在统一使用系统自带的远程桌面（独立 mstsc 窗口），不再往Yomori窗口里嵌画面。
    /// </summary>
    [JsonPropertyName("embed_remote_desktop")]
    public bool EmbedRemoteDesktop
    {
        get => _embedRemoteDesktop;
        set => SetProperty(ref _embedRemoteDesktop, value);
    }

    /// <summary>远程桌面连接方式（client_mode），默认使用 mstscax 纹理模式。</summary>
    [JsonPropertyName("client_mode")]
    public string ClientMode
    {
        get => _clientMode;
        set => SetProperty(ref _clientMode, ClientModes.Normalize(value));
    }

    /// <summary>内嵌连接时是否在本机播放远端声音（audio_enabled，仅 embedded 生效）。</summary>
    [JsonPropertyName("audio_enabled")]
    public bool AudioEnabled
    {
        get => _audioEnabled;
        set => SetProperty(ref _audioEnabled, value);
    }

    /// <summary>内嵌 GFX 图形管线（gfx_enabled）。默认开启；关闭后使用旧位图路径并禁用 AVC。</summary>
    [JsonPropertyName("gfx_enabled")]
    public bool GfxEnabled
    {
        get => _gfxEnabled;
        set => SetProperty(ref _gfxEnabled, value);
    }

    /// <summary>
    /// AVC444 低色度模式（low_chroma_avc444，默认关闭）。
    ///
    /// <para>协商仍是 AVC444/AVC444v2（服务端实际发 codec 14/15），只是客户端解码时
    /// 只解主流、跳过 aux 与逐像素色度重建，画面停在 4:2:0。服务端照旧推 aux，
    /// 所以<b>网络带宽不会下降</b>；色度-only 更新的区域会保留旧颜色。</para>
    ///
    /// <para>只影响新建连接；已在跑的会话沿用建立时锁定的模式。旧配置没有这个键时按默认
    /// 开启处理（字段初值即 true），显式存过 <c>false</c> 的用户保持关闭，不需要额外迁移。</para>
    ///
    /// <para>默认开启的依据是交替采样实测：解码耗时 3.544 → 3.345 ms/surface（−5.6%），
    /// 约 0.68% 单核；GPU 与显存无差异。收益很小但确实存在，代价是彩色细边变软。</para>
    /// </summary>
    [JsonPropertyName("low_chroma_avc444")]
    public bool LowChromaAvc444
    {
        get => _lowChromaAvc444;
        set => SetProperty(ref _lowChromaAvc444, value);
    }

    /// <summary>
    /// 内嵌画面的视频解码方式：auto = 优先硬件、失败回退；software = 禁用硬件视频解码。
    /// 实际成功解码后端以会话诊断为准，连接刚建立时不能据此判定已经硬解。
    /// </summary>
    [JsonPropertyName("decode_backend")]
    public string DecodeBackend
    {
        get => _decodeBackend;
        set => SetProperty(ref _decodeBackend, DecodeBackends.Normalize(value));
    }

    /// <summary>
    /// 内嵌画面渲染后端：auto = D3D11（失败自动回退软渲染）；software = 强制软渲染。
    ///
    /// 存在的原因：D3D 路线在某些显卡 / 虚拟显示驱动组合下会把 UI 线程与 GPU 互锁，
    /// 表现为整窗假死。给用户一个不用等新版本就能自救的开关。
    /// 命令行 <c>--embed-nod3d</c> 仍然有效，且优先级更高（等价于 software）。
    /// </summary>
    [JsonPropertyName("render_backend")]
    public string RenderBackend
    {
        get => _renderBackend;
        set => SetProperty(ref _renderBackend, RenderBackends.Normalize(value));
    }

    /// <summary>远程桌面宽度，0 表示自适应（跟随画面区域）。</summary>
    [JsonPropertyName("desktop_width")]
    public int DesktopWidth
    {
        get => _desktopWidth;
        set => SetProperty(ref _desktopWidth, RdpResolutions.Normalize(value, RdpResolutions.MinWidth, RdpResolutions.MaxWidth));
    }

    /// <summary>远程桌面高度，0 表示自适应（跟随画面区域）。</summary>
    [JsonPropertyName("desktop_height")]
    public int DesktopHeight
    {
        get => _desktopHeight;
        set => SetProperty(ref _desktopHeight, RdpResolutions.Normalize(value, RdpResolutions.MinHeight, RdpResolutions.MaxHeight));
    }

    /// <summary>
    /// 会话通道列表：每个通道 = 主机 + 账户 + 桥目录 + 收尾策略，任务用 channel_id 指过来。
    /// 上面的 target_* 一组是「旧配置迁移源 + 新建通道时的默认值」，
    /// 单独跑一路的时代过去后它们不再是执行依据（Planner 只看通道）。
    /// </summary>
    [JsonPropertyName("channels")]
    public List<RdpChannel> Channels
    {
        get => _channels;
        set
        {
            HasExplicitChannels = value is not null;
            SetProperty(ref _channels, value ?? new List<RdpChannel>());
        }
    }

    // A persisted empty array is a deliberate choice, not a pre-channel configuration.
    internal bool HasExplicitChannels { get; private set; }

    internal void MarkChannelsInitialized() => HasExplicitChannels = true;

    /// <summary>
    /// 早期版本把这一节写成了 PascalCase（"TargetUser"、"SessionFinish"…）。
    /// 与项目其余配置的 snake_case 风格不一致，这里兜住旧键做一次性迁移。
    /// </summary>
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; set; }

    public void Sanitize()
    {
        MigrateLegacyKeys();

        // 总开关已从界面移除，行为恒为开启（见 Enabled 的说明）。旧配置里存过 false 的也要拨回来，
        // 所以放在 MigrateLegacyKeys 之后 —— 那一步可能刚把旧键的 false 读进来。
        Enabled = true;

        TargetHost = RdpTargets.Normalize(TargetHost);
        BridgePath = (BridgePath ?? string.Empty).Trim();
        TargetUser = (TargetUser ?? string.Empty).Trim();
        SessionFinish = SessionFinishModes.Normalize(SessionFinish);
        ClientMode = ClientModes.Normalize(ClientMode);
        DecodeBackend = DecodeBackends.Normalize(DecodeBackend);
        RenderBackend = RenderBackends.Normalize(RenderBackend);
        ConnectTimeoutSeconds = Math.Clamp(ConnectTimeoutSeconds, MinConnectTimeout, MaxConnectTimeout);
        DesktopWidth = RdpResolutions.Normalize(DesktopWidth, RdpResolutions.MinWidth, RdpResolutions.MaxWidth);
        DesktopHeight = RdpResolutions.Normalize(DesktopHeight, RdpResolutions.MinHeight, RdpResolutions.MaxHeight);

        Channels ??= new List<RdpChannel>();

        // TCP 端口一次性分配：只给 0 / 越界的重新分配，已落盘的端口原样保留。
        // 绝不能按列表序号推导 —— 删一条通道会让后面所有代理的 --connect 参数失效。
        var usedPorts = new HashSet<int>();
        TargetAgentPort = NormalizeAgentPort(TargetAgentPort, usedPorts);
        usedPorts.Add(TargetAgentPort);

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Channels.Count; i++)
        {
            var channel = Channels[i] ??= new RdpChannel();
            channel.Sanitize(i + 1);
            channel.AgentPort = NormalizeAgentPort(channel.AgentPort, usedPorts);
            usedPorts.Add(channel.AgentPort);

            // id 撞车（手改配置 / 复制粘贴整段）→ 换一个，否则任务指向哪个通道就有歧义了
            while (!seenIds.Add(channel.Id))
            {
                channel.Id = RdpChannel.NewId();
            }
        }
    }

    // 保存副本先预留设置通道和所有已有端口，避免排在前面的新通道抢占后面的端口。
    internal void AssignMissingAgentPorts()
    {
        var used = Channels.Select(c => c?.AgentPort ?? 0).ToHashSet();
        used.Add(TargetAgentPort);
        foreach (var channel in Channels)
        {
            if (channel?.AgentPort != 0) continue;
            var port = NormalizeAgentPort(0, used);
            if (!used.Add(port)) throw new InvalidOperationException("没有可用的通道代理端口。");
            channel.AgentPort = port;
        }
    }

    private static int NormalizeAgentPort(int candidate, HashSet<int> used)
    {
        if (candidate is >= AgentPortStart and <= AgentPortEnd && used.Add(candidate))
        {
            return candidate;
        }

        for (var port = AgentPortStart; port <= AgentPortEnd; port++)
        {
            if (!used.Contains(port)) return port;
        }

        return candidate is >= AgentPortStart and <= AgentPortEnd ? candidate : AgentPortStart;
    }

    /// <summary>
    /// 把早期 PascalCase 写法（"TargetUser"、"SessionFinish"…）的键搬过来。
    /// 只有反序列化时没匹配上的键才会进 ExtensionData，所以遇到就覆盖写回。
    /// 迁移完清空，下次保存时就会以 snake_case 落盘。
    /// </summary>
    private void MigrateLegacyKeys()
    {
        if (ExtensionData is null || ExtensionData.Count == 0)
        {
            return;
        }

        foreach (var (key, element) in ExtensionData)
        {
            // 去掉下划线与大小写差异后再比对，"TargetUser" / "target_user" 都能命中
            switch (key.Replace("_", string.Empty).ToLowerInvariant())
            {
                case "enabled":
                    Enabled = element.ValueKind == JsonValueKind.True;
                    break;
                case "targethost":
                    if (element.ValueKind == JsonValueKind.String)
                    {
                        TargetHost = element.GetString() ?? string.Empty;
                    }

                    break;
                case "bridgepath":
                    if (element.ValueKind == JsonValueKind.String)
                    {
                        BridgePath = element.GetString() ?? string.Empty;
                    }

                    break;
                case "targetuser":
                    if (element.ValueKind == JsonValueKind.String)
                    {
                        TargetUser = element.GetString() ?? string.Empty;
                    }

                    break;
                case "credentialsaved":
                    CredentialSaved = element.ValueKind == JsonValueKind.True;
                    break;
                case "sessionfinish":
                    if (element.ValueKind == JsonValueKind.String)
                    {
                        SessionFinish = element.GetString() ?? SessionFinishModes.Keep;
                    }

                    break;
                case "notifyontaskdone":
                    NotifyOnTaskDone = element.ValueKind == JsonValueKind.True;
                    break;
                case "notifyonchanneldone":
                    NotifyOnChannelDone = element.ValueKind == JsonValueKind.True;
                    break;
                case "notifyonalldone":
                    NotifyOnAllDone = element.ValueKind == JsonValueKind.True;
                    break;
                case "notifylocaltaskdone":
                    NotifyLocalTaskDone = element.ValueKind == JsonValueKind.True;
                    break;
                case "autoreturntocontrollersession":
                    AutoReturnToControllerSession = element.ValueKind == JsonValueKind.True;
                    break;
                case "uusessionfixenabled":
                    UuSessionFixEnabled = element.ValueKind == JsonValueKind.True;
                    break;                case "connecttimeoutseconds":
                    if (element.ValueKind == JsonValueKind.Number)
                    {
                        ConnectTimeoutSeconds = element.GetInt32();
                    }

                    break;
                case "embedremotedesktop":
                    EmbedRemoteDesktop = element.ValueKind != JsonValueKind.False;
                    break;
                case "desktopwidth":
                    if (element.ValueKind == JsonValueKind.Number)
                    {
                        DesktopWidth = element.GetInt32();
                    }

                    break;
                case "desktopheight":
                    if (element.ValueKind == JsonValueKind.Number)
                    {
                        DesktopHeight = element.GetInt32();
                    }

                    break;
            }
        }

        ExtensionData = null;
    }

    public object Clone()
    {
        var copy = (RdpConfig)MemberwiseClone();
        // 通道是可变对象，浅拷贝会让两份配置共享同一条通道 —— 必须逐个复制
        copy._channels = _channels.Select(c => c.Clone()).ToList();
        // 同 RdpChannel.Clone：明文密码只属于导出产物，运行期的副本一律清空，
        // 免得被 SaveConfig 写进 config.json
        copy.ExportPassword = string.Empty;
        return copy;
    }
}

/// <summary>主控端下发给目标会话 Agent 的执行指令。</summary>
public sealed class RdpCommand
{
    [JsonIgnore] public List<TaskStallGuard>? StallGuards { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string CreatedAt { get; set; } = DateTimeOffset.Now.ToString("o");
    public string ControllerUser { get; set; } = Environment.UserName;

    public List<TaskConfig> Tasks { get; set; } = new();

    public bool ShutdownAfterDone { get; set; }
    public int ShutdownDelaySeconds { get; set; } = 60;
    public bool EnableTimeoutScreenshot { get; set; } = true;

    [JsonPropertyName("enable_log_error_screenshot")]
    public bool EnableLogErrorScreenshot { get; set; }

    [JsonPropertyName("enable_model_log_error_screenshot")]
    public bool EnableModelLogErrorScreenshot { get; set; }

    /// <summary>
    /// 已在**主控端**完成「连接前等待」的那条任务的序号（<see cref="TaskConfig.Order"/>）。
    /// 0 = 没有。
    ///
    /// <para>为什么必须显式传：连接前的等待发生在主控端写指令之前，代理拿到指令时那段等待
    /// 已经过去了；若代理再按同一个 <c>wait_timing</c> 等一遍，就会等两次。
    /// 这里记"哪一条已经等过"，代理只认这一个来源，不靠顺序去猜。</para>
    /// </summary>
    public int PreWaitDoneForOrder { get; set; }

    /// <summary>
    /// 已废弃：通知一律在主控端发，目标会话里的代理不再弹任何 Toast。
    ///
    /// 这两个键保留下来只为<b>让已经部署在目标账户里的旧代理闭嘴</b> —— 旧版代理会读它们
    /// 并在本会话弹通知，而那种通知在主控端桌面上根本看不见，纯属噪音。主控端现在一律发
    /// <c>false</c>，于是旧代理装了也不再弹；新版代理里压根没有发通知的代码。
    /// </summary>
    public bool NotifyOnTaskDone { get; set; }

    /// <inheritdoc cref="NotifyOnTaskDone"/>
    public bool NotifyOnAllDone { get; set; }
}

/// <summary>
/// 主控端写进 stop.json 的停止请求（Agent 每秒检查一次）。
///
/// 为什么需要它：主控端点「停止执行」时，任务其实跑在目标会话的代理进程里，
/// 两个会话之间没有别的通信手段 —— 只能靠桥文件把"停"这个意图传过去。
/// 带 CommandId 是为了归属校验：桥里可能残留上一轮的请求，不校验会把新指令一起停掉。
/// </summary>
public sealed class RdpStopRequest
{
    public string CommandId { get; set; } = string.Empty;

    /// <summary>true = 紧急停止（直接杀进程），false = 常规停止（收尾后退出）。</summary>
    public bool Emergency { get; set; }

    public string RequestedAt { get; set; } = DateTimeOffset.Now.ToString("o");
}

/// <summary>
/// 主控与代理共同使用的实时日志协议版本。
///
/// <para>新增字段一律**追加式**，版本号保持 <c>1</c> 不动：老端反序列化时会忽略不认识的字段，
/// 老代理不写 <c>Compact</c> / <c>Kind</c> 时新主控读出来就是 <c>false</c> / 空串（即旧的两行形态）。
/// 一旦升版本，新主控会把老代理判成"不支持独立实时日志"，那才是真的破兼容。</para>
/// </summary>
public static class RdpLiveLogProtocol
{
    public const int Current = 1;
}

/// <summary>
/// 独立 NDJSON 流中的一条外部脚本日志。
///
/// <para><see cref="Compact"/> / <see cref="Kind"/> 为追加字段（协议版本仍是 1）：
/// 老代理不发这两个字段时反序列化为 <c>false</c> / 空串，界面自然退回两行旧形态；
/// 新代理发给老主控时老主控忽略它们，同样不崩。</para>
/// </summary>
public sealed class RdpLiveLog
{
    public string? ArchiveMessage { get; set; }
    internal IReadOnlyList<AnalyzedTaskError> AnalysisErrors { get; set; } = Array.Empty<AnalyzedTaskError>();
    internal bool AnalysisComplete { get; set; }
    internal string AnalysisModelIdentity { get; set; } = string.Empty;
    internal long AnalysisModelGeneration { get; set; }
    internal string? CaptureConnectionGeneration { get; set; }
    internal ulong CaptureTail { get; set; }
    internal string RawCaptureId { get; set; } = string.Empty;
    public string CommandId { get; set; } = string.Empty;
    public long Seq { get; set; }
    public string Time { get; set; } = DateTime.Now.ToString("HH:mm:ss");
    public string TaskName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Level { get; set; } = "info";
    public bool IsAbnormal { get; set; }

    /// <summary>
    /// true = 这一行经过逐脚本适配器精简，界面用单行模板（时间 + 正文），不再占两行。
    /// 老代理不写这个字段 → 反序列化为 false → 走原来的两行渲染。
    /// </summary>
    public bool Compact { get; set; }

    /// <summary>
    /// 语义类型（<c>ExternalLogKind</c> 的名字），界面据此上色。空串 = 正文色。
    /// </summary>
    public string Kind { get; set; } = string.Empty;
}

/// <summary>Agent 回写给主控端的一条事件（序号单调递增，主控端按序号去重）。</summary>
public sealed class RdpTaskEvent
{
    public long Seq { get; set; }
    public string Kind { get; set; } = "log";
    public string Time { get; set; } = DateTime.Now.ToString("HH:mm:ss");
    public string TaskName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public int Index { get; set; }
    public int Total { get; set; }
    public int ElapsedSeconds { get; set; }
    public bool IsAbnormal { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? ScriptExited { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? GameAlive { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ExitCode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? ObservedAtMs { get; set; }

    [JsonIgnore]
    internal (string Stage, string? Code, string? Reason) Result
    {
        get
        {
            if (!IsAbnormal) return ("ended", null, null);
            // Only accept the runner's fixed task_done status, optionally followed by its exact duration.
            var seconds = Math.Max(0, ElapsedSeconds);
            var duration = seconds >= 3600 ? $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}"
                : $"{seconds / 60:00}:{seconds % 60:00}";
            var suffix = $"（{duration}）";
            var text = Message ?? "";
            if (text.EndsWith(suffix, StringComparison.Ordinal)) text = text[..^suffix.Length];
            return text switch
            {
                "任务失败：画面卡死，已停止当前脚本" when Kind == RdpEventKinds.TaskDone => ("abnormal", "preview_stall", text),
                "任务失败：画面卡死，未确认脚本退出" when Kind == RdpEventKinds.TaskDone => ("abnormal", "preview_stall_cleanup_unconfirmed", text+"；后续未启动"),
                "脚本不存在，已跳过" => ("skipped", "script_not_found", text),
                "脚本路径为空，已跳过" => ("skipped", "script_path_empty", text),
                "脚本路径非法，已跳过" => ("skipped", "script_path_invalid", text),
                "无法访问脚本，已跳过" => ("skipped", "script_inaccessible", text),
                "构建启动命令失败，已跳过" => ("skipped", "command_build_failed", text),
                "启动失败，已跳过" => ("skipped", "process_start_failed", text),
                "启动失败或提前退出" => ("abnormal", "process_exited_early", text),
                _ => ("abnormal", "task_abnormal", "任务异常结束"),
            };
        }
    }

    [JsonIgnore]
    public string Headline => Kind switch
    {
        RdpEventKinds.TaskDone when Result is { Stage: "skipped", Reason: { } why } => $"已跳过：{TaskName}（{why[..^4]}）",
        RdpEventKinds.TaskDone when Result.Code is "preview_stall" or "preview_stall_cleanup_unconfirmed" =>
            $"第 {Index} 项「{TaskName}」{Result.Reason}",
        RdpEventKinds.TaskDone when IsAbnormal => $"异常结束：{TaskName}",
        RdpEventKinds.TaskDone => $"已完成：{TaskName}",
        RdpEventKinds.TaskStarted => $"开始：{TaskName}",
        RdpEventKinds.Finished => "全部任务结束",
        RdpEventKinds.ExternalLog => $"日志：{Message}",
        RdpEventKinds.Subtask => $"子任务：{TaskName} · {Message}",
        _ => Message,
    };
}

public static class RdpEventKinds
{
    public const string TaskStarted = "task_started";
    public const string TaskDone = "task_done";
    public const string Subtask = "subtask";
    public const string Finished = "finished";

    /// <summary>内部结构化日志（保留给调度器自己用）。</summary>
    public const string Log = "log";

    /// <summary>
    /// 外部脚本实时日志的一行（BetterGI / March7thAssistant / MaaEnd 等）。
    /// 与 <see cref="Log"/> 分开：Log 会被停止回执那套文本匹配消费，
    /// 混在一起会污染既有判定。
    /// </summary>
    public const string ExternalLog = "ext_log";
}

/// <summary>
/// 一条「本次运行新出现的进程」候选（代理 → 主控端）。
///
/// <para>只有镜像名与 PID，不含路径：路径跨会话读不到，而且跨机器（远程通道）时
/// 主控端根本不认识对方的盘符。界面靠镜像名就能让用户认出是哪个程序。</para>
/// </summary>
public sealed class RdpCandidateProcess
{
    /// <summary>属于哪个任务（任务显示名）；旧代理可能为空，界面按"未知任务"处理。</summary>
    public string Task { get; set; } = string.Empty;

    /// <summary>镜像名，带 <c>.exe</c>（如 <c>Endfield.exe</c>）。</summary>
    public string Name { get; set; } = string.Empty;

    public int Pid { get; set; }
}

/// <summary>Agent 的运行状态快照。</summary>
public sealed class RdpStatus
{
    internal string SourceGeneration { get; set; } = "";
    public string TerminalOutcome { get; set; } = "";
    public string CommandId { get; set; } = string.Empty;
    public string AgentUser { get; set; } = string.Empty;
    /// <summary>状态中记录的代理版本。空值表示版本未知。</summary>
    public string AgentVersion { get; set; } = string.Empty;

    /// <summary>idle / running / done / stopped / error</summary>
    public string Phase { get; set; } = "idle";

    public string StatusText { get; set; } = string.Empty;
    public string CurrentTask { get; set; } = string.Empty;
    public int Progress { get; set; }
    public int Total { get; set; }
    public int ElapsedSeconds { get; set; }
    public string UpdatedAt { get; set; } = DateTimeOffset.Now.ToString("o");
    public string Machine { get; set; } = Environment.MachineName;
    public List<RdpTaskEvent> Events { get; set; } = new();
    public int LiveLogProtocol { get; set; }
    public string LiveLogError { get; set; } = string.Empty;

    /// <summary>
    /// 本次运行期间新出现的进程（代理侧采集），供主控端的「从上次运行填入」使用。
    ///
    /// <para>【为什么必须回传】采集发生在**代理进程**里，主控端读不到它的内存。
    /// 不回传的话，远程通道上那个按钮永远是空的 —— 而本条功能最初的触发场景
    ///（终末地）恰好跑在远程通道里。</para>
    ///
    /// <para>老代理不写这个字段 → 反序列化为空列表，界面按"没有采集结果"处理，
    /// 与旧版本互通不受影响。</para>
    /// </summary>
    public List<RdpCandidateProcess> CandidateProcesses { get; set; } = new();

    /// <summary>
    /// 代理是否<b>正在执行任务</b>。
    ///
    /// <para>⚠️ 2026-10-26 收紧：以前是 <c>Phase is "running" or "idle"</c> ——
    /// 把 idle 也算成"在跑"。这让「空闲心跳是否会覆盖别人的 running」在语义上无法判定
    /// （两边都叫 IsRunning），也让调用方没法用它判断"能不能接管"。
    /// 现在只认 running；想要「代理在线」请判断 <see cref="Phase"/> 是否为 idle/running。</para>
    /// </summary>
    [JsonIgnore]
    public bool IsRunning => string.Equals(Phase, "running", StringComparison.OrdinalIgnoreCase);
}
