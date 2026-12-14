// -*- coding: utf-8 -*-
using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yomori.Services;

/// <summary>
/// 主控 ↔ 通道宿主（<c>--rdp-host</c>）的 IPC 协议。
///
/// <para><b>为什么是命名管道而不是窗口消息：</b>宿主窗口由 ATL 类管理，其 WndProc 不在本进程控制之下，
/// 没法挂自定义消息处理；管道双向、跨进程、按通道隔离，且不需要共享内存与安全描述符
/// （<c>Global\</c> 共享内存要 <c>SeCreateGlobalPrivilege</c>，代理侧拿不到，宿主同样不愿背）。</para>
///
/// <para><b>方向约定：</b>主控是<b>服务端</b>（先创建管道再拉起子进程），宿主是客户端。
/// 这样避免了"子进程先起来但管道还没建"的竞态。</para>
///
/// <para><b>报文格式：</b>每行一个 JSON 对象，UTF-8，以 <c>\n</c> 分隔。</para>
/// </summary>
internal static class MstscaxHostIpc
{
    /// <summary>默认管道名（独立调试时按通道推导）。</summary>
    public static string PipeName(string channelId) => "yomori-rdp-host-" + channelId;

    /// <summary>每次拉起宿主生成独立管道名，彻底消除旧宿主残留导致的「所有的管道范例都在使用中」。</summary>
    public static string NewPipeName(string channelId)
        => $"yomori-rdp-host-{channelId}-{Guid.NewGuid().ToString("N")[..8]}";

    /// <summary>宿主连接主控的等待上限。超时即认为主控不在，宿主退回独立调试模式。</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static NamedPipeServerStream CreateServer(string channelId) =>
        CreateServerByName(PipeName(channelId));

    public static NamedPipeServerStream CreateServer(string channelId, out string pipeName)
    {
        pipeName = NewPipeName(channelId);
        return CreateServerByName(pipeName);
    }

    public static NamedPipeServerStream CreateServerByName(string pipeName) =>
        new(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

    public static NamedPipeClientStream CreateClient(string channelId) =>
        CreateClientByName(PipeName(channelId));

    public static NamedPipeClientStream CreateClientByName(string pipeName) =>
        new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

    public static T? Read<T>(string line, string operation, string? correlation) where T : class
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(line) && JsonSerializer.Deserialize<T>(line, Json) is { } message)
                return message;
            FailureLog.Write(operation, correlation: correlation, code: line.Length, level: FailureLog.Level.Warning);
        }
        catch (Exception ex)
        {
            FailureLog.Write(operation, ex, correlation, code: line.Length, level: FailureLog.Level.Warning);
        }
        return null;
    }

    internal static Event? ReadReady(string line, bool capture, string correlation, int? peerPid)
    {
        var ready = Read<Event>(line, "mstscax-host.parse-ready", correlation);
        if (ready is null) return null;
        if (!string.Equals(ready.Kind, "ready", StringComparison.OrdinalIgnoreCase))
        {
            FailureLog.Write("mstscax-host.unexpected-ready", correlation: correlation, code: peerPid);
            return null;
        }
        if (ready.HostHwnd == 0 || ready.ControlHwnd == 0 || (capture && ready.CaptureHwnd == 0))
        {
            FailureLog.Write("mstscax-host.ready-missing-window", correlation: correlation, code: peerPid);
            return null;
        }
        return ready;
    }

    internal static void ReportFrameFailure(string operation, AgentFrameReadException error, string? correlation, int? peerPid = null) =>
        FailureLog.Write(operation + "." + error.Reason, error, correlation, peerPid,
            FailureLog.Level.Warning, observations: error.ByteCount);

    public static string Write<T>(T message)
    {
        var line = JsonSerializer.Serialize(message, Json);
        var byteCount = Encoding.UTF8.GetByteCount(line);
        if (byteCount >= AgentProtocol.MaxShotLineBytes) // StreamWriter on Windows adds CRLF.
            throw new AgentFrameReadException("frame-oversize", byteCount);
        return line;
    }

    /// <summary>
    /// 主控 → 宿主的指令。用单一 DTO 承载全部字段（<see cref="Kind"/> 决定哪些有效），
    /// 避免为每种指令维护一个类型与一份解析分支。
    /// </summary>
    internal sealed class Command
    {
        /// <summary>
        /// bounds / input / connect / disconnect / fullscreen / shutdown / mute / updateDisplay /
        /// pointer / key / text（后三项只用于纹理模式：主控把 XAML 上的输入转给隐身宿主）
        /// </summary>
        public string Kind { get; set; } = string.Empty;

        public int X { get; set; }
        public int Y { get; set; }
        public int Cx { get; set; }
        public int Cy { get; set; }

        /// <summary>bounds 的可见性；input 的目标状态；fullscreen 的进入/退出；mute 的静音状态。</summary>
        public bool Value { get; set; } = true;

        /// <summary>pointer 的动作：move / down / up / wheel。</summary>
        public string? Action { get; set; }

        /// <summary>pointer 的按键：left / right / middle（wheel 时忽略）。</summary>
        public string? Button { get; set; }

        /// <summary>wheel 的滚动量（120 = 一格）。</summary>
        public int Delta { get; set; }

        /// <summary>key 的虚拟键码。</summary>
        public int Vk { get; set; }

        /// <summary>key 的扫描码（lParam 用）。</summary>
        public int Scan { get; set; }

        /// <summary>key 是否为按下（false = 抬起）。</summary>
        public bool Down { get; set; } = true;

        /// <summary>key 的修饰键快照（MK_CONTROL 等），用于补齐 mstscax 需要的按键状态。</summary>
        public int Modifiers { get; set; }

        /// <summary>text 的正文（IME / 粘贴路径）。</summary>
        public string? Text { get; set; }
    }

    /// <summary>宿主 → 主控的事件。</summary>
    internal sealed class Event
    {
        /// <summary>ready / state / loginComplete / log / firstFrame / exited</summary>
        public string Kind { get; set; } = string.Empty;

        /// <summary>state 的取值：connecting / connected / disconnected / failed。</summary>
        public string? Value { get; set; }

        /// <summary>log 的正文 / state 的原因说明。</summary>
        public string? Text { get; set; }

        /// <summary>ready 时的 ATL 宿主窗口与控件句柄（仅诊断用途，主控不再依赖它做父子关系）。</summary>
        public long HostHwnd { get; set; }
        public long ControlHwnd { get; set; }

        /// <summary>
        /// ready 时的「捕获目标」句柄：纹理模式下是**外层顶层容器**（STATIC，DWM 隐身，
        /// ATL 子宿主在它里面）；其他模式为 0（主控不用它）。
        /// </summary>
        public long CaptureHwnd { get; set; }

        /// <summary>ready 时宿主实际使用的呈现形态：child / capture。主控据此校验接线。</summary>
        public string? Presentation { get; set; }
    }
}
