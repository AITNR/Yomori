using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record RdpWrapperPackage(string Dll, string Ini, string DllSha256, string SourceSha);

internal static class RdpBundledWrapper
{
    private const string DllName = "rdpwrap.dll";
    private const string IniName = "rdpwrap.ini";
    private const string ServiceDllName = "ServiceDll";
    private const string Parameters = @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";
    private const string RegistryPath = @"HKLM\" + Parameters;
    private static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Yomori RDP Wrapper");
    private static string NativeDll => Path.Combine(Environment.SystemDirectory, "termsrv.dll");

    // 只有整包的单文件 server/Yomori.Host.exe 使用上一级组件。路径选择不依赖文件是否存在。
    internal static string ResolvePackageDirectory(string baseDirectory, string? processPath, Assembly? entryAssembly)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        if (entryAssembly?.GetName().Name == "Yomori.Host" &&
            entryAssembly.GetCustomAttributes<AssemblyMetadataAttribute>().Any(attribute =>
                attribute.Key == "YomoriRdpWrapperSingleFile" && attribute.Value == "true") &&
            Path.GetFileName(directory).Equals("server", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(processPath, Path.Combine(directory, "Yomori.Host.exe"), StringComparison.OrdinalIgnoreCase))
            directory = Path.GetDirectoryName(directory)!;
        return Path.Combine(directory, "rdp-wrapper");
    }

