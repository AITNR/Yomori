// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Yomori.Services;

namespace Yomori.Models;

/// <summary>识别结果的来源，界面上要如实显示（用户才知道哪一环是猜的）。</summary>
public enum LaunchConfidence
{
    /// <summary>四级都没命中，只剩通用模板。</summary>
    None = 0,

    /// <summary>只认出"用的是哪个通用前端"（MFAAvalonia / MaaPiCli …），不知道具体项目。</summary>
    Frontend = 1,

    /// <summary>按可执行文件名命中项目。</summary>
    FileName = 2,

    /// <summary>按 interface.json 里的 mirrorchyan_rid / name 命中项目（最可靠）。</summary>
    InterfaceJson = 3,
}

/// <summary>识别结果。</summary>
public sealed class LaunchResolution
{
    public LaunchProject? Project { get; init; }

    public LaunchFrontend? Frontend { get; init; }

    public LaunchConfidence Confidence { get; init; }

    /// <summary>给界面显示的一句话依据，如「已识别：M9A（依据 interface.json）」。</summary>
    public string Basis { get; init; } = string.Empty;

    public string ProjectId => Project?.Id ?? string.Empty;
}

/// <summary>
/// 识别 + 候选合并 + 命中反查 + 写字段。
///
/// **全部是纯函数**（输入只有预设库、脚本路径字符串、目录画像），不读盘、不碰 XAML ——
/// 这样冒烟工程能直接把 <c>Models/*.cs</c> 链过去跑断言（见计划书 §7.2）。
/// </summary>
public static class LaunchPresetResolver
{
    internal const string LegacyMarch7thMainArgs = "main --non-interactive --after-finish None";
    internal const string March7thMainExitArgs = "main --non-interactive --after-finish Exit";

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>参数归一：折叠空白、去首尾。大小写不合并（返回值仍可用于忽略大小写的比较）。</summary>
    public static string NormalizeArgs(string? args) =>
        Whitespace.Replace((args ?? string.Empty).Trim(), " ");

