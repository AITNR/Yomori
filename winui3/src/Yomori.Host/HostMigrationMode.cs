using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Yomori.Contracts;
using Yomori.Transport;

namespace Yomori.Host;

internal static class HostMigrationMode
{
    private const string Installer = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{D7A2C45E-9F3B-4A61-8C2D-1E5B7F0A93C6}_is1";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string App => Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.FullName;
    private static MigrationStore Store() => new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        App, Installations, CheckStartup, checkCredentials: true);

    internal static IDisposable Enter(Guid id, string[] args) => Store().Enter(id, args);
    internal static void RecordExit(Guid id, Guid epoch) => Store().RecordExit(id, epoch);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekNamedPipe(SafePipeHandle handle, IntPtr buffer, int length,
        IntPtr read, IntPtr available, IntPtr left);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    private static void CheckWriters(int client)
    {
        using var current = WindowsIdentity.GetCurrent();
        foreach (string image in new[] { "Yomori", "Yomori.Host", "YukinoChan" })
        foreach (var process in Process.GetProcessesByName(image))
        using (process)
        {
            if (process.Id == client || process.Id == Environment.ProcessId || process.HasExited) continue;
            if (!OpenProcessToken(process.SafeHandle, 8, out var token)) throw new UnauthorizedAccessException();
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                if (current.User == identity.User && !process.HasExited)
                    throw new MigrationConflict("本账户的其他程序仍在运行。请让旧主控和其他后台正常退出后重试。");
        }
    }

    // No Workspace, HostState, logging, agent listeners, MCP or timer is constructed on this path.
    internal static int Run()
    {
        try { return ServeAsync().GetAwaiter().GetResult(); }
        catch { return 5; } // Never echo paths, source values or exception text to the console.
    }

    private static async Task<int> ServeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        if (!Console.IsInputRedirected || !Guid.TryParseExact(await Console.In.ReadLineAsync(limit.Token), "N", out var nonce)
            || nonce == Guid.Empty) return 2;
        using var pipe = new NamedPipeClientStream(".", "Yomori.Migration." + nonce.ToString("N"), PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(limit.Token);
        int peer = LocalPipe.Verify(pipe, Path.Combine(App, "Yomori.exe"));
        var request = await LocalPipe.ReadAsync<MigrationRequest>(pipe, limit.Token);
        if (request.Build != LocalPipe.Build) return 2;
        MigrationResult response;
        try
        {
            using var image = File.OpenRead(Environment.ProcessPath!);
            using var client = Process.GetProcessById(peer);
            response = Store().Handle(request, () =>
            {
                if (client.HasExited || !PeekNamedPipe(pipe.SafePipeHandle, 0, 0, 0, 0, 0) ||
                    LocalPipe.Verify(pipe, Path.Combine(App, "Yomori.exe")) != peer)
                    throw new UnauthorizedAccessException();
                CheckWriters(peer);
            });
        }
        catch (Exception e)
        {
            response = new(LocalPipe.Build, "error", e switch
            {
                MigrationConflict conflict => conflict.Message,
                UnauthorizedAccessException => "无法核实目录归属或访问权限。请检查权限和目录链接后重试。",
                IOException when (e.HResult & 0xffff) is 32 or 33 => "数据仍被占用。请先让其他后台空闲退出，保留原文件后重试。",
                IOException when (e.HResult & 0xffff) is 39 or 112 => "磁盘可用空间不足。请腾出空间后重试。",
                IOException => "无法完整读取或保存数据。请检查磁盘、权限和文件占用后重试。",
                _ => "无法校验配置、日历或恢复记录。请保留原件并核对同一批备份。"
            });
        }
        using var send = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await LocalPipe.WriteAsync(pipe, response, send.Token);
        return 0;
    }

    private static IEnumerable<string> Installations()
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(Installer);
            if (key == null) continue;
            var path = key.GetValue("Inno Setup: App Path") as string;
            if (string.IsNullOrWhiteSpace(path)) path = key.GetValue("InstallLocation") as string;
            if (string.IsNullOrWhiteSpace(path)) throw new MigrationConflict("安装记录不完整，请先修复安装路径。");
            yield return path;
        }
    }

    // Existing startup registrations are never rewritten by migration. Unknown or competing
    // writers must be disabled by their owner before transfer of write authority.
    private static void CheckStartup(Guid target)
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(RunKey);
            if (key == null) continue;
            foreach (string name in key.GetValueNames())
            {
                var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (!name.StartsWith("Yomori", StringComparison.OrdinalIgnoreCase) &&
                    value?.Contains("Yomori.exe", StringComparison.OrdinalIgnoreCase) != true &&
                    value?.Contains("Yomori.Host.exe", StringComparison.OrdinalIgnoreCase) != true) continue;
                if (hive == RegistryHive.CurrentUser && key.GetValueKind(name) == RegistryValueKind.String &&
                    ((name == "Yomori / 二游脚本助手" && string.Equals(value, $"\"{Path.Combine(App, "Yomori.exe")}\"", StringComparison.OrdinalIgnoreCase)) ||
                     (name == $"Yomori.Workspace.{target:N}" && string.Equals(value, $"\"{Environment.ProcessPath}\" --workspace {target:N} --tray", StringComparison.OrdinalIgnoreCase)))) continue;
                throw new MigrationConflict("检测到其他版本的登录启动项。请先在原程序中关闭，再重试。未修改启动项。");
            }
        }
    }
}

internal class MigrationConflict(string message) : Exception(message);

// Only an existing named mutex signals a second launch. Migration clients still
// receive the ordinary, sanitized conflict through the setup pipe.
internal sealed class MigrationMutexBusy() : MigrationConflict("旧主控或另一个后台尚未退出。请等待其空闲并正常退出后重试。");
