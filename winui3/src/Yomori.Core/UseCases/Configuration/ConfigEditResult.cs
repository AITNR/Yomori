namespace Yomori.UseCases.Configuration;

/// <summary>一次配置编辑事务的结果。结果只描述协调阶段，不携带用户数据或异常文本。</summary>
public readonly record struct ConfigEditResult(bool Succeeded, ConfigEditFailureStage FailureStage)
{
    public static ConfigEditResult Success => new(true, ConfigEditFailureStage.None);

    public static ConfigEditResult Failed(ConfigEditFailureStage stage) => new(false, stage);
}

/// <summary>配置编辑事务最后停留的阶段。</summary>
public enum ConfigEditFailureStage
{
    None,
    ConfigInProgress,
    Apply,
    Save,
    Rollback,
}
