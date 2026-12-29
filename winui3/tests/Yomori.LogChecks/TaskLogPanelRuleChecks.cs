using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;

internal static class TaskLogPanelRuleChecks
{
    internal static void Check()
    {
        var outcomes = new (string Name, Func<TaskLogModelInput, Task<int?>> Classify)[]
        {
            ("null", _ => Task.FromResult<int?>(null)),
            ("0", _ => Task.FromResult<int?>(0)),
            ("2", _ => Task.FromResult<int?>(2)),
            ("4", _ => Task.FromResult<int?>(4)),
            ("5", _ => Task.FromResult<int?>(5)),
            ("exception", _ => throw new InvalidOperationException("rule-owned event reached the model")),
        };
        var rules = new[]
        {
            AdaptedLine("任务失败：每日委托（00:12）", "✗ 任务 DailyMission 失败",
                ExternalLogKind.TaskFail, ExternalLogLevel.Error, "[Tasker.Task.Failed] entry=DailyMission"),
            AdaptedLine("✗ 节点失败：点开好友菜单", "  ✗ VisitFriendsMenuAssistControlNexus 失败",
                ExternalLogKind.NodeFail, ExternalLogLevel.Error, "Node.PipelineNode.Failed"),
            AdaptedLine("任务失败：正在重试到达路径", "⚠ 当前体力不足，正在重试",
                ExternalLogKind.Warn, ExternalLogLevel.Warn, "[WRN] current stamina is insufficient"),
        };

        foreach (var rule in rules)
        foreach (var outcome in outcomes)
        {
            var calls = 0;
            var panel = new TaskLogPanel(input =>
            {
                calls++;
                return outcome.Classify(input);
            });
            var output = panel.Prepare(rule, "rule-owned").GetAwaiter().GetResult();

            Assert(calls == 0,
                $"{rule.Kind} must not call the model for outcome {outcome.Name}");
            Equal(rule.PanelText, output.PanelText,
                $"{rule.Kind} panel text must survive model outcome {outcome.Name}");
            Equal(rule.Kind, output.Kind,
                $"{rule.Kind} kind must survive model outcome {outcome.Name}");
            Equal(rule.ArchiveText, output.ArchiveText,
                $"{rule.Kind} archive text must survive model outcome {outcome.Name}");
            Assert(output.AnalysisComplete,
                $"{rule.Kind} must settle without waiting for model output");
        }

        var plainCalls = 0;
        var plain = new ExternalLogLine
        {
            Text = "观察到普通状态",
            NodeText = "原始普通状态",
            Raw = "raw plain row",
            Kind = ExternalLogKind.Plain,
            Level = ExternalLogLevel.Info,
            Compact = true,
        };
        var plainPanel = new TaskLogPanel(input =>
        {
            plainCalls++;
            return Task.FromResult<int?>(2);
        });
        var plainOutput = plainPanel.Prepare(plain, "plain-control").GetAwaiter().GetResult();
        Assert(plainCalls == 1 && plainOutput.Kind == ExternalLogKind.Notice &&
               plainOutput.PanelText == plain.Text && plainOutput.ArchiveText == plain.ArchiveText,
            "Plain rows still receive normal model supplementation");
    }

    private static ExternalLogLine AdaptedLine(string panelText, string archiveText, ExternalLogKind kind,
        ExternalLogLevel level, string raw)
    {
        var projection = ExternalLogProjection.CompactLine(panelText, archiveText, kind, "12:34:56", level);
        Assert(projection.Emit && projection.PanelText == panelText &&
               projection.NodeText == archiveText && projection.Kind == kind,
            "The adapter projection fixture must retain its own panel, archive and kind");
        return new ExternalLogLine
        {
            Text = projection.PanelText,
            NodeText = projection.NodeText,
            Raw = raw,
            Kind = projection.Kind,
            Level = projection.Level ?? level,
            Compact = projection.Compact,
            SourceTime = projection.SourceTime,
        };
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}; expected '{expected}', actual '{actual}'");
    }
}
