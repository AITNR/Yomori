using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Yomori.Models;

namespace Yomori.Services;

internal static class KeywordFallbackBroker
{
    private static readonly ConcurrentDictionary<string, byte> Disabled = new();
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Active = new();
    private static string Store => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Yomori", "KeywordFallback");
    private static string Worker => Path.Combine(AppContext.BaseDirectory, "keyword-uia", "Yomori.KeywordUia.exe");

    internal static bool HasNormalEntry(TaskConfig task) =>
        (task.UseArgs && !string.IsNullOrWhiteSpace(task.Args)) || task.ConfirmEnterDelaySeconds > 0
        || !string.IsNullOrWhiteSpace(task.LaunchPresetId) || task.WaitMode != WaitModes.DirectProcess;

    internal static bool CanConfigure(TaskConfig task) => task.IsScriptTask && string.IsNullOrEmpty(task.ChannelId)
        && Path.GetExtension(task.ScriptPath.Trim()).Equals(".exe", StringComparison.OrdinalIgnoreCase) && !HasNormalEntry(task);

    internal static string ImageOf(TaskConfig task) => Path.GetFullPath(Environment.ExpandEnvironmentVariables(task.ScriptPath.Trim()));

    internal static void SetEnabled(KeywordFallbackRule rule, bool enabled)
    {
        if (!rule.IsComplete()) return;
        if (enabled) Disabled.TryRemove(rule.Key, out _);
        else
        {
            Disabled.TryAdd(rule.Key, 0);
            if (Active.TryGetValue(rule.Key, out var token))
            {
                try { token.Cancel(); }
                catch (ObjectDisposedException error) { FailureLog.Write("keyword-fallback.revoke-finished", error, localOnly: true); }
            }
        }
    }

