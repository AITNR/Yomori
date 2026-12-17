// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Yomori.Services;

/// <summary>一次只读检测拿到的三个系统信号（可注入，供冒烟喂假数据）。</summary>
/// <remarks>
/// 三个信号分别来自注册表、文件系统、SCM。只要有一个读不出来（<see cref="ReadErrors"/> 非空），
/// 就不能判定精简 —— 权限不足是常见情况，误判精简会放过真正需要解锁的机器。
/// </remarks>
public sealed class RdpSystemSignals
{
    public bool TermServiceKeyExists { get; init; }
    public bool TermsrvDllExists { get; init; }
    public bool ServiceEntryExists { get; init; }
    public IReadOnlyList<string> ReadErrors { get; init; } = Array.Empty<string>();
}

/// <summary>精简检测结论。</summary>
public sealed class RdpSystemIntegrityResult
{
    /// <summary>系统 RDP 组件是否被精简（三个关键信号里任一明确缺失）。</summary>
    public bool IsStripped { get; init; }

    /// <summary>是否有信号读不出来（读不出来时不判精简，继续四项检测）。</summary>
    public bool HasUnreadableSignal { get; init; }

    /// <summary>缺失项 / 读取失败原因，逐条可读。</summary>
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 「系统 RDP 是否被精简」的只读前置检测。
///
/// <para>为什么需要：现有四项检测（<see cref="RdpReadOnlyDetector"/>）能报 Unknown/Fail，
/// 但分不清「没解锁」和「系统组件被精简、根本解不了」。后者继续自动解锁是白费几次重试、
/// 下载几十 MB 还改注册表，所以要在初始化向导第三步入口先判一次。</para>
///
/// <para>纯 .NET，不引用任何 Microsoft.UI.Xaml 类型。<see cref="Evaluate"/> 接受注入信号，
/// 冒烟可直接喂假数据断言判据；真实系统查询封在 <see cref="Check"/> 里。</para>
/// </summary>
public static class RdpSystemIntegrity
{
    public const string ServiceKeyPath = @"SYSTEM\CurrentControlSet\Services\TermService";
    public const string ServiceName = "TermService";
    public const string TermsrvRelativePath = @"System32\termsrv.dll";

    /// <summary>跑一次真实只读检测（不修改系统、不抛异常）。</summary>
    public static RdpSystemIntegrityResult Check() => Check(Guid.NewGuid().ToString("N")[..12]);

    internal static RdpSystemIntegrityResult Check(string correlation)
    {
        var result = Evaluate(ReadSignals(correlation));
        if (result.IsStripped) FailureLog.Write("rdp-integrity.components-missing", correlation: correlation,
            level: FailureLog.Level.Warning, observations: result.Reasons.Count);
        return result;
    }

    /// <summary>
    /// 纯判据：三个信号任一明确缺失 → 精简；有读取错误 → 不判精简但带上原因；全在 → 未精简。
    /// </summary>
    public static RdpSystemIntegrityResult Evaluate(RdpSystemSignals signals)
    {
        var reasons = new List<string>();
        var anyUnreadable = signals.ReadErrors.Count > 0;
        if (!anyUnreadable && !signals.TermServiceKeyExists)
        {
            reasons.Add($"注册表键不存在：HKLM\\{ServiceKeyPath}");
        }

        if (!anyUnreadable && !signals.TermsrvDllExists)
        {
            reasons.Add("系统文件不存在：" + TermsrvRelativePath);
        }

        if (!anyUnreadable && !signals.ServiceEntryExists)
        {
            reasons.Add("SCM 里没有 " + ServiceName + " 服务项");
        }

        foreach (var error in signals.ReadErrors)
        {
            if (!string.IsNullOrWhiteSpace(error))
            {
                reasons.Add(error);
            }
        }

        var anyMissing = !signals.TermServiceKeyExists
            || !signals.TermsrvDllExists
            || !signals.ServiceEntryExists;

        // 读不出来时哪怕其余信号是「缺失」，也不判精简 —— 可能是权限不足导致 false
        var stripped = anyMissing && !anyUnreadable;
        return new RdpSystemIntegrityResult
        {
            IsStripped = stripped,
            HasUnreadableSignal = anyUnreadable,
            Reasons = reasons,
        };
    }

