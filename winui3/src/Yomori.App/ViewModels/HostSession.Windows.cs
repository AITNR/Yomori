using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Yomori.Client;
using Yomori.Contracts;
using Yomori.Transport;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostSession
{
    private sealed class WindowsEndpoint : IEndpoint
    {
        private readonly Guid _id;
        private readonly string _server = Path.Combine(AppContext.BaseDirectory, "server");
        private readonly string _pipe, _lockPath, _image;
        internal HostClient Client { get; }
        public PendingStore Journal { get; }

        internal WindowsEndpoint(Guid id)
        {
            _id = id;
            _image = Path.Combine(_server, "Yomori.Host.exe");
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(root)) throw new InvalidOperationException("无法定位本机用户目录。");
            Journal = new(root, id);
            _lockPath = Path.Combine(root, "Yomori", "HostWorkspaces", id.ToString("N"), ".host.lock");
            _pipe = @"\\.\pipe\" + LocalPipe.Name(id, _server);
            Client = new(id, _server);
        }

        public Task<Reply> SendAsync(Command command, Guid epoch, CancellationToken ct) => Client.SendAsync(command, epoch, ct);
        public Task<(Snapshot View, Guid Observation)> ReadAsync(CancellationToken ct) => Client.ReadObservedSnapshotAsync(ct);

        private bool PipeExists()
        {
            if (WaitNamedPipe(_pipe, 1)) return true;
            return Marshal.GetLastWin32Error() switch
            {
                2 => false, // Only ERROR_FILE_NOT_FOUND allows a second startup check.
                121 or 231 => true, // Busy listeners are still an existing Host.
                5 => throw new UnauthorizedAccessException(),
                _ => throw new IOException("无法判断后台是否已启动。")
            };
        }

        private bool LockAvailable(bool mustExist)
        {
            if (!CheckPath(_lockPath, false)) return !mustExist;
            try
            {
                using var held = new FileStream(_lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return true;
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.session.lock-busy.d06d7b7c", handledRoute: true);
                return false;
            }
        }

        public async Task<Attachment> AttachAsync(bool allowLaunch, string[] grants, McpGrant? mcp, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (PipeExists() || !allowLaunch) return await AttachExistingAsync(grants, ct);
            using var startup = await AcquireAsync(ct);
            if (PipeExists() || !LockAvailable(false)) return await AttachExistingAsync(grants, ct);
            if (!WorkspaceLaunchStore.Matches(_id))
                throw new InvalidOperationException("数据来源已变更或迁移仍未完成，请重新核对后再启动。");
            if (!CheckPath(_image, false)) throw new FileNotFoundException("缺少配套后台组件。");
            using var pin = new FileStream(_image, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (FileVersionInfo.GetVersionInfo(_image).ProductVersion != LocalPipe.Build)
                throw new InvalidDataException("前后端版本不匹配，请使用同一份安装包修复整套程序。");
            var info = LaunchInfo(_server, _id, grants, mcp);
            ct.ThrowIfCancellationRequested();
            using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动配套后台。");
            var delay = 75;
            long deadline = Environment.TickCount64 + 12000;
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (PipeExists())
                {
                    var (view, observation) = await ReadAsync(ct);
                    var launched = view.Profile?.Policy?.HostPid == process.Id && !process.HasExited;
                    using var witness = Track(view);
                    return new(view, observation, launched, launched ? "已接入后台。" : ExistingStatus(grants));
                }
                if (process.HasExited)
                {
                    if (process.ExitCode == 4) return await AttachExistingAsync(grants, ct);
                    throw new InvalidOperationException("后台启动失败，请核对配套组件、配置及授权。");
                }
                await Task.Delay(delay, ct);
                delay = Math.Min(delay * 2, 500);
            }
            throw new TimeoutException("等待配套后台就绪超时，请重新接入。");
        }

        private async Task<FileStream> AcquireAsync(CancellationToken ct)
        {
            long deadline = Environment.TickCount64 + 12000;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try { return Journal.AcquireLaunchLock(); }
                catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.session.launch-contention.ba6a3a07", handledRoute: true);
                    if (Environment.TickCount64 >= deadline) throw new TimeoutException("另一窗口正在启动后台，请稍后重试。");
                    await Task.Delay(125, ct);
                }
            }
        }

        private static string ExistingStatus(string[] grants) => grants.Length == 0 ? "已接入后台。" :
            "已接入原有后台，本次启动授权未应用。请先核对当前权限。";

        private async Task<Attachment> AttachExistingAsync(string[] grants, CancellationToken ct)
        {
            try
            {
                var (view, observation) = await ReadAsync(ct);
                using var witness = Track(view);
                return new(view, observation, false, ExistingStatus(grants));
            }
            catch (TimeoutException error) when (!LockAvailable(false))
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.session.attach-existing.8aa11a0c", handledRoute: true);
                throw new InvalidOperationException("后台繁忙，或数据正由其他目录、会话占用。请从原套件核对并在空闲后退出。", error);
            }
        }

        public IExitWitness Track(Snapshot view)
        {
            var policy = view.Profile?.Policy ?? throw new InvalidDataException("缺少后台进程身份。");
            var process = Process.GetProcessById(policy.HostPid);
            try
            {
                _ = process.SafeHandle; // Retain the original process object even after PID reuse.
                if (process.HasExited || !string.Equals(process.MainModule?.FileName, _image, StringComparison.OrdinalIgnoreCase) ||
                    process.StartTime.ToUniversalTime() > policy.Started.UtcDateTime)
                    throw new InvalidDataException("后台进程身份已改变，请重新接入。");
                return new Witness(this, process);
            }
            catch
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.session.track-process.17a09806", handledRoute: true);
                process.Dispose(); throw;
            }
        }

        private sealed class Witness(WindowsEndpoint endpoint, Process process) : IExitWitness
        {
            public async Task ConfirmExitAsync(CancellationToken ct)
            {
                await process.WaitForExitAsync(ct);
                while (!endpoint.LockAvailable(true) || endpoint.PipeExists()) await Task.Delay(100, ct);
            }
            public void Dispose() => process.Dispose();
        }
    }
}
