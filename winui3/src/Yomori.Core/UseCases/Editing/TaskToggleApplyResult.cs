using Yomori.UseCases.Configuration;

namespace Yomori.UseCases.Editing;

/// <summary>任务开关校验或保存失败的原因。</summary>
public enum TaskToggleFailureReason
{
    None,
    Running,
    ConfigInProgress,
    InvalidTask,
    SaveRejected,
}

/// <summary>任务开关应用结果，供页面兼容入口和静态测试共同使用。</summary>
public readonly record struct TaskToggleApplyResult(
    bool Succeeded,
    TaskToggleFailureReason FailureReason,
    ConfigEditResult SaveResult)
{
    public static TaskToggleApplyResult Success =>
        new(true, TaskToggleFailureReason.None, ConfigEditResult.Success);

    public static TaskToggleApplyResult Rejected(TaskToggleFailureReason reason) =>
        new(false, reason, ConfigEditResult.Failed(ConfigEditFailureStage.None));
}
