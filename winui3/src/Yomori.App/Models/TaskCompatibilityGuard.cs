// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;

namespace Yomori.Models;

public sealed class TaskCompatibilityIssue
{
    public TaskCompatibilityIssue(TaskConfig task, string taskId, string reason)
    {
        Task = task;
        TaskId = taskId;
        TaskName = string.IsNullOrWhiteSpace(task.Name) ? "未命名任务" : task.Name;
        Reason = reason;
    }

    public TaskConfig Task { get; }
    public string TaskId { get; }
    public string TaskName { get; }
    public string Reason { get; }
}

/// <summary>
/// 旧 MAS 任务只按三个兼容字段判定，不根据名称、脚本路径或目录猜测。
/// 检查结果只携带任务标识、显示名和通用原因，不包含兼容字段正文。
/// </summary>
public static class TaskCompatibilityGuard
{
    public const string LegacyMasUnavailableLabel = "当前版本无法执行（旧 MAS 任务）";
    public const string LegacyMasUnavailableSummary = "当前版本已移除该执行方式，任务不能运行。";

    public static bool IsLegacyMasTask(TaskConfig? task) =>
        task is not null &&
        (!string.IsNullOrEmpty(task.MasPlugin) ||
         !string.IsNullOrEmpty(task.MasCommunityHash) ||
         !string.IsNullOrEmpty(task.MasProfileJson));

    public static string ReasonFor(TaskConfig task)
    {
        var name = string.IsNullOrWhiteSpace(task.Name) ? "未命名任务" : task.Name;
        return $"任务「{name}」来自已移除的 MAS 功能，当前版本不会执行。请停用或删除该任务后重试。";
    }

    public static string StableTaskId(TaskConfig task)
    {
        if (!string.IsNullOrWhiteSpace(task.DailyPlanId)) return task.DailyPlanId!;
        if (!string.IsNullOrWhiteSpace(task.McpTaskId)) return task.McpTaskId!;
        return string.Empty;
    }

    public static bool IsEffectivelyEnabled(TaskConfig? task) =>
        task is not null && (task.Enabled || TaskTypeResolver.IsFinish(task));

    public static TaskCompatibilityIssue? FirstEnabledIssue(
        IEnumerable<TaskConfig?>? tasks,
        Func<TaskConfig, string?>? taskIdSelector = null)
    {
        foreach (var task in tasks ?? Array.Empty<TaskConfig?>())
        {
            if (!IsEffectivelyEnabled(task) || !IsLegacyMasTask(task)) continue;
            var taskId = taskIdSelector?.Invoke(task!);
            if (string.IsNullOrWhiteSpace(taskId)) taskId = StableTaskId(task!);
            return new TaskCompatibilityIssue(task!, taskId ?? string.Empty, ReasonFor(task!));
        }
        return null;
    }

    public static IReadOnlyList<TaskCompatibilityIssue> EnabledIssues(
        IEnumerable<TaskConfig?>? tasks,
        Func<TaskConfig, string?>? taskIdSelector = null)
    {
        var issues = new List<TaskCompatibilityIssue>();
        foreach (var task in tasks ?? Array.Empty<TaskConfig?>())
        {
            if (!IsEffectivelyEnabled(task) || !IsLegacyMasTask(task)) continue;
            var taskId = taskIdSelector?.Invoke(task!);
            if (string.IsNullOrWhiteSpace(taskId)) taskId = StableTaskId(task!);
            issues.Add(new TaskCompatibilityIssue(task!, taskId ?? string.Empty, ReasonFor(task!)));
        }
        return issues;
    }

    public static bool HasRunnableOrBlockedTask(IEnumerable<TaskConfig?>? tasks)
    {
        foreach (var task in tasks ?? Array.Empty<TaskConfig?>())
        {
            if (!IsEffectivelyEnabled(task)) continue;
            if (IsLegacyMasTask(task)) return true;
            if (TaskTypeResolver.IsScript(task) && !string.IsNullOrWhiteSpace(task!.ScriptPath)) return true;
        }
        return false;
    }
}
