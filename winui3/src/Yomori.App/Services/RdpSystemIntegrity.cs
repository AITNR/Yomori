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
    public static RdpSystemIntegrityResult Check() => Evaluate(ReadSignals());

    /// <summary>
    /// 纯判据：三个信号任一明确缺失 → 精简；有读取错误 → 不判精简但带上原因；全在 → 未精简。
    /// </summary>
    public static RdpSystemIntegrityResult Evaluate(RdpSystemSignals signals)
    {
        var reasons = new List<string>();
        if (!signals.TermServiceKeyExists)
        {
            reasons.Add($"注册表键不存在：HKLM\\{ServiceKeyPath}");
        }

        if (!signals.TermsrvDllExists)
        {
            reasons.Add("系统文件不存在：" + TermsrvRelativePath);
        }

        if (!signals.ServiceEntryExists)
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
        var anyUnreadable = signals.ReadErrors.Count > 0;

        // 读不出来时哪怕其余信号是「缺失」，也不判精简 —— 可能是权限不足导致 false
        var stripped = anyMissing && !anyUnreadable;
        return new RdpSystemIntegrityResult
        {
            IsStripped = stripped,
            HasUnreadableSignal = anyUnreadable,
            Reasons = reasons,
        };
    }

    private static RdpSystemSignals ReadSignals()
    {
        var errors = new List<string>();

        var keyExists = false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ServiceKeyPath);
            keyExists = key is not null;
        }
        catch (Exception ex)
        {
            errors.Add("读 TermService 注册表键失败：" + ex.GetType().Name);
        }

        var dllExists = false;
        try
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var dllPath = Path.Combine(root, TermsrvRelativePath);
            dllExists = File.Exists(dllPath);
        }
        catch (Exception ex)
        {
            errors.Add("定位 termsrv.dll 失败：" + ex.GetType().Name);
        }

        var serviceExists = false;
        var manager = IntPtr.Zero;
        try
        {
            manager = Native.OpenSCManagerW(null, null, Native.ScManagerConnect);
            if (manager == IntPtr.Zero)
            {
                errors.Add("打开 SCM 失败：Win32 " + Marshal.GetLastWin32Error());
            }
            else
            {
                var service = Native.OpenServiceW(manager, ServiceName, Native.ServiceQueryStatus);
                if (service == IntPtr.Zero)
                {
                    var code = Marshal.GetLastWin32Error();
                    if (code == Native.ErrorServiceDoesNotExist)
                    {
                        // 服务项确实不存在 —— 不是读取失败，判精简的三个信号之一
                        serviceExists = false;
                    }
                    else
                    {
                        errors.Add("查询 TermService 服务项失败：Win32 " + code);
                    }
                }
                else
                {
                    serviceExists = true;
                    Native.CloseServiceHandle(service);
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add("查询 TermService 服务项异常：" + ex.GetType().Name);
        }
        finally
        {
            if (manager != IntPtr.Zero)
            {
                Native.CloseServiceHandle(manager);
            }
        }

        return new RdpSystemSignals
        {
            TermServiceKeyExists = keyExists,
            TermsrvDllExists = dllExists,
            ServiceEntryExists = serviceExists,
            ReadErrors = errors,
        };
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

        [DllImport("advapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseServiceHandle(IntPtr hSCObject);
    }
}
