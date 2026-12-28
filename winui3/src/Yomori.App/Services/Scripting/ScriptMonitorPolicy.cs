using System.Collections.Generic;
using Yomori.Helpers;
using Yomori.Models;

namespace Yomori.Services.Scripting;

/// <summary>纯监控策略：选择监控目标、判定连续缺失。采样、日志和进程资源仍由 Runner 持有。</summary>
internal static class ScriptMonitorPolicy
{
    internal const double MonitorAbsentGraceSeconds = 15.0;
    internal const double MonitorDetectDeadlineSeconds = 180.0;

    /// <summary>One task's evidence-only monitor state. Does not log, dispatch or own any process.</summary>
    internal sealed class Progress
    {
        internal readonly record struct Observation(bool FirstPresent = false, bool AbsenceStarted = false,
            bool AbsenceConfirmed = false, bool FirstLauncherExit = false, bool AppearanceDeadline = false);

        private bool _monitorSeen;
        private double? _launcherExitedAt;
        private double? _monitorAbsentSince;

        internal Observation Observe(bool present, bool complete, bool launcherExited, bool monitorOkWindow,
            double now, int timeoutSeconds)
        {
            var previouslyAbsent = _monitorAbsentSince.HasValue;
            var absenceConfirmed = _monitorSeen &&
                ConfirmedMonitorAbsence(ref _monitorAbsentSince, present, complete, now);
            if (present)
            {
                if (_monitorSeen) return default;
                _monitorSeen = true;
                return new(FirstPresent: true);
            }
            if (_monitorSeen)
            {
                if (!previouslyAbsent && _monitorAbsentSince.HasValue) return new(AbsenceStarted: true);
                if (absenceConfirmed) return new(AbsenceConfirmed: true);
                return default;
            }
            if (!launcherExited) return default;
            var firstExit = _launcherExitedAt is null;
            _launcherExitedAt ??= now;
            var detectionElapsed = monitorOkWindow ? now - _launcherExitedAt.Value : now;
            return new(FirstLauncherExit: firstExit,
                AppearanceDeadline: detectionElapsed >= MonitorDetectDeadlineSeconds &&
                    (!monitorOkWindow || timeoutSeconds <= 0 || now < timeoutSeconds));
        }
    }

    internal static MonitorSpec BuildMonitorSpec(TaskConfig task)
    {
        if (task.UsesScriptExitCleanup) return new MonitorSpec();

        if (task.UsesOkWindowMonitor)
        {
            return new MonitorSpec
            {
                Kind = MonitorKinds.Window,
                Label = "OK 脚本主窗口",
                Keywords = new List<string> { "ok" },
                Source = "window_process_keyword",
            };
        }

        var windowKeywords = KeywordHelper.Normalize(task.WindowKeywords);
        var processKeywords = KeywordHelper.Normalize(task.ProcessKeywords);
        var legacyKeyword = (task.WaitProcessName ?? string.Empty).Trim();

        if (windowKeywords.Count > 0)
        {
            return new MonitorSpec
            {
                Kind = MonitorKinds.Window,
                Label = "游戏窗口关键词",
                Keywords = windowKeywords,
                Source = "window_keywords",
            };
        }

        if (processKeywords.Count > 0)
        {
            return new MonitorSpec
            {
                Kind = MonitorKinds.Process,
                Label = "目标进程关键词",
                Keywords = processKeywords,
                Source = "process_keywords",
            };
        }

        if (task.WaitMode == WaitModes.WindowTitle && legacyKeyword.Length > 0)
        {
            return new MonitorSpec
            {
                Kind = MonitorKinds.Window,
                Label = "窗口标题关键词",
                Keywords = new List<string> { legacyKeyword },
                Source = "legacy_wait_mode",
            };
        }

        if (task.WaitMode == WaitModes.CmdlineKeyword && legacyKeyword.Length > 0)
        {
            return new MonitorSpec
            {
                Kind = MonitorKinds.Cmdline,
                Label = "命令行关键词",
                Keywords = new List<string> { legacyKeyword },
                Source = "legacy_wait_mode",
            };
        }

        if (task.WaitMode == WaitModes.ProcessName && legacyKeyword.Length > 0)
        {
            return new MonitorSpec
            {
                Kind = MonitorKinds.Process,
                Label = "目标进程关键词",
                Keywords = new List<string> { legacyKeyword },
                Source = "legacy_wait_mode",
            };
        }

        return new MonitorSpec
        {
            Kind = MonitorKinds.Direct,
            Label = "直接启动进程",
            Keywords = new List<string>(),
            Source = "direct_process",
        };
    }

    internal static bool ConfirmedMonitorAbsence(ref double? since, bool present, bool complete, double now)
    {
        if (present || !complete)
        {
            since = null;
            return false;
        }
        return now - (since ??= now) >= MonitorAbsentGraceSeconds;
    }
}