    private static string ImageKey(string image) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(image.ToUpperInvariant())));
    private static string AttemptPath(string image) => Path.Combine(Store, ImageKey(image) + ".pending");

    internal static bool HasUnconfirmed(string image) => File.Exists(AttemptPath(image));

    internal static void ResetUnconfirmed(string image)
    {
        Directory.CreateDirectory(Store);
        using var lease = TakeLease(image);
        if (FindExistingImage(image)) throw new InvalidOperationException("请先关闭该脚本窗口，再清除上次未确认的记录。");
        File.Delete(AttemptPath(image));
    }

    internal static async Task<KeywordFallbackResult> PreviewAsync(string image, CancellationToken cancellation)
    {
        return await CallAsync(new KeywordFallbackRequest { ImagePath = image }, preview: true, cancellation).ConfigureAwait(false);
    }

    internal sealed class Session : IDisposable
    {
        private readonly KeywordFallbackRule _rule;
        private readonly FileStream _lease;
        private readonly CancellationTokenSource _stop;
        private readonly string _pending;

        internal Session(KeywordFallbackRule rule, CancellationToken cancellation)
        {
            _rule = rule;
            _pending = AttemptPath(rule.ImagePath);
            _lease = TakeLease(rule.ImagePath);
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            if (!Active.TryAdd(rule.Key, _stop))
            {
                _stop.Dispose();
                _lease.Dispose();
                throw new InvalidOperationException("此启动规则正在使用，未重复触发。");
            }
        }

        internal void ReadyToLaunch()
        {
            CheckStop();
            if (File.Exists(_pending)) throw new InvalidOperationException("上次触发结果未确认。请先核对脚本状态，再到脚本设置清除记录。");
            if (FindExistingImage(_rule.ImagePath)) throw new InvalidOperationException("发现同一脚本仍在运行，不启动第二个实例。");
            var sha = HashImage(_rule.ImagePath);
            if (!string.Equals(sha, _rule.ImageSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("脚本程序已变更，需在脚本设置重新校准。");
        }

        internal void CheckStop()
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (Disabled.ContainsKey(_rule.Key)) throw new OperationCanceledException();
        }

        internal string LastDiagnostic { get; private set; } = "";

        internal string Trigger(int pid)
        {
            CheckStop();
            using var target = Process.GetProcessById(pid);
            var response = CallAsync(new KeywordFallbackRequest
            {
                ImagePath = _rule.ImagePath, OwnerPid = Environment.ProcessId, TargetPid = pid,
                TargetStarted = target.StartTime.ToUniversalTime().Ticks, Rule = _rule, AttemptPath = _pending,
            }, preview: false, _stop.Token).GetAwaiter().GetResult();

            LastDiagnostic = response.Diagnostic;
            if (response.Code == "confirmed") File.Delete(_pending);
            return response.Code;
        }

        internal void Cancel()
        {
            try { _stop.Cancel(); }
            catch (ObjectDisposedException error) { FailureLog.Write("keyword-fallback.cancel-finished", error, localOnly: true); }
        }

        public void Dispose()
        {
            Active.TryRemove(_rule.Key, out _);
            _stop.Dispose();
            _lease.Dispose();
        }
    }

    private static FileStream TakeLease(string image) => new(
        Path.Combine(Store, ImageKey(image) + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static string HashImage(string image)
    {
        using var stream = File.OpenRead(image);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static Session Begin(KeywordFallbackRule rule, string image, CancellationToken token)
    {
        if (!rule.IsComplete() || !string.Equals(image, rule.ImagePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("没有已校准的规则，或已更换脚本入口。");
        Directory.CreateDirectory(Store);
        var session = new Session(rule, token);
        try { session.ReadyToLaunch(); return session; }
        catch (Exception error)
        {
            FailureLog.Write("keyword-fallback.preflight", error, localOnly: true);
            session.Dispose();
            throw;
        }
    }

    private static bool FindExistingImage(string image)
    {
        using var current = Process.GetCurrentProcess();
        var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(image));
        try
        {
            foreach (var p in candidates)
            {
                try
                {
                    if (p.HasExited || p.SessionId != current.SessionId) continue;
                    if (p.MainModule?.FileName is not { } path || path.Equals(image, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (InvalidOperationException error)
                {
                    FailureLog.Write("keyword-fallback.inspect-existing", error, localOnly: true);
                    // A racing process or unreadable identity must not justify a second instance.
                    return true;
                }
                catch (Win32Exception error)
                {
                    FailureLog.Write("keyword-fallback.inspect-existing", error, localOnly: true);
                    return true;
                }
            }
            return false;
        }
        finally { foreach (var process in candidates) process.Dispose(); }
    }

    private static async Task<KeywordFallbackResult> CallAsync(KeywordFallbackRequest request, bool preview,
        CancellationToken cancellation)
    {
        var key = request.Id = Guid.NewGuid().ToString("N");
        var dir = Path.Combine(Store, key);
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "request.json");
        var output = Path.Combine(dir, "reply.json");
        request.CancelPath = Path.Combine(dir, "cancel");
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timer.CancelAfter(preview ? 6500 : 22500);

        using var cancellationMarker = cancellation.Register(() =>
        {
            try { File.WriteAllText(request.CancelPath, string.Empty); }
            catch (Exception error) { FailureLog.Write("keyword-fallback.write-cancel-marker", error, localOnly: true); }
        });
        try
        {
            await File.WriteAllTextAsync(input, JsonSerializer.Serialize(request), timer.Token).ConfigureAwait(false);
            timer.Token.ThrowIfCancellationRequested();
            using var child = StartVerifiedHelper(preview, input, output);
            try { await child.WaitForExitAsync(timer.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error)
            {
                FailureLog.Write("keyword-fallback.helper-stop", error, localOnly: true);
                if (!child.HasExited) child.Kill(entireProcessTree: false);
                await child.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                if (cancellation.IsCancellationRequested) throw;
                return new() { Code = !preview && File.Exists(request.AttemptPath) ? "invoked-unconfirmed" : "timeout" };
            }
            if (child.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length > 4 * 1024 * 1024)
                return new() { Code = !preview && File.Exists(request.AttemptPath) ? "invoked-unconfirmed" : "probe-unavailable",
                    Diagnostic = "worker-exit-" + child.ExitCode };
            var reply = JsonSerializer.Deserialize<KeywordFallbackResult>(
                await File.ReadAllTextAsync(output, timer.Token).ConfigureAwait(false));
            return reply?.Id == key ? reply : new() { Code = "probe-unavailable" };
        }
        finally
        {
            // Unregister before removal; an in-flight revocation may still be publishing the marker.
            cancellationMarker.Dispose();
            try { File.Delete(input); File.Delete(output); File.Delete(request.CancelPath); Directory.Delete(dir); }
            catch (Exception error) { FailureLog.Write("keyword-fallback.probe-cleanup", error, localOnly: true); }
        }
    }

    private static Process StartVerifiedHelper(bool preview, string input, string output)
    {
        var expected = typeof(KeywordFallbackBroker).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == "Yomori.KeywordUia.SHA256")?.Value;
        // This read lease also denies replacement of the pinned executable until Windows has started it.
        using var file = new FileStream(Worker, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (expected is null || !expected.Equals(Convert.ToHexString(SHA256.HashData(file)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("运行包缺少已校验的控件助手。");
        return preview ? StartAsCurrent(Worker, new[] { "preview", input, output })
            : StartStandard(Worker, new[] { "execute", input, output }, Path.GetDirectoryName(Worker)!);
    }

    private static Process StartAsCurrent(string exe, string[] arguments, string? workingDirectory = null)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(exe)! };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("启动控件助手失败。");
    }

    internal static IMonitoredProcess StartScript(string exe, string workingDirectory) =>
        new ManagedProcessAdapter(StartStandard(exe, Array.Empty<string>(), workingDirectory));

    internal static Process StartStandard(string exe, string[] args, string workingDirectory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        // The packaged main app already has requireAdministrator. For this feature only, ask
        // Windows for this user's own restricted linked token, never a token from another process/user.
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            return StartAsCurrent(exe, args, workingDirectory);

        using var linked = StandardToken(identity);
        {
            if (!CreateEnvironmentBlock(out var environment, linked, false))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var command = new StringBuilder();
                foreach (var argument in new[] { exe }.Concat(args))
                {
                    if (argument.Contains('"') || argument.EndsWith('\\')) throw new InvalidOperationException("启动路径格式不受支持。");
                    if (command.Length != 0) command.Append(' ');
                    command.Append('"').Append(argument).Append('"');
                }
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
                if (!CreateProcessWithTokenW(linked, 0, exe, command, 0x400 /* CREATE_UNICODE_ENVIRONMENT */,
                    environment, workingDirectory, ref startup, out var process))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var tracked = Process.GetProcessById(process.Pid);
                    _ = tracked.SafeHandle; // Pin process identity before releasing the handle from CreateProcess.
                    return tracked;
                }
                finally { CloseHandle(process.Process); CloseHandle(process.Thread); }
            }
            finally { DestroyEnvironmentBlock(environment); }
        }
    }

    private static SafeAccessTokenHandle StandardToken(WindowsIdentity caller)
    {
        var callerSid = caller.User ?? throw new InvalidOperationException("无法验证当前 Windows 用户。");
        if (callerSid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            callerSid.IsWellKnown(WellKnownSidType.LocalServiceSid) ||
            callerSid.IsWellKnown(WellKnownSidType.NetworkServiceSid))
            throw new InvalidOperationException("系统或服务账户不能触发脚本控件。");

        var isLinked = GetTokenInformation(caller.AccessToken, 19 /* TokenLinkedToken */, out var limited, IntPtr.Size, out _);
        if (!isLinked)
        {
            limited?.Dispose();
            // A VM or built-in administrator can have no linked token. Use the documented Windows
            // standard-user Safer level (removes admin rights); no policy or security settings are changed.
            if (!SaferCreateLevel(2 /* user */, 0x20000 /* NORMALUSER */, 1, out var level, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!SaferComputeTokenFromLevel(level, caller.AccessToken, out limited, 0, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { SaferCloseLevel(level); }
        }

        try
        {
            if (limited is null || limited.IsInvalid) throw new InvalidOperationException("无法取得普通权限令牌。");
            using var user = new WindowsIdentity(limited.DangerousGetHandle());
            if (user.User is not { } tokenSid || !callerSid.Equals(tokenSid) || new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("受限令牌不是当前账号的普通权限令牌。");
            var integrity = Integrity(limited);
            if (!isLinked && integrity > 0x2000)
            {
                SetMediumLabel(limited); // only reduce an already restricted token, never raise one
                integrity = Integrity(limited);
            }
            if (integrity != 0x2000 || !HasOnlyStandardPrivileges(limited))
                throw new InvalidOperationException("无法确认普通权限，未切换为管理员启动。");
            return limited;
        }
        catch (Exception error)
        {
            FailureLog.Write("keyword-fallback.verify-standard-token", error, localOnly: true);
            limited?.Dispose();
            throw;
        }
    }

    private static int Integrity(SafeAccessTokenHandle token)
    {
        GetTokenInformationBuffer(token, 25 /* TokenIntegrityLevel */, IntPtr.Zero, 0, out var size);
        if (size <= 0 || size > 1024) return -1;
        var data = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformationBuffer(token, 25, data, size, out _)) return -1;
            var sid = Marshal.ReadIntPtr(data);
            var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
            return count == 0 ? -1 : Marshal.ReadInt32(GetSidSubAuthority(sid, count - 1));
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    private static bool HasOnlyStandardPrivileges(SafeAccessTokenHandle token)
    {
        // No enabled or disabled (re-enableable) administrative privileges may be present.
        var names = new[] { "SeTcbPrivilege", "SeDebugPrivilege", "SeImpersonatePrivilege", "SeAssignPrimaryTokenPrivilege",
            "SeBackupPrivilege", "SeRestorePrivilege", "SeLoadDriverPrivilege", "SeTakeOwnershipPrivilege",
            "SeCreateTokenPrivilege", "SeSystemEnvironmentPrivilege" };
        var forbidden = new HashSet<long>();
        foreach (var name in names)
        {
            if (!LookupPrivilegeValueW(null, name, out var value)) return false;
            forbidden.Add(value);
        }
        GetTokenInformationBuffer(token, 3 /* TokenPrivileges */, IntPtr.Zero, 0, out var size);
        if (size < 4 || size > 32 * 1024) return false;
        var data = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformationBuffer(token, 3, data, size, out _)) return false;
            var count = Marshal.ReadInt32(data);
            if (count < 0 || count > (size - 4) / 12) return false;
            for (var i = 0; i < count; i++)
                if (forbidden.Contains(Marshal.ReadInt64(data, 4 + 12 * i))) return false;
            return true;
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    private static void SetMediumLabel(SafeAccessTokenHandle token)
    {
        var medium = new SecurityIdentifier("S-1-16-8192");
        var bytes = new byte[medium.BinaryLength];
        medium.GetBinaryForm(bytes, 0);
        var header = Marshal.SizeOf<TokenLabel>();
        var data = Marshal.AllocHGlobal(header + bytes.Length);
        try
        {
            var sid = IntPtr.Add(data, header);
            Marshal.Copy(bytes, 0, sid, bytes.Length);
            Marshal.StructureToPtr(new TokenLabel { Sid = sid, Attributes = 0x20 /* SE_GROUP_INTEGRITY */ }, data, false);
            if (!SetTokenInformation(token, 25, data, header + bytes.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    internal static string Explain(string code) => code switch
    {
        "requires-standard-permissions" => "此脚本需要管理员权限；此版本只允许读取，不会自动点击。",
        "foreground-unavailable" or "not-main-window" or "inactive-window" or "blocking-popup" =>
            "目标主窗口不在前台、被弹窗挡住或已经关闭；未点击。",
        "identity-unavailable" or "owner-unavailable" => "无法确认主控或窗口身份；未点击。",
        "wrong-window" => "前台窗口不是设置中的脚本；没有读取其他窗口。",
        "no-controls" => "该窗口没有可读的内部控件；未点击。",
        "ambiguous-state" => "状态标记不唯一或同时存在；未点击。",
        "identity-changed" or "invalid-rule" => "程序或校准规则已变化；请重新校准。",
        "button-unavailable" => "找不到唯一、可见且启用的已校准按钮；未点击。",
        "idle-not-confirmed" or "not-idle" => "未确认是已校准的空闲页面；未点击。",
        "invoked-unconfirmed" => "发出了触发请求，但没有确认任务运行；不会重复点击。",
        "timeout" => "读取控件超时；没有重试。",
        _ => "无法读取或核对控件；没有进行下一步操作。",
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenLabel { public IntPtr Sid; public uint Attributes; }
    [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "GetTokenInformation")]
    private static extern bool GetTokenInformationBuffer(SafeAccessTokenHandle token, int kind, IntPtr data, int length, out int written);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr data, int length);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SaferCreateLevel(
        uint scope, uint level, uint flags, out IntPtr handle, IntPtr reserved);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SaferComputeTokenFromLevel(
        IntPtr level, SafeAccessTokenHandle input, out SafeAccessTokenHandle output, uint flags, IntPtr reserved);
    [DllImport("advapi32.dll")] private static extern bool SaferCloseLevel(IntPtr handle);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValueW(
        string? system, string name, out long value);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, int index);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedCount;
        public IntPtr ReservedPointer, StdInput, StdOutput, StdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr Process, Thread; public int Pid, Tid; }
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind,
        out SafeAccessTokenHandle data, int length, out int written);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(
        out IntPtr environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv.dll")] private static extern bool DestroyEnvironmentBlock(IntPtr environment);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logonFlags,
        string app, StringBuilder command, uint creationFlags, IntPtr environment, string directory,
        ref StartupInfo startup, out ProcessInfo process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