    internal static RdpWrapperPackage ReadPackage()
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new InvalidOperationException("随包 RDP Wrapper 仅支持 Windows x64。");
        }

        var directory = ResolvePackageDirectory(AppContext.BaseDirectory, Environment.ProcessPath, Assembly.GetEntryAssembly());
        using var stream = typeof(RdpBundledWrapper).Assembly.GetManifestResourceStream("Yomori.RdpWrapper.manifest.json")
            ?? throw new InvalidOperationException("此 Yomori 构建没有随包 RDP Wrapper 清单。");
        using var document = JsonDocument.Parse(stream);
        var manifest = document.RootElement;
        var hashes = manifest.GetProperty("sha256");
        var dll = Path.Combine(directory, DllName);
        var ini = Path.Combine(directory, IniName);
        var dllSha = hashes.GetProperty(DllName).GetString() ?? "";
        CheckHash(dll, dllSha);
        var iniBytes = File.ReadAllBytes(ini);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(iniBytes)), hashes.GetProperty(IniName).GetString(),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"随包 INI 校验不符：{ini}");
        }

        return new RdpWrapperPackage(dll, Encoding.UTF8.GetString(iniBytes).TrimStart('\uFEFF'), dllSha,
            manifest.GetProperty("upstream_sha").GetString() ?? "");
    }

    internal static bool IsManagedPath(string serviceDllPath) =>
        serviceDllPath.Length > 0 && serviceDllPath.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static RdpTransactionManifest FindInstallation(string serviceDllPath)
    {
        var id = Path.GetFileName(Path.GetDirectoryName(serviceDllPath));
        if (id is null || !RdpTransactionStore.IsValidId(id) || !SamePath(serviceDllPath, InstalledDll(id)))
        {
            throw new InvalidOperationException("Yomori RDP Wrapper 的服务路径与部署记录不符。");
        }

        var installation = RdpTransactionStore.Load(id);
        if (installation is null || installation.Kind != RdpTransactionKind.Unlock || installation.BundledServiceDllBefore is null)
        {
            throw new InvalidOperationException($"找不到 RDP Wrapper 的基线事务 {id}。");
        }

        return installation;
    }

    internal static RdpRegistryValueState ReadNativeServiceDll()
    {
        var value = ReadServiceDll();
        if (!IsNative(value))
        {
            throw new InvalidOperationException($"远程桌面服务 DLL 与 Windows 默认位置不符：{value.ToDisplay()}");
        }

        return value;
    }

    internal static string Stage(RdpTransactionManifest transaction, RdpWrapperPackage package, string iniText)
    {
        PrepareDirectory(Root, allowExisting: true);
        var directory = DirectoryFor(transaction.Id);
        PrepareDirectory(directory, allowExisting: false);
        var dll = InstalledDll(transaction.Id);
        File.Copy(package.Dll, dll);
        CheckHash(dll, package.DllSha256);
        File.WriteAllText(Path.Combine(directory, IniName), iniText);
        return dll;
    }

    internal static string VerifyInstalledDll(RdpTransactionManifest installation)
    {
        var dll = InstalledDll(installation.Id);
        VerifyDirectory(DirectoryFor(installation.Id));
        CheckHash(dll, installation.BundledDllSha256);
        return dll;
    }

    internal static void VerifyLoadedDll(string dll)
    {
        var (pid, error) = RdpServiceControl.QueryProcess(RdpServiceControl.TermServiceName);
        if (pid == 0)
        {
            throw new InvalidOperationException(error);
        }

        using var process = Process.GetProcessById(checked((int)pid));
        var loaded = process.Modules.Cast<ProcessModule>().Any(module => SamePath(module.FileName, dll));
        var (current, _) = RdpServiceControl.QueryProcess(RdpServiceControl.TermServiceName);
        if (!loaded || current != pid)
        {
            throw new InvalidOperationException($"未从当前远程桌面服务进程确认已加载 {dll}。");
        }
    }

    internal static void WriteIni(RdpTransactionManifest transaction, string content)
    {
        var id = transaction.BundledInstallationId;
        VerifyDirectory(DirectoryFor(id));
        if (!ServicePointsTo(id))
        {
            throw new InvalidOperationException("启用的远程桌面组件已变化。");
        }

        var ini = Path.Combine(DirectoryFor(id), IniName);
        var staged = Path.Combine(DirectoryFor(id), $"{transaction.Id}.ini.tmp");
        using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
        {
            writer.Write(content);
        }

        try
        {
            CheckHash(staged, transaction.BundledIniAfterSha256);
            File.Move(staged, ini, overwrite: true);
            CheckHash(ini, transaction.BundledIniAfterSha256);
        }
        finally
        {
            File.Delete(staged);
        }
    }

    internal static string HashIni(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static (bool Ok, string Message) RestoreIni(RdpTransactionManifest transaction)
    {
        try
        {
            var id = transaction.BundledInstallationId;
            var directory = DirectoryFor(id);
            VerifyDirectory(directory);
            if (!ServicePointsTo(id))
            {
                throw new InvalidOperationException("远程桌面组件已变化，无法恢复其 INI。");
            }

            var ini = Path.Combine(directory, IniName);
            var backup = Path.Combine(RdpTransactionStore.DirectoryFor(transaction.Id), Path.GetFileName(transaction.IniBackup));
            var original = transaction.IniBackup.Length > 0 ? RdpTransactionStore.Sha256File(backup) : "";
            if (transaction.IniBackup.Length > 0 && original.Length == 0)
            {
                throw new IOException("找不到原 INI 的有效备份。");
            }

            var (restart, error, invoked) = RdpServiceControl.RestartWithWork(RdpServiceControl.TermServiceName, () =>
            {
                if (!ServicePointsTo(id))
                {
                    throw new InvalidOperationException("恢复前远程桌面组件发生变化。");
                }

                var current = RdpTransactionStore.Sha256File(ini);
                if (string.Equals(current, original, StringComparison.OrdinalIgnoreCase) && (original.Length > 0 || !File.Exists(ini)))
                {
                    return;
                }

                CheckHash(ini, transaction.BundledIniAfterSha256);
                if (original.Length == 0)
                {
                    File.Delete(ini);
                    return;
                }

                if (!SamePath(transaction.IniSourcePath, ini))
                {
                    throw new IOException("INI 的备份位置与当前部署不符。");
                }

                var temporary = Path.Combine(directory, $"{transaction.Id}.ini.restore");
                try
                {
                    File.Copy(backup, temporary, overwrite: true);
                    CheckHash(temporary, original);
                    File.Move(temporary, ini, overwrite: true);
                    CheckHash(ini, original);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }, startAfter: transaction.BundledServiceWasRunning);

            if (!invoked || error is not null || !restart.CoreOk || !restart.DependentsOk)
            {
                return (false, $"INI 恢复失败：{restart.Message} {error?.Message}");
            }

            File.Delete(Path.Combine(directory, $"{transaction.Id}.ini.tmp"));
            return RestoreDependents(transaction, "已恢复原 INI 和服务状态。");
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-service.restore-original-ini", ex, level: FailureLog.Level.Warning, localOnly: true);
            return (false, ex.Message);
        }
    }

    internal static void Activate(RdpTransactionManifest transaction)
    {
        if (transaction.BundledServiceDllBefore is not { } before || !RdpRegistryService.Matches(ReadServiceDll(), before))
        {
            throw new InvalidOperationException("预检后远程桌面服务配置发生变化。");
        }

        var path = InstalledDll(transaction.Id);
        CheckHash(path, transaction.BundledDllSha256);
        WriteServiceDll(new RdpRegistryValueState
        {
            KeyPath = RegistryPath, Name = ServiceDllName, Kind = before.Kind, StringValue = path,
        });
    }

    internal static (bool Ok, string Message) Restore(RdpTransactionManifest transaction)
    {
        try
        {
            var id = transaction.BundledInstallationId.Length > 0 ? transaction.BundledInstallationId : transaction.Id;
            var original = transaction.BundledServiceDllBefore;
            if (original is null || !IsNative(original))
            {
                throw new InvalidOperationException("找不到可验证的 Windows 服务 DLL 基线。");
            }

            var actual = ReadServiceDll();
            if (!RdpRegistryService.Matches(actual, original) && !ServicePointsTo(id))
            {
                throw new InvalidOperationException($"远程桌面服务另有配置：{actual.ToDisplay()}");
            }

            if (transaction.ServiceTouched)
            {
                var (restart, error, invoked) = RdpServiceControl.RestartWithWork(RdpServiceControl.TermServiceName, () =>
                {
                    var current = ReadServiceDll();
                    if (!RdpRegistryService.Matches(current, original) && !ServicePointsTo(id))
                    {
                        throw new InvalidOperationException("恢复前远程桌面服务配置发生变化。");
                    }

                    WriteServiceDll(original);
                    foreach (var delta in transaction.Registry.AsEnumerable().Reverse())
                    {
                        var value = RdpRegistryService.Read(delta.Before.KeyPath, delta.Before.Name);
                        if (RdpRegistryService.Matches(value, delta.Before) || !RdpRegistryService.Matches(value, delta.After))
                        {
                            continue;
                        }

                        var (ok, detail) = RdpRegistryService.Write(delta.Before);
                        if (!ok || !RdpRegistryService.Matches(RdpRegistryService.Read(delta.Before.KeyPath, delta.Before.Name), delta.Before))
                        {
                            throw new IOException($"恢复 {delta.Label} 失败：{detail}");
                        }
                    }
                }, startAfter: transaction.BundledServiceWasRunning);

                if (!invoked || error is not null || !restart.CoreOk || !restart.DependentsOk)
                {
                    return (false, $"恢复远程桌面服务失败：{restart.Message} {error?.Message}");
                }

                var dependents = RestoreDependents(transaction, "");
                if (!dependents.Ok) return dependents;
            }

            try
            {
                CleanDirectory(id, transaction.BundledDllSha256);
                return (true, "已恢复原远程桌面服务配置。");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                FailureLog.Write("rdp-service.cleanup-after-restore", ex, level: FailureLog.Level.Warning, localOnly: true);
                return (true, $"已恢复原远程桌面服务配置，部署目录有残留：{ex.Message}");
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-service.restore-original-config", ex, level: FailureLog.Level.Warning, localOnly: true);
            return (false, ex.Message);
        }
    }

    private static RdpRegistryValueState ReadServiceDll() => RdpRegistryService.Read(RegistryPath, ServiceDllName);

    private static bool ServicePointsTo(string id)
    {
        var value = ReadServiceDll();
        return (value.Kind is RdpRegistryKind.String or RdpRegistryKind.ExpandString)
            && SamePath(value.StringValue, InstalledDll(id));
    }

    private static (bool Ok, string Message) RestoreDependents(RdpTransactionManifest transaction, string success)
    {
        foreach (var name in transaction.ServicesTouched)
        {
            var (ok, message) = RdpServiceControl.Start(name);
            if (!ok) return (false, message);
        }

        return (true, success);
    }

    private static bool IsNative(RdpRegistryValueState value) =>
        (value.Kind is RdpRegistryKind.String or RdpRegistryKind.ExpandString) && SamePath(value.StringValue, NativeDll);

    private static bool SamePath(string value, string expected) => string.Equals(
        RdpReadOnlyDetector.NormalizeServiceDllPath(value), expected, StringComparison.OrdinalIgnoreCase);

    private static void WriteServiceDll(RdpRegistryValueState value)
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hive.OpenSubKey(Parameters, writable: true) ?? throw new IOException("无法打开 TermService 参数。");
        var kind = value.Kind == RdpRegistryKind.ExpandString ? RegistryValueKind.ExpandString : RegistryValueKind.String;
        key.SetValue(ServiceDllName, value.StringValue, kind);
        if (!RdpRegistryService.Matches(ReadServiceDll(), value))
        {
            throw new IOException("远程桌面服务 DLL 的回读值不符。");
        }
    }

    private static string DirectoryFor(string id) => RdpTransactionStore.IsValidId(id)
        ? Path.Combine(Root, id)
        : throw new InvalidOperationException("无效的 RDP Wrapper 事务 ID。");

    private static string InstalledDll(string id) => Path.Combine(DirectoryFor(id), DllName);

    private static void CheckHash(string file, string expected)
    {
        if (expected.Length != 64 || !string.Equals(RdpTransactionStore.Sha256File(file), expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"组件缺失或校验不符：{file}。请检查 Windows 安全中心的保护历史记录。");
        }
    }

    private static void PrepareDirectory(string path, bool allowExisting)
    {
        var security = new DirectorySecurity();
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.SetOwner(administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl,
            inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl,
            inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null), FileSystemRights.ReadAndExecute,
            inherit, PropagationFlags.None, AccessControlType.Allow));

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-bundled-wrapper.prepare-directory.8eea3b02", handledRoute: true);
            security.CreateDirectory(path);
            return;
        }

        if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"RDP Wrapper 部署路径不是普通目录：{path}");
        }

        if (!allowExisting)
        {
            throw new IOException($"部署目录已经存在：{path}");
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static void CleanDirectory(string id, string expected)
    {
        var directory = DirectoryFor(id);
        if (!Directory.Exists(directory))
        {
            return;
        }

        VerifyDirectory(directory);

        var dll = InstalledDll(id);
        if (File.Exists(dll))
        {
            CheckHash(dll, expected);
            File.Delete(dll);
        }

        File.Delete(Path.Combine(directory, IniName));
        Directory.Delete(directory);
    }

    private static void VerifyDirectory(string directory)
    {
        if (File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint)
            || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)
            || !RdpTransactionStore.DirectoryIsRestricted(Root)
            || !RdpTransactionStore.DirectoryIsRestricted(directory))
        {
            throw new IOException($"部署目录权限或类型已变化：{directory}");
        }
    }
}
