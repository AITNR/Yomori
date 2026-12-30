// -*- coding: utf-8 -*-
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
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

    // The explicit settings edit is transactional with config persistence. Background
    // reconciliation still uses Apply's original best-effort contract.
    internal sealed class RegistrationEdit
    {
        private sealed record Registration(object? Value, RegistryValueKind Kind);
        private readonly Registration _previous = ReadRegistration();
        private Registration? _intended;
        private bool _writeReturned;

        internal void ApplyChecked(bool enabled)
        {
            _intended = new(enabled ? CurrentStartupCommand() : null, RegistryValueKind.String);
            WriteRegistration(_intended);
            _writeReturned = true;
            if (!Same(ReadRegistration(), _intended))
                throw new IOException("开机自启动注册表写入未获确认。");
        }

        internal void RestoreChecked()
        {
            if (_intended is null) return;
            var current = ReadRegistration();
            if (Same(current, _previous)) return;
            // A failed write may be ambiguous (or an outside writer may have set
            // the same value). Do not attempt compensation without a returned write.
            if (!_writeReturned)
                throw new IOException("开机自启动注册表写入结果未知，未覆盖当前值。");
            // Compare the observed value before restoring. Registry APIs provide
            // no atomic compare-and-swap against independent external writers.
            if (!Same(current, _intended))
                throw new IOException("开机自启动注册表已被其他操作修改，未覆盖。");
            WriteRegistration(_previous);
            if (!Same(ReadRegistration(), _previous))
                throw new IOException("开机自启动注册表恢复未获确认。");
        }

        private static Registration ReadRegistration()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            if (key is null || !key.GetValueNames().Contains(ValueName, StringComparer.OrdinalIgnoreCase))
                return new(null, RegistryValueKind.Unknown);
            var kind = key.GetValueKind(ValueName);
            if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString or RegistryValueKind.Binary or
                RegistryValueKind.MultiString or RegistryValueKind.DWord or RegistryValueKind.QWord))
                throw new IOException("现有开机自启动注册值类型无法可靠恢复。");
            var value = key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                ?? throw new IOException("现有开机自启动注册值无法可靠读取。");
            return new(value, kind);
        }

        private static void WriteRegistration(Registration registration)
        {
            using var key = registration.Value is null
                ? Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                : Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                    ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (registration.Value is null)
            {
                key?.DeleteValue(ValueName, throwOnMissingValue: false);
                return;
            }
            if (key is null) throw new IOException("无法打开开机自启动注册表。");
            key.SetValue(ValueName, registration.Value, registration.Kind);
        }

        private static bool Same(Registration left, Registration right)
        {
            if (left.Value is null || right.Value is null) return left.Value is null && right.Value is null;
            if (left.Kind != right.Kind) return false;
            return left.Value switch
            {
                byte[] bytes => right.Value is byte[] other && bytes.SequenceEqual(other),
                string[] strings => right.Value is string[] other && strings.SequenceEqual(other, StringComparer.Ordinal),
                _ => Equals(left.Value, right.Value),
            };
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
