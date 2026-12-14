// -*- coding: utf-8 -*-
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Yomori.Services;

/// <summary>Windows 开机自启动（HKCU Run）。</summary>
public static class WindowsStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Yomori / 二游脚本助手";

    public static void Apply(bool enabled, string? correlation = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key is null)
            {
                FailureLog.Write("config.startup-registry-unavailable", correlation: correlation, level: FailureLog.Level.Warning);
                return;
            }

            if (enabled)
            {
                key.SetValue(ValueName, CurrentStartupCommand(), RegistryValueKind.String);
            }
            else
            {
                if (key.GetValue(ValueName) is not null)
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("config.startup-registry-write", error, correlation, level: FailureLog.Level.Warning);
        }
    }

    private static string CurrentStartupCommand()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            exe = Path.Combine(AppPaths.BaseDir, "Yomori.exe");
        }

        return $"\"{exe}\"";
    }
}

/// <summary>延迟关机 / 取消关机。</summary>
public static class ShutdownService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static Task<(bool Ok, int ExitCode, string Detail)> ScheduleAsync(int delaySeconds) =>
        RunAsync("schedule", "/s /t " + Math.Max(1, delaySeconds).ToString(CultureInfo.InvariantCulture));

    public static Task<(bool Ok, int ExitCode, string Detail)> CancelAsync() => RunAsync("cancel", "/a");

    private static async Task<(bool Ok, int ExitCode, string Detail)> RunAsync(string operation, string arguments)
    {
        var id = Guid.NewGuid().ToString("N");
        await Gate.WaitAsync().ConfigureAwait(false);
        var clock = Stopwatch.StartNew();
        try
        {
            FailureLog.Write($"shutdown.{operation}-requested", correlation: id, level: FailureLog.Level.Info);
            var result = await Task.Run(() => ProcessHelper.RunCommand(Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                arguments, timeoutMs: 8000, correlation: id)).ConfigureAwait(false);
            FailureLog.Write($"shutdown.{operation}-{(result.Ok ? "accepted" : "failed")}", correlation: id,
                code: result.ExitCode, level: result.Ok ? FailureLog.Level.Info : FailureLog.Level.Error,
                elapsedMs: clock.ElapsedMilliseconds);
            return result;
        }
        catch (Exception error)
        {
            FailureLog.Write($"shutdown.{operation}-failed", error, id, elapsedMs: clock.ElapsedMilliseconds);
            return (false, -1, error.Message);
        }
        finally { Gate.Release(); }
    }
}
