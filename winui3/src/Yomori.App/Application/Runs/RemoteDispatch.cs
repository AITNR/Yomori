using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Runs;

internal enum CommandAcceptance { Accepted, Rejected, Unknown }
internal readonly record struct CommandAcceptanceObservation(CommandAcceptance Result, string FailureStage);

internal static class RemoteDispatch
{
    // One authorized attempt. TryWriteCommand evaluates stillOwned under the endpoint lock.
    internal static (bool Sent, bool Written, string? Failure) WriteRemoteCommand(RdpChannelSession session,
        RdpCommand command, string? generation, Func<bool> stillOwned, Action<string> failed)
    {
        var gateway = session.Gateway;
        var transportWritten = false;
        string? conditionalFailure = null;
        var sent = RunHostActions.AttemptCommandWrite(
            () => session.TryWriteCommand(command.Id, onTransportWritten => generation is { } dispatchGeneration
                ? gateway.WriteConditionalCommand(command, dispatchGeneration, onTransportWritten, out conditionalFailure)
                : gateway.WriteCommand(command, onTransportWritten), out transportWritten, stillOwned),
            receipt => failed(transportWritten ? "gateway-post-transport-setup" :
                receipt is null ? "gateway-write-exception" : "gateway-write"));
        return (sent, transportWritten, conditionalFailure);
    }

    // Only an explicit negative ACK rejects the dispatch. Missing evidence continues polling, never resends.
    internal static async Task<CommandAcceptanceObservation> ConfirmCommandAcceptedAsync(
        IRdpChannelGateway gateway, string commandId)
    {
        if (!gateway.SupportsAck)
        {
            FailureLog.Write("dispatch.ack-unsupported-continue", correlation: commandId, level: FailureLog.Level.Warning);
            return new(CommandAcceptance.Unknown, "ack-unsupported");
        }
        var deadline = DateTime.UtcNow.AddMilliseconds(1500);
        while (DateTime.UtcNow < deadline)
        {
            AckFrame? ack;
            try { ack = gateway.TryReadAck(commandId); }
            catch (Exception error)
            {
                FailureLog.Write("dispatch.ack-read-continue", error, commandId, level: FailureLog.Level.Warning);
                return new(CommandAcceptance.Unknown, "ack-read-error");
            }
            if (ack is not null)
            {
                if (ack.Ok) return new(CommandAcceptance.Accepted, string.Empty);
                FailureLog.Write("dispatch.ack-rejected", correlation: commandId);
                return new(CommandAcceptance.Rejected, "ack-rejected");
            }
            await Task.Delay(100).ConfigureAwait(true);
        }
        FailureLog.Write("dispatch.ack-timeout-continue", correlation: commandId);
        return new(CommandAcceptance.Unknown, "ack-timeout");
    }

    // Consume on the owner thread. A presentation failure must not swallow a terminal tick.
    internal static void ApplyRemoteStatus(RdpChannelSession session, RdpStatus? status, DateTimeOffset now, int timeout,
        Action<RdpChannelSession, RdpChannelTick> display, Action<RdpChannelSession, RdpChannelTick?> preview,
        Action<RdpChannelSession, RdpChannelTick> complete)
    {
        var tick = status == null ? null : session.Tick(status, now, timeout);
        try
        {
            if (tick != null) display(session, tick);
            preview(session, tick);
        }
        finally { if (tick is { CompletionSignaled: true }) complete(session, tick); }
    }

    internal static bool RetryStop(RdpChannelSession session, DateTimeOffset now, Action<string> rejected)
    {
        if (!session.NeedsStopResend(now)) return false;
        if (!session.WriteStop(session.StopEmergency, out var error, session.StopScriptOnly))
        {
            FailureLog.Write("dispatch.resend-stop-write-failed", correlation: session.CommandId, code: session.StopSendCount);
            rejected(error);
            return false;
        }
        session.MarkStopResent(now);
        return true;
    }

    internal static RunPartResult BuildSessionCompletion(RdpChannelSession session, RdpChannelTick tick, bool stopped,
        string correlation)
    {
        var abnormal = tick.Abnormal && !stopped;
        try
        {
            if (abnormal) FailureLog.Write("dispatch.agent-reported-abnormal", correlation: correlation);
            return RunHostActions.BuildRemoteCompletion(session.DisplayName, tick.Status, session.Events, session.StallReasons, stopped, abnormal);
        }
        catch (Exception error)
        {
            FailureLog.Write("dispatch.compose-channel-completion", error, correlation);
            return new(session.DisplayName, true, abnormal, "代理已报告结束，生成通道汇总时失败", null, stopped);
        }
    }
}
