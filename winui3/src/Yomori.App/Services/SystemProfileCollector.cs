// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 采集系统与硬件档案（计划书 §3.1 / §3.2）。
/// 全程不用 WMI：注册表 + P/Invoke，毫秒级；任一字段失败置空并继续。
/// 整机厂商与型号按用户要求不采集。
/// </summary>
public static class SystemProfileCollector
{
    private const string CpuKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
    private const string DisplayKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string DisplayClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    [DllImport("ntdll.dll")]
    private static extern int RtlGetVersion(ref OsVersionInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct OsVersionInfo
    {
        public int Size;
        public int Major;
        public int Minor;
        public int Build;
        public int PlatformId;
        public string ServicePack;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr rect, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll")]
    private static extern int GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>采集整份档案；任何单项失败只影响该字段。</summary>
    public static TelemetryProfilePayload Collect()
    {
        return new TelemetryProfilePayload
        {
            Os = CollectOs(),
            Hardware = CollectHardware(),
        };
    }

    public static TelemetryOsProfile CollectOs()
    {
        var profile = new TelemetryOsProfile
        {
            Name = "Windows",
            Arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            Lang = System.Globalization.CultureInfo.InstalledUICulture.Name,
        };

        try
        {
            var info = new OsVersionInfo { Size = Marshal.SizeOf<OsVersionInfo>() };
            var status = RtlGetVersion(ref info);
            if (status == 0)
            {
                profile.Build = info.Build;
                profile.Name = info.Build >= 22000 ? "Windows 11" : "Windows 10";
            }
            else
            {
                FailureLog.Write("telemetry.profile.os-status", code: status, level: FailureLog.Level.Warning, localOnly: true);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.profile.os-version", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(DisplayKey);
            if (key is not null)
            {
                profile.DisplayVersion = key.GetValue("DisplayVersion") as string;
                profile.Edition = key.GetValue("EditionID") as string;
                if (int.TryParse(key.GetValue("UBR")?.ToString(), out var ubr))
                {
                    profile.Ubr = ubr;
                }

                if (profile.Build == 0 && int.TryParse(key.GetValue("CurrentBuild")?.ToString(), out var build))
                {
                    profile.Build = build;
                }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.profile.os-registry", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        return profile;
    }

    public static TelemetryHardwareProfile CollectHardware()
    {
        var hardware = new TelemetryHardwareProfile
        {
            CpuLogical = Environment.ProcessorCount,
            Gpus = CollectGpus(),
        };

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(CpuKey);
            if (key?.GetValue("ProcessorNameString") is string raw)
            {
                hardware.Cpu = Regex.Replace(raw.Trim(), @"\s+", " ");
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.profile.cpu", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        try
        {
            var info = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref info))
            {
                var mb = (int)(info.TotalPhys / (1024 * 1024));
                hardware.RamMb = mb - (mb % 4);
            }
            else
            {
                FailureLog.Write("telemetry.profile.memory-status", code: Marshal.GetLastPInvokeError(),
                    level: FailureLog.Level.Warning, localOnly: true);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.profile.memory", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        try
        {
            hardware.Screen = CollectScreen();
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.profile.screen", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            if (drive.IsReady)
            {
                hardware.SystemDrive = new TelemetryDriveProfile
                {
                    TotalGb = (int)(drive.TotalSize / (1024L * 1024 * 1024)),
                    FreeGb = (int)(drive.AvailableFreeSpace / (1024L * 1024 * 1024)),
                };
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.profile.system-drive", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        return hardware;
    }

    private static List<string> CollectGpus()
    {
        var gpus = new List<string>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (root is null)
            {
                return gpus;
            }

            foreach (var name in root.GetSubKeyNames())
            {
                if (!int.TryParse(name, out _))
                {
                    continue;
                }

                try
                {
                    using var sub = root.OpenSubKey(name);
                    if (sub?.GetValue("DriverDesc") is string desc &&
                        !string.IsNullOrWhiteSpace(desc) &&
                        !IsVirtualAdapter(desc) &&
                        !gpus.Contains(desc))
                    {
                        gpus.Add(desc);
                    }
                }
                catch (Exception error)
                {
                    FailureLog.Write("telemetry.profile.gpu-adapter", error, level: FailureLog.Level.Warning, localOnly: true);
                }

                if (gpus.Count >= 2)
                {
                    break;
                }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.profile.gpu-registry", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        return gpus;
    }

    /// <summary>过滤虚拟显示适配器（远程桌面、GameViewer、Virtual Display 等），只保留物理显卡。</summary>
    private static bool IsVirtualAdapter(string description)
    {
        string[] markers =
        {
            "Basic Render", "Remote Display", "Virtual Display", "Virtual Desktop",
            "GameViewer", "Parsec", "Sunshine", "Moonlight", "IDD", "Indirect Display",
            "Meta Virtual", "VDD", "RDPDD", "Citrix", "VMware SVGA", "Hyper-V Video",
        };
        foreach (var marker in markers)
        {
            if (description.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static TelemetryScreenProfile CollectScreen()
    {
        var count = 0;
        var enumerated = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
        {
            count++;
            return true;
        }, IntPtr.Zero);
        if (!enumerated)
            FailureLog.Write("telemetry.profile.monitors", level: FailureLog.Level.Warning, localOnly: true);

        var width = GetSystemMetrics(0);
        var height = GetSystemMetrics(1);
        var scale = 100;
        try
        {
            var dpi = GetDpiForWindow(IntPtr.Zero);
            if (dpi > 0)
            {
                scale = (int)Math.Round(dpi / 96.0 * 100);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("telemetry.profile.screen-dpi", error, level: FailureLog.Level.Warning, localOnly: true);
        }

        return new TelemetryScreenProfile
        {
            Width = width,
            Height = height,
            Scale = scale,
            Monitors = count,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
