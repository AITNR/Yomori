using System.Diagnostics;
using System.Text;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed record DesktopTarget(string Host, int Port, string User, int Width, int Height);
public sealed record DesktopInstance(Guid Operation, DesktopTarget Target, int Pid, long Created);

// The OS owns the window, login UI and connection. Never kill a system client on UI loss,
// and never attribute a window to an instance solely because a PID matches.
public sealed class WorkspaceDesktop(Workspace workspace)
{
    private static string Client => Path.Combine(Environment.SystemDirectory, "mstsc.exe");
    private string Profile(Guid op) => Path.Combine(workspace.Root, $"desktop-{op:N}.rdp");
    public DesktopTarget ReadTarget()
    {
        var target = Workspace.Load<DesktopTarget>(Path.Combine(workspace.Root, "desktop-target.json"));
        if (string.IsNullOrWhiteSpace(target.Host) || target.Host.Length > 253 ||
            target.Host.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')) ||
            Uri.CheckHostName(target.Host) is not (UriHostNameType.IPv4 or UriHostNameType.Dns) ||
            target.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(target.User) || target.User.Length > 128 ||
            target.User.Any(c => char.IsControl(c) || char.IsSurrogate(c) || c is '\u2028' or '\u2029') ||
            target.Height is < 480 or > 4320 || target.Width is < 640 or > 7680)
            throw new InvalidDataException("系统远程桌面目标无效。");
        return target with { Host = RdpTargets.ForMstscClient(target.Host) };
    }
    public bool IsCurrent(DesktopTarget approved)
    {
        try { return approved == ReadTarget(); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return false; }
    }
    public DesktopInstance Open(Guid operation, DesktopTarget approved)
    {
        if (!IsCurrent(approved)) throw new InvalidOperationException("目标已改变，请退出后端后重读配置。");
        string profile = Profile(operation);
        var content = MstscProfile.BuildSessionContent(approved.Host, approved.Port, approved.Width, approved.Height,
            approved.User, hasSavedCredential: false);
        using (var file = new FileStream(profile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.UTF8.GetBytes(content));
            file.Flush(true);
        }
        using var held = File.Open(profile, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var process = Process.Start(new ProcessStartInfo(Client)
        {
            UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory,
            ArgumentList = { profile, "/prompt" }
        }) ?? throw new IOException("无法确认系统客户端启动结果。");
        try { return new(operation, approved, process.Id, process.StartTime.ToFileTimeUtc()); }
        catch (InvalidOperationException e) { throw new IOException("无法确认系统客户端身份。", e); }
    }
    public bool IsAlive(DesktopInstance instance)
    {
        try
        {
            using var client = Process.GetProcessById(instance.Pid);
            using var owner = Process.GetCurrentProcess();
            return !client.HasExited && client.StartTime.ToFileTimeUtc() == instance.Created &&
                owner.SessionId == client.SessionId && string.Equals(client.MainModule?.FileName, Client, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }
    public void Release(DesktopInstance instance)
    {
        try { File.Delete(Profile(instance.Operation)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { FailureLog.Write("workspace.desktop-profile", e, localOnly: true); }
    }
}
