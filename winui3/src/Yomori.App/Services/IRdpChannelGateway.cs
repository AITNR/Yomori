// -*- coding: utf-8 -*-
// 通道执行链路的传输抽象（P0.5d）。
//
// RdpChannelSession / MainViewModel 只通过这些方法下发与读取一次任务：
// 文件桥（RdpBridge）与 TCP 会话（AgentSessionGateway）各自实现一份。
// 这样"换通讯方式"不必把状态机、完成判定、停止重发重写一遍。
//
// ⚠️ 纯 BCL：Services 目录会被 Yomori.Agent 工程「链接 + 排除」复用编译，
// 本文件不能出现 Microsoft.UI.Xaml / WinUI 任何类型。

using System;
using System.Collections.Generic;
using Yomori.Models;

namespace Yomori.Services;

public interface IRdpChannelGateway
{
    /// <summary>最近一次写入失败的原因（界面提示与排障用）。</summary>
    string LastError { get; }

    /// <summary>下发目标的可读描述（文件桥是路径，TCP 是 host:port）。</summary>
    string CommandPath { get; }

    void EnsureDirectory();

    bool WriteCommand(RdpCommand command);

    /// <summary>
    /// 下发指令，并在传输层确认写出后立即回调。默认实现复用普通下发，
    /// 由调用方在返回 true 后登记归属。
    /// </summary>
    bool WriteCommand(RdpCommand command, Action onTransportWritten) => WriteCommand(command);

    /// <summary>复位本通道的状态累加器，并记下本轮指令归属。</summary>
    void ResetStatus(string commandId);

    /// <summary>Release model use after the command's final log drain or a failed handoff.</summary>
    void EndLogAnalysis(string commandId) { }

    RdpStatus? TryReadStatus();

    RdpStatus? TryReadStatus(string? correlation) => TryReadStatus();

    /// <summary>
    /// 读取实时日志。<paramref name="byteOffset"/> 在文件桥下是字节偏移，
    /// 在 TCP 网关下是「已消费的最大 Seq」—— 调用方只当它是不透明游标，不要自己算。
    /// </summary>
    bool TryReadLiveLogs(string commandId, ref long byteOffset, out List<RdpLiveLog> logs);

    bool WriteStop(string commandId, bool emergency);

    bool WriteStop(string commandId, bool emergency, bool stopScriptOnly) => WriteStop(commandId, emergency);

    /// <summary>
    /// 这套通道会不会在收到指令后回一帧 ack。
    ///
    /// <para>文件桥不回（它连"代理收到没有"都无从得知），所以默认 <c>false</c>。
    /// 调用方据此决定要不要等回执 —— 对一条本来就没有回执的通道等 1.5 秒是白等。</para>
    /// </summary>
    bool SupportsAck => false;

    /// <summary>
    /// 取指定指令的 ack；还没到、或这套通道没有 ack 语义时返回 <c>null</c>。
    ///
    /// <para>给默认实现是为了不动文件桥：它正是要退役的那条路径，为了一个用不上的
    /// 成员去改它，等于在拆房子前先给它装个门铃。</para>
    /// </summary>
    AckFrame? TryReadAck(string commandId) => null;
}

// Optional: a generation is an opaque connection identity, not an online flag.
internal interface IConditionalCommandWriter
{
    string? CurrentGeneration { get; }
    // The adapter must also compare the generation at the transport boundary.
    bool TryWriteAtGeneration(RdpCommand command, string generation, Action onTransportWritten);
}

internal interface ITaskStallProbe
{
    System.Threading.Tasks.Task<bool> ProbeTaskStallAsync(string generation);
}

internal static class ConditionalCommandWrite
{
    internal static bool WriteConditionalCommand(this IRdpChannelGateway gateway, RdpCommand command,
        string generation, Action onTransportWritten, out string? failure)
    {
        // A rejected precondition never enters the adapter. LastError may describe an earlier command.
        if (gateway is not IConditionalCommandWriter writer)
        {
            failure = "当前代理不支持按指定会话下发，指令未发送。";
            return false;
        }
        if (string.IsNullOrEmpty(generation) || !string.Equals(writer.CurrentGeneration, generation, StringComparison.Ordinal))
        {
            failure = "代理会话已变化或断开，指令未发送。请确认通道连接后再启动。";
            return false;
        }
        var sent = writer.TryWriteAtGeneration(command, generation, onTransportWritten);
        failure = sent ? null : gateway.LastError;
        return sent;
    }
}
