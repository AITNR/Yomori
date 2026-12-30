using System;
using System.Collections.Generic;
using System.IO;
using Yomori.Helpers;
using Yomori.Models;
using CleanupResult = Yomori.Services.ScriptRunner.CleanupResult;

namespace Yomori.Services.Scripting;

/// <summary>Resolves exit cleanup targets and reports the proof from this task's scope; never widens the scope.</summary>
internal static class ScriptTaskExitCleanup
{
    internal static CleanupResult CloseGamesAfterScriptExit(TaskConfig task, string correlation,
        Func<string, HashSet<string>, CleanupResult> stopOwnedGames, Action<string> Log)
    {
        const string cleanupStage = "脚本退出后关闭游戏";
        var games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in KeywordHelper.Normalize(task.GameProcess))
        {
            var stage = "resolve-target";
            try
            {
                var name = ProcessHelper.BareImageName(Path.GetFileName(item));
                stage = "validate-name";
                if (name.Length == 0) return new CleanupResult(false, cleanupStage, correlation);
                games.Add(name);
                continue;
            }
            catch (ArgumentException) when (stage == "resolve-target") {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.script-runner.close-games-after-s.72f5dc89", handledRoute: true);
            }
            return new CleanupResult(false, cleanupStage, correlation);
        }
        var result = stopOwnedGames(cleanupStage, games);
        Log(result.Confirmed
            ? $"任务「{task.DisplayName}」已确认本次启动的目标游戏进程退出。"
            : $"任务「{task.DisplayName}」无法确认本次游戏进程的归属或退出状态。诊断编号 {correlation}。");
        return result;
    }
}