    private static RdpSystemSignals ReadSignals(string correlation)
    {
        var errors = new List<string>();

        var keyExists = false;
        try
        {
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = registry.OpenSubKey(ServiceKeyPath);
            keyExists = key is not null;
            if (!keyExists) Missing("rdp-integrity.service-key-missing");
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-integrity.read-service-key", ex, correlation);
            errors.Add("读 TermService 注册表键失败：" + ex.GetType().Name);
        }

        var dllExists = false;
        try
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var dllPath = Path.Combine(root, TermsrvRelativePath);
            dllExists = (File.GetAttributes(dllPath) & FileAttributes.Directory) == 0;
            if (!dllExists) Missing("rdp-integrity.dll-is-directory");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.rdp-system-integrity.read-signals.cff7e7f5", handledRoute: true);
            Missing("rdp-integrity.dll-missing", error);
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-integrity.read-dll", ex, correlation);
            errors.Add("定位 termsrv.dll 失败：" + ex.GetType().Name);
        }

        var serviceExists = false;
        var manager = IntPtr.Zero;
        try
        {
            manager = Native.OpenSCManagerW(null, null, Native.ScManagerConnect);
            if (manager == IntPtr.Zero)
            {
                var code = Marshal.GetLastPInvokeError();
                FailureLog.Write("rdp-integrity.open-scm", correlation: correlation, code: code);
                errors.Add("打开 SCM 失败：Win32 " + code);
            }
            else
            {
                var service = Native.OpenServiceW(manager, ServiceName, Native.ServiceQueryStatus);
                if (service == IntPtr.Zero)
                {
                    var code = Marshal.GetLastPInvokeError();
                    if (code == Native.ErrorServiceDoesNotExist)
                    {
                        // 服务项确实不存在 —— 不是读取失败，判精简的三个信号之一
                        FailureLog.Write("rdp-integrity.service-missing", correlation: correlation, code: code, level: FailureLog.Level.Warning);
                    }
                    else
                    {
                        FailureLog.Write("rdp-integrity.open-service", correlation: correlation, code: code);
                        errors.Add("查询 TermService 服务项失败：Win32 " + code);
                    }
                }
                else
                {
                    serviceExists = true;
                    CloseHandle(service, "rdp-integrity.close-service");
                }
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-integrity.query-service", ex, correlation);
            errors.Add("查询 TermService 服务项异常：" + ex.GetType().Name);
        }
        finally
        {
            CloseHandle(manager, "rdp-integrity.close-scm");
        }

        return new RdpSystemSignals
        {
            TermServiceKeyExists = keyExists,
            TermsrvDllExists = dllExists,
            ServiceEntryExists = serviceExists,
            ReadErrors = errors,
        };

        void Missing(string operation, Exception? error = null) =>
            FailureLog.Write(operation, error, correlation, level: FailureLog.Level.Warning);

        void CloseHandle(IntPtr handle, string operation)
        {
            if (handle == IntPtr.Zero) return;
            try
            {
                if (!Native.CloseServiceHandle(handle))
                    FailureLog.Write(operation, correlation: correlation, code: Marshal.GetLastPInvokeError());
            }
            catch (Exception error) { FailureLog.Write(operation, error, correlation); }
        }
    }

    private static class Native
    {
        public const uint ScManagerConnect = 0x0001;
        public const uint ServiceQueryStatus = 0x0004;
        public const int ErrorServiceDoesNotExist = 1060;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenSCManagerW(
            string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenServiceW(
            IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseServiceHandle(IntPtr hSCObject);
    }
}
