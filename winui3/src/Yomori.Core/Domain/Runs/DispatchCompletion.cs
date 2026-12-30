namespace Yomori.Domain.Runs;

/// <summary>主控轮询的完成信号及结果分类。调用方仍负责核对会话并执行一次性结算。</summary>
public static class DispatchCompletion
{
    public static bool CompletionSignaled(bool awaitingAgent, bool sawFinished, string? phase) =>
        !awaitingAgent && (sawFinished || phase is "done" or "stopped" or "error");

    public static bool Abnormal(bool awaitingAgent, bool finishedAbnormal, string? phase) =>
        !awaitingAgent && (finishedAbnormal || phase == "error");

    /// <summary>仅在已收到完成信号时分类。手动停止优先于代理上报的异常。</summary>
    public static DispatchExecutionResult Classify(bool stopRequested, string? phase, bool abnormal) =>
        stopRequested || phase == "stopped" ? DispatchExecutionResult.Stopped :
        abnormal ? DispatchExecutionResult.Failed : DispatchExecutionResult.Succeeded;
}
