using System;
using System.IO;
using Yomori.Models;

namespace Yomori.Services.Scripting;

/// <summary>
/// 脚本启动前的静态准备计划。只计算结果，不探测真实文件、不构造默认命令、不启动进程，
/// 也不生成关联编号、采集进程基线、默认写日志或推进任务完成；仅在显式开启诊断时记录固定 catch 路由。
/// </summary>
internal static class ScriptLaunchService
{
    /// <summary>
    /// 与 Runner 现有准备失败分支一一对应。启动尝试后的异常不属于这里，
    /// 特别是身份不可靠时仍必须由调用方保持 <c>CleanupUnconfirmed</c> 边界。
    /// </summary>
    internal enum PreparationStatus
    {
        Ready,
        EmptyScriptPath,
        ScriptNotFound,
        InvalidScriptPath,
        ScriptAccessFailed,
        CommandBuildFailed,
        OkApEnvironmentUnconfirmed,
    }

    internal sealed record Request(
        string? ScriptPath,
        string? ScriptProjectId,
        bool UseArgs,
        string? Args,
        string MonitorKind,
        bool UsesOkWindowMonitor,
        string WaitMode,
        string FallbackWorkingDirectory);

    internal sealed record CommandInput(
        string ScriptPath,
        string? OneDragonSourceRoot,
        bool UseArgs,
        string? Args);

    internal sealed record Command(string FileName, string Arguments);

    internal sealed record LaunchPlan(
        string ScriptPath,
        string? OneDragonSourceRoot,
        string FileName,
        string Arguments,
        string WorkingDirectory,
        string OkApWorkerPath,
        bool LaunchOkAp,
        bool TrackOkAp);

    internal sealed record Preparation(
        PreparationStatus Status,
        LaunchPlan? Plan = null,
        Exception? Error = null,
        string? FailedPath = null)
    {
        internal bool Ready => Status == PreparationStatus.Ready;
    }

    internal static Preparation Prepare(
        Request request,
        Func<string, FileAttributes> readAttributes,
        Func<CommandInput, Command> buildCommand)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(readAttributes);
        ArgumentNullException.ThrowIfNull(buildCommand);

        var scriptText = (request.ScriptPath ?? string.Empty).Trim();
        if (scriptText.Length == 0) return Failure(PreparationStatus.EmptyScriptPath);

        var scriptPath = scriptText;
        try
        {
            scriptPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(scriptText));
            if ((readAttributes(scriptPath) & FileAttributes.Directory) != 0)
                throw new ArgumentException("脚本入口不能是目录");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.script-launch-service.prepare.59f963ba", handledRoute: true);
            var status = ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => PreparationStatus.ScriptNotFound,
                ArgumentException or NotSupportedException or PathTooLongException => PreparationStatus.InvalidScriptPath,
                _ => PreparationStatus.ScriptAccessFailed,
            };
            return Failure(status, ex, scriptPath);
        }

        var sourceRoot = request.ScriptProjectId == OneDragonInstallation.ProjectId
            ? OneDragonInstallation.GetSourceRoot(scriptPath)
            : null;

        Command command;
        try
        {
            command = buildCommand(new CommandInput(scriptPath, sourceRoot, request.UseArgs, request.Args));
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.script-launch-service.prepare.6fb9d1be", handledRoute: true);
            return Failure(PreparationStatus.CommandBuildFailed, ex, scriptPath);
        }

        var workingDirectory = sourceRoot ?? Path.GetDirectoryName(scriptPath) ?? request.FallbackWorkingDirectory;
        var workerPath = Path.Combine(workingDirectory, @"data\apps\ok-ap\python\pythonw.exe");
        var launchOkAp = (request.MonitorKind == MonitorKinds.Direct || request.UsesOkWindowMonitor)
            && request.WaitMode != WaitModes.FireAndContinue
            && string.Equals(Path.GetFileName(scriptPath), "ok-ap.cmd", StringComparison.OrdinalIgnoreCase)
            && (!request.UseArgs || !CommandLine.LooksLikeFullCommand(request.Args))
            && (string.Equals(request.ScriptProjectId, "okap", StringComparison.OrdinalIgnoreCase)
                || ProbeFile(workerPath, readAttributes, out _));
        if (launchOkAp)
        {
            var workerFound = ProbeFile(workerPath, readAttributes, out var workerError);
            var entryPath = Path.Combine(workingDirectory, @"data\apps\ok-ap\working\main.py");
            var entryFound = ProbeFile(entryPath, readAttributes, out var entryError);
            if (!workerFound || !entryFound)
            {
                return Failure(PreparationStatus.OkApEnvironmentUnconfirmed,
                    !workerFound ? workerError : entryError,
                    !workerFound ? workerPath : entryPath);
            }
        }

        var plan = new LaunchPlan(
            scriptPath,
            sourceRoot,
            command.FileName,
            command.Arguments,
            workingDirectory,
            workerPath,
            launchOkAp,
            launchOkAp && !request.UsesOkWindowMonitor);
        return new Preparation(PreparationStatus.Ready, plan);
    }

    private static bool ProbeFile(string path, Func<string, FileAttributes> readAttributes, out Exception? error)
    {
        try
        {
            error = null;
            return (readAttributes(path) & FileAttributes.Directory) == 0;
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.script-launch-service.probe-file.2d213d05", handledRoute: true);
            error = ex;
            return false;
        }
    }

    private static Preparation Failure(PreparationStatus status, Exception? error = null, string? failedPath = null) =>
        new(status, null, error, failedPath);
}