    /// <summary>两个参数串是否等价（多一个空格、大小写不同都算同一条）。</summary>
    public static bool SameArgs(string? a, string? b) =>
        string.Equals(NormalizeArgs(a), NormalizeArgs(b), StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- 识别

    /// <summary>
    /// 四级识别（优先级从高到低）：
    /// L2 目录画像（interface.json 的 rid / name，最可靠）→ L1 文件名 → L3 通用前端 → L4 兜底。
    ///
    /// L2 排在 L1 前面是有意的：文件名可能被用户改过，而 rid 是项目自己写死的。
    /// </summary>
    public static LaunchResolution Resolve(LaunchPresetLibrary library, string? scriptPath, LauncherProfile? profile)
    {
        if (library is null)
        {
            return new LaunchResolution { Confidence = LaunchConfidence.None, Basis = "预设库为空" };
        }

        var exeName = FileName(scriptPath);

        // L2：interface.json 的 rid / name
        if (profile is not null && (profile.MirrorchyanRid.Length > 0 || profile.InterfaceName.Length > 0))
        {
            foreach (var project in library.Projects)
            {
                if (project.Id.Length > 0 && SameProjectKey(project.Id, profile.MirrorchyanRid))
                {
                    return new LaunchResolution
                    {
                        Project = project,
                        Frontend = PickFrontend(library, exeName, project),
                        Confidence = LaunchConfidence.InterfaceJson,
                        Basis = $"已识别：{project.Name}（依据 interface.json 的 mirrorchyan_rid）",
                    };
                }
            }

            foreach (var project in library.Projects)
            {
                if (SameProjectKey(project.Name, profile.InterfaceName))
                {
                    return new LaunchResolution
                    {
                        Project = project,
                        Frontend = PickFrontend(library, exeName, project),
                        Confidence = LaunchConfidence.InterfaceJson,
                        Basis = $"已识别：{project.Name}（依据 interface.json 的 name）",
                    };
                }
            }
        }

        // L1：可执行文件名
        if (exeName.Length > 0)
        {
            foreach (var project in library.Projects)
            {
                foreach (var entry in project.Entries)
                {
                    if (FileName(entry).Equals(exeName, StringComparison.OrdinalIgnoreCase))
                    {
                        return new LaunchResolution
                        {
                            Project = project,
                            Frontend = PickFrontend(library, exeName, project),
                            Confidence = LaunchConfidence.FileName,
                            Basis = $"已识别：{project.Name}（依据文件名）",
                        };
                    }
                }
            }
        }

        // L3：通用前端的 exe（MFAAvalonia.exe / MaaPiCli.exe / mxu.exe / MFW.exe）
        if (exeName.Length > 0)
        {
            foreach (var frontend in library.Frontends)
            {
                foreach (var entry in frontend.Entries)
                {
                    if (FileName(entry).Equals(exeName, StringComparison.OrdinalIgnoreCase))
                    {
                        return new LaunchResolution
                        {
                            Frontend = frontend,
                            Confidence = LaunchConfidence.Frontend,
                            Basis = $"未收录项目，使用通用前端参数（{frontend.Name}）",
                        };
                    }
                }
            }
        }

        // L4：兜底 —— 只有"不带参数启动"
        return new LaunchResolution
        {
            Frontend = FindFrontend(library, "generic") ?? (library.Frontends.Count > 0 ? library.Frontends[0] : null),
            Confidence = LaunchConfidence.None,
            Basis = "未收录这个脚本，参数可手动填写",
        };
    }

    public static LaunchFrontend? FindFrontend(LaunchPresetLibrary library, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        foreach (var frontend in library.Frontends)
        {
            if (string.Equals(frontend.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return frontend;
            }
        }

        return null;
    }

    public static LaunchResolution ForProject(LaunchPresetLibrary library, LaunchProject project, string? scriptPath) => new()
    {
        Project = project,
        Frontend = PickFrontend(library, FileName(scriptPath), project),
        Basis = $"已选项目 · {project.Name}",
    };

    /// <summary>
    /// 决定用哪套前端参数：**先看用户选的那个 exe 本身是谁**，再回落到项目声明的前端。
    ///
    /// 为什么必须是这个顺序：同一个 MaaFramework 项目里可能同时带 <c>M9A.exe</c>（MFAAvalonia 壳）
    /// 和 <c>MaaPiCli.exe</c>（框架命令行）。用户选的是后者时，项目声明的 mfaa 参数
    /// （<c>--autostart</c>）对它完全无效 —— 它只认 <c>-d</c>。
    /// </summary>
    private static LaunchFrontend? PickFrontend(LaunchPresetLibrary library, string exeName, LaunchProject project)
    {
        if (exeName.Length > 0)
        {
            foreach (var frontend in library.Frontends)
            {
                foreach (var entry in frontend.Entries)
                {
                    if (FileName(entry).Equals(exeName, StringComparison.OrdinalIgnoreCase))
                    {
                        return frontend;
                    }
                }
            }
        }

        return FindFrontend(library, project.Frontend);
    }

    // ---------------------------------------------------------------- 候选

    /// <summary>
    /// 合并候选：项目自带参数在前（更具体），前端通用参数在后；按归一后的参数去重。
    /// 只保留"能直接跑"的（不含占位符、所需文件存在）。
    /// </summary>
    public static List<LaunchChoice> BuildChoices(
        LaunchResolution resolution, LauncherProfile? profile, out string manualHint)
    {
        var choices = new List<LaunchChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        manualHint = string.Empty;

        var usesOkFrontend = resolution?.Frontend?.Id == "oks";
        if (resolution?.Project is { } project)
        {
            // 项目自己的清理登记优先；没有就整块用前端那份（与 log 段的继承规则一致）
            var cleanup = project.Cleanup ?? resolution.Frontend?.Cleanup;
            AppendCommandList(choices, seen, project.Commands, project.Id, project.Name, profile, cleanup,
                usesOkFrontend || project.Id == "okap");
            if (manualHint.Length == 0)
            {
                manualHint = project.ManualHint;
            }
        }

        if (resolution?.Frontend is { } frontend && !(frontend.Id == "mfaa" &&
            resolution.ProjectId is "baah" or "maaash" or "maanikki" or "maayuan" or "maaqnzl" or "maafgo" or "maaresonance" or "maagf2"))
        {
            AppendCommandList(choices, seen, frontend.Commands, resolution.ProjectId, frontend.Name, profile, frontend.Cleanup,
                usesOkFrontend);
            if (manualHint.Length == 0)
            {
                manualHint = frontend.ManualHint;
            }
        }

        return choices;
    }

    private static void AppendCommandList(
        List<LaunchChoice> choices, HashSet<string> seen, List<LaunchCommand>? commands,
        string projectId, string projectName, LauncherProfile? profile, LaunchCleanup? cleanup, bool usesOkFrontend)
    {
        if (commands is null)
        {
            return;
        }

        foreach (var command in commands)
        {
            if (!command.CanSelect)
            {
                continue;   // 含占位符：v2.1 不进下拉，靠说明行给手写模板
            }

            if (command.RequiresFile.Length > 0 && profile is not null && !profile.HasFile(command.RequiresFile))
            {
                continue;   // 依赖的文件不在（如 MaaPiCli 没配置过），这条必然失败
            }

            var args = command.Args;
            var summary = command.Summary;
            var label = command.Name;
            if (projectId == "oknte" && usesOkFrontend && args is "-t 1" or "-t 1 -e")
            {
                args = args.Replace("-t 1", "-t 2", StringComparison.Ordinal);
                label = "异环日常 · 第 2 项";
                summary = args.EndsWith(" -e", StringComparison.Ordinal) ? "日常完成后退出，请核对任务顺序" : "日常完成后保留窗口，请核对任务顺序";
            }
            var monitor = command.Monitor;
            // 旧在线适配包的版本可能高于内置基线，只修正它提供的这条候选。
            if (projectId == "m7a" && command.Id == "main" && args.Trim() == LegacyMarch7thMainArgs)
            {
                args = March7thMainExitArgs;
                const string exitSummary = "完成后退出游戏，Windows 会话继续运行。此参数覆盖三月七小助手的「任务完成后」设置。";
                summary = string.IsNullOrWhiteSpace(summary) ? exitSummary : $"{summary}。{exitSummary}";
            }

            // 已缓存的旧适配包仍可能给这几条 OK 命令推荐直接等待。
            if (usesOkFrontend && (command.Id is "task1-exit" or "task1") &&
                (monitor is null || monitor.Kind == MonitorKinds.Direct))
            {
                monitor = new LaunchMonitor { Kind = MonitorKinds.Window, WindowProcessKeyword = "ok" };
                if (command.Id == "task1" && projectId != "oknte") summary = "跑完停在界面，关闭脚本窗口后队列继续";
            }

            var key = NormalizeArgs(args);
            if (!seen.Add(key))
            {
                continue;
            }

            choices.Add(new LaunchChoice
            {
                ProjectId = projectId,
                ProjectName = projectName,
                CommandId = command.Id,
                Args = args,
                Detail = string.IsNullOrWhiteSpace(summary)
                    ? label
                    : $"{label} · {summary}",
                Summary = summary,
                Precondition = command.Precondition,
                Primary = command.Primary,
                Volatile = command.Volatile,
                Verified = command.Verified,
                TimeoutMinutes = command.TimeoutMinutes,
                Monitor = monitor,
                Cleanup = cleanup,
            });
        }
    }

    /// <summary>主推项（<see cref="LaunchChoice.Primary"/>），没有就返回第一项。</summary>
    public static LaunchChoice? Primary(List<LaunchChoice>? choices)
    {
        if (choices is null || choices.Count == 0)
        {
            return null;
        }

        foreach (var choice in choices)
        {
            if (choice.Primary)
            {
                return choice;
            }
        }

        return choices[0];
    }

    // ---------------------------------------------------------------- 外部日志推荐值

    /// <summary>
    /// 解析「这次任务该跟哪个日志文件」的推荐值。**纯函数**：只查预设 + 目录画像，不读盘。
    ///
    /// <para>优先级（与计划书 §3.3 一致）：项目 <c>log</c> → <c>logsByEntry</c>（exe 名精确匹配）
    /// → 前端 <c>log</c> → 无。</para>
    ///
    /// <para>为什么 exe 名匹配排在前端之前：L4 兜底永远会给出 <c>generic</c> 前端，
    /// 若前端优先，兜底表就永远轮不到（AUTO-MAS 这类不在 55 个项目里的工具全部落到通用探测）。
    /// exe 名是精确匹配，比"某个壳的默认值"更具体。</para>
    ///
    /// <para>为什么项目要整块盖掉前端：三月七的 <c>debug\</c> 只有异常截图，业务日志在
    /// <c>logs\</c>；若按字段合并，会得到"目录取项目、模式取壳"的半对半错组合，
    /// 出问题时无法解释到底是哪一层错了。</para>
    ///
    /// <para>目录候选按预设顺序逐个查 <see cref="LauncherProfile.ExistingRelativeDirs"/>，
    /// **只取第一个存在的**：采集器一次只跟一个根路径。</para>
    /// </summary>
    public static LaunchLogPlan? ResolveLog(
        LaunchPresetLibrary? library, LaunchResolution? resolution, LauncherProfile? profile, string? scriptPath,
        bool useKnownLogLocation = false)
    {
        if (library is null)
        {
            return null;
        }

        var preset = resolution?.Project?.Log;
        var presetId = resolution?.Project?.Id ?? string.Empty;
        var presetName = resolution?.Project?.Name ?? string.Empty;

        // 兜底：不在 projects 里的工具（AUTO-MAS 之类）按 exe 名精确匹配，优先于壳的默认值
        if (preset is null)
        {
            var exeName = FileName(scriptPath);
            if (exeName.Length > 0)
            {
                foreach (var entry in library.LogsByEntry)
                {
                    if (entry.Log is null || !MatchesEntry(entry, exeName))
                    {
                        continue;
                    }

                    preset = entry.Log;
                    presetId = $"entry:{exeName.ToLowerInvariant()}";
                    presetName = exeName;
                    break;
                }
            }
        }

        if (preset is null && resolution?.Frontend is { } frontend)
        {
            preset = frontend.Log;
            presetId = frontend.Id;
            presetName = frontend.Name;
        }

        if (preset is null)
        {
            return null;
        }

        const string okApPortableLogs = "data/apps/ok-ap/working/logs";
        var directory = useKnownLogLocation && presetId.Equals("okap", StringComparison.OrdinalIgnoreCase)
            && string.Equals(FileName(scriptPath), "ok-ap.cmd", StringComparison.OrdinalIgnoreCase)
            && preset.Dirs.Exists(dir => dir.Replace('\\', '/').Equals(okApPortableLogs, StringComparison.OrdinalIgnoreCase))
            && Path.GetDirectoryName(scriptPath) is { Length: > 0 } root
            ? CombineUnder(root, okApPortableLogs) : string.Empty;
        if (directory.Length == 0 && profile is not null && profile.ExeDirectory.Length > 0)
        {
            foreach (var candidate in preset.Dirs)
            {
                var relative = (candidate ?? string.Empty).Trim();
                if (relative.Length == 0 || !profile.HasRelativeDir(relative))
                {
                    continue;
                }

                directory = CombineUnder(profile.ExeDirectory, relative);
                break;
            }
        }

        // 明确选过的项目可使用已核实的唯一位置，目录可能要等脚本首次启动后才创建。
        if (directory.Length == 0 && useKnownLogLocation && preset.Enabled && preset.Dirs.Count == 1
            && LaunchLogConfidences.Normalize(preset.Confidence) != LaunchLogConfidences.Guess
            && !string.IsNullOrWhiteSpace(preset.Dirs[0]) && !string.IsNullOrWhiteSpace(scriptPath))
        {
            var exeDirectory = Path.GetDirectoryName(scriptPath);
            if (!string.IsNullOrWhiteSpace(exeDirectory)) directory = CombineUnder(exeDirectory, preset.Dirs[0]);
        }

        return new LaunchLogPlan
        {
            PresetId = presetId,
            PresetName = presetName,
            Enabled = preset.Enabled,
            Directory = directory,
            Pattern = ExternalLogDefaults.NormalizePattern(preset.Pattern),
            Encoding = ExternalLogEncodings.Normalize(preset.Encoding),
            FollowTail = preset.FollowTail,
            Recursive = preset.Recursive,
            Keywords = new List<string>(preset.Keywords ?? new List<string>()),
            Summary = preset.Summary ?? string.Empty,
            Source = preset.Source ?? string.Empty,
            Confidence = LaunchLogConfidences.Normalize(preset.Confidence),
            Basis = LaunchLogConfidences.Describe(preset.Confidence),
        };
    }

    /// <summary>兜底条目里有没有这个 exe 名。</summary>
    private static bool MatchesEntry(LaunchLogEntry entry, string exeName)
    {
        foreach (var item in entry.Entries)
        {
            if (FileName(item).Equals(exeName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 把相对目录拼到 exe 目录下。**在这里拼、不提前展开成绝对路径**：
    /// 远程执行时由执行账户解析，主控端不应写入自己机器上的路径。
    /// </summary>
    private static string CombineUnder(string exeDirectory, string relativePath)
    {
        var normalized = (relativePath ?? string.Empty).Trim()
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar)
            .Trim(Path.DirectorySeparatorChar);

        if (normalized.Length == 0)
        {
            return exeDirectory;
        }

        try
        {
            return Path.GetFullPath(Path.Combine(exeDirectory, normalized));
        }
        catch (Exception error)
        {
            FailureLog.Write("launch-preset.resolve-directory", error, level: FailureLog.Level.Warning);
            return string.Empty;
        }
    }

    /// <summary>按文本反查命中的候选（**不用 SelectedItem**：手打时它永远是 null）。</summary>
    public static LaunchChoice? Match(List<LaunchChoice>? choices, string? args)
    {
        if (choices is null || choices.Count == 0)
        {
            return null;
        }

        var normalized = NormalizeArgs(args);
        foreach (var choice in choices)
        {
            if (SameArgs(choice.Args, normalized))
            {
                return choice;
            }
        }

        return null;
    }

    /// <summary>
    /// 最接近的一条（编辑距离），只用于"你可能想写的是…"的提示，**绝不自动替换**。
    /// 找不到足够接近的就返回 null。
    /// </summary>
    public static LaunchChoice? Nearest(List<LaunchChoice>? choices, string? args)
    {
        if (choices is null || choices.Count == 0)
        {
            return null;
        }

        var target = NormalizeArgs(args).ToLowerInvariant();
        if (target.Length == 0)
        {
            return null;
        }

        LaunchChoice? best = null;
        var bestDistance = int.MaxValue;
        foreach (var choice in choices)
        {
            var candidate = NormalizeArgs(choice.Args).ToLowerInvariant();
            if (candidate.Length == 0)
            {
                continue;
            }

            var distance = Distance(target, candidate);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = choice;
            }
        }

        if (best is null)
        {
            return null;
        }

        var limit = Math.Max(2, target.Length / 3);
        return bestDistance <= limit ? best : null;
    }

    // ---------------------------------------------------------------- 应用

    /// <summary>
    /// 把一条候选写进任务。
    ///
    /// <paramref name="applyRecommended"/> = 界面上的「同时套用推荐设置」：
    /// 打开时顺带写超时、完成判断（三选一，绝不两种同时写）、清理登记、外部日志五项。
    ///
    /// <para>**永不覆盖**通道归属、并发、任务名 —— 那些是"这台机器"的信息，与启动参数无关。
    /// 清理三栏与两个关键词栏则受 <see cref="TaskConfig.CleanupTouched"/> 控制：
    /// 用户在界面上手改过任一个之后，这些字段一律不再自动写入（三栏另外还遵守"只填空"）。</para>
    ///
    /// <para><paramref name="logPlan"/> 为 null 或为空时不写日志字段：探测不到目录就
    /// 不启用（写一个不存在的路径会静默采集不到，比不启用更难查）。</para>
    /// </summary>
    public static void Apply(
        LaunchChoice choice, TaskConfig task, bool applyRecommended, LaunchLogPlan? logPlan, int rev)
    {
        if (choice is null || task is null)
        {
            return;
        }

        task.UseArgs = true;
        task.Args = choice.Args;
        task.LaunchPresetId = choice.Key;
        task.LaunchPresetRev = rev;

        if (!applyRecommended)
        {
            return;
        }

        if (choice.TimeoutMinutes > 0)
        {
            task.TimeoutMinutes = choice.TimeoutMinutes;
        }

        var monitor = choice.Monitor;
        if (monitor is not null && !task.CleanupTouched)
        {
            var usedOkWindow = task.UsesOkWindowMonitor;
            task.WindowProcessKeyword = monitor.WindowProcessKeyword;
            if (usedOkWindow && task.WindowProcessKeyword is null)
            {
                task.WaitMode = WaitModes.DirectProcess;
            }

            switch (monitor.Kind)
            {
                case MonitorKinds.Window:
                    if (task.WindowProcessKeyword == "ok")
                    {
                        task.WaitMode = WaitModes.WindowTitle;
                        break;
                    }
                    task.WindowKeywords = new List<string>(monitor.Keywords);
                    task.ProcessKeywords = new List<string>();
                    break;

                case MonitorKinds.Process:
                    task.ProcessKeywords = new List<string>(monitor.Keywords);
                    task.WindowKeywords = new List<string>();
                    break;

                default:
                    // direct：只看本程序直接启动的进程；关键词必须清空，
                    // 否则 BuildMonitorSpec 会按 window/process 覆盖掉"等直接进程"。
                    task.WaitMode = WaitModes.DirectProcess;
                    task.ProcessKeywords = new List<string>();
                    task.WindowKeywords = new List<string>();
                    break;
            }
        }

        // 「进程清理登记」：只填空栏，不覆盖已有值。
        // 【为什么这里必须判 CleanupTouched】上面那句"永不覆盖清理进程名"的承诺，原先只写在注释里、
        // 代码里并没有兑现 —— 用户手填的 LauncherProcess/MainProcess/GameProcess 会被预设一路忽略，
        // ProcessKeywords 更是被无条件替换。现在把"用户动过"这件事记进 CleanupTouched：
        // 置位后关键词与三栏一个字都不碰，由用户自己负责。
        if (choice.Cleanup is { } cleanup && cleanup.IsUsable && !task.CleanupTouched)
        {
            if (task.LauncherProcess.Trim().Length == 0)
            {
                task.LauncherProcess = JoinNames(cleanup.Launcher);
            }

            if (task.MainProcess.Trim().Length == 0)
            {
                task.MainProcess = JoinNames(cleanup.Main);
            }

            if (task.GameProcess.Trim().Length == 0)
            {
                task.GameProcess = JoinNames(cleanup.Game);
            }

            task.CleanupPresetId = choice.Key;
            task.CleanupRev = rev;
        }

        ApplyLog(task, logPlan, rev);
    }

    public static void ApplyLog(TaskConfig task, LaunchLogPlan? logPlan, int rev, bool clearMissingDirectory = false)
    {
        // 日志：预设只「填入」不「锁定」。用户手改过（ExternalLogTouched）就一个字不动 ——
        // 否则每次换脚本重算都会把他刚填的路径冲掉。
        if (logPlan is null || task.ExternalLogTouched)
        {
            return;
        }

        if (!logPlan.Enabled)
        {
            // 该项目不落盘：显式关掉，并且绝不写路径（写了就永远在等一个不会出现的文件）
            task.ExternalLogEnabled = false;
            task.ExternalLogPresetId = logPlan.PresetId;
            task.ExternalLogRev = rev;
            return;
        }

        if (!logPlan.HasDirectory)
        {
            if (clearMissingDirectory && task.ExternalLogPresetId.Length > 0)
            {
                task.ExternalLogEnabled = false;
                task.ExternalLogPath = string.Empty;
                task.ExternalLogPresetId = string.Empty;
            }
            // 启用但目录没探测到：保持现状。既不能写不存在的路径，也不该关掉用户原本开着的采集
            return;
        }

        task.ExternalLogEnabled = true;
        task.ExternalLogPath = logPlan.Directory;
        task.ExternalLogPattern = logPlan.Pattern;
        task.ExternalLogEncoding = logPlan.Encoding;
        task.ExternalLogFollowTail = logPlan.FollowTail;
        task.ExternalLogRecursive = logPlan.Recursive;
        if (logPlan.Keywords.Count > 0)
        {
            task.ExternalLogKeywords = new List<string>(logPlan.Keywords);
        }

        task.ExternalLogPresetId = logPlan.PresetId;
        task.ExternalLogRev = rev;
    }

    // ---------------------------------------------------------------- 内部

    /// <summary>
    /// 把预设里的名字列表拼成 <c>TaskConfig</c> 用的分号串（`A; B`）。
    ///
    /// <para>为什么用分号而不是只取第一个：一个游戏常常有多个必须一起收尾的进程
    /// （`Endfield.exe` + `PlatformProcess.exe` + `UnityCrashHandler64.exe`），
    /// 漏掉 `UnityCrashHandler64` 会让它挂着继续占文件。</para>
    ///
    /// <para>为什么要 Trim 并跳过空项：JSON 里手写时很容易留下尾随空格，
    /// 而按名清理是逐字比较，`"Endfield.exe "` 会静默打不中。</para>
    /// </summary>
    private static string JoinNames(List<string> names)
    {
        var parts = new List<string>();
        foreach (var name in names)
        {
            var text = (name ?? string.Empty).Trim();
            if (text.Length > 0)
            {
                parts.Add(text);
            }
        }

        return string.Join("; ", parts);
    }

    private static string FileName(string? pathOrName)
    {
        var text = (pathOrName ?? string.Empty).Trim().Trim('"');
        if (text.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFileName(text);
        }
        catch (ArgumentException error)
        {
            FailureLog.Write("launch-preset.read-name", error, level: FailureLog.Level.Warning);
            return text;
        }
    }

    private static bool SameProjectKey(string? a, string? b)
    {
        var left = (a ?? string.Empty).Replace(" ", string.Empty).Trim();
        var right = (b ?? string.Empty).Replace(" ", string.Empty).Trim();
        return left.Length > 0 && right.Length > 0 && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Levenshtein 距离（只用于"最接近的一条"提示，字符串都很短，不优化也能跑）。</summary>
    private static int Distance(string a, string b)
    {
        if (a.Length == 0)
        {
            return b.Length;
        }

        if (b.Length == 0)
        {
            return a.Length;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
