using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostSession
{
    // The scope follows this async restart through the launch gate. A watch task may capture
    // the context, so clear the shared holder as soon as the child environment is built.
    private static readonly AsyncLocal<LaunchConsent?> CurrentConsent = new();
    private sealed class LaunchConsent(string? approval) : IDisposable
    {
        private string? _value = approval ?? "session";
        internal string Take() => Interlocked.Exchange(ref _value, null) ?? throw new InvalidOperationException();
        public void Dispose() { _value = null; CurrentConsent.Value = null; }
    }
    internal static IDisposable ForThisLaunch(string? approval) => CurrentConsent.Value = new LaunchConsent(approval);

    internal sealed class McpGrant(int port, string token)
    {
        internal int Port { get; } = port;
        internal string Token { get; } = token;
    }

    internal static void ValidateGrants(string[] grants, McpGrant? mcp)
    {
        bool Has(string option) => grants.Contains(option, StringComparer.Ordinal);
        if (grants.Distinct(StringComparer.Ordinal).Count() != grants.Length || grants.Any(g => g is not
            ("--allow-local" or "--allow-agent" or "--allow-desktop" or "--allow-graphics" or "--allow-input" or
             "--allow-agent-replay" or "--allow-replay" or "--allow-shots" or "--allow-session-finish" or
             "--allow-auto-connect" or "--allow-agent-repair" or "--allow-mcp" or "--allow-mcp-write" or
             "--allow-web" or "--allow-web-tasks" or "--allow-web-observation" or "--allow-web-input")))
            throw new InvalidOperationException("后台授权项无效或重复，请重新选择。");
        if (!Has("--allow-local") && Has("--allow-replay") ||
            !Has("--allow-agent") && (Has("--allow-agent-replay") || Has("--allow-shots") || Has("--allow-agent-repair") ||
                Has("--allow-session-finish") || Has("--allow-auto-connect") || Has("--allow-web-input")) ||
            !Has("--allow-graphics") && (Has("--allow-input") || Has("--allow-auto-connect") || Has("--allow-web-observation")) ||
            !Has("--allow-web") && (Has("--allow-web-tasks") || Has("--allow-web-observation")) ||
            Has("--allow-web-input") && !Has("--allow-web-observation") ||
            Has("--allow-mcp-write") && (!Has("--allow-mcp") || Has("--allow-replay") || Has("--allow-agent-replay")))
            throw new InvalidOperationException("启动授权缺少前置条件或存在冲突，请核对后重试。");
        if (Has("--allow-mcp") != (mcp != null) || mcp != null && (mcp.Port is < 1024 or > 65535 ||
            mcp.Token is not { Length: >= 32 and <= 256 } || mcp.Token.Any(c => c is < '!' or > '~')))
            throw new InvalidOperationException("请重新确认本次 MCP 授权和端口。");
    }

    internal static ProcessStartInfo LaunchInfo(string server, Guid id, string[] grants, McpGrant? mcp)
    {
        ValidateGrants(grants, mcp);
        var start = new ProcessStartInfo(Path.Combine(server, "Yomori.Host.exe"))
        {
            WorkingDirectory = server, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "--workspace", id.ToString("N"), "--tray" }
        };
        foreach (var grant in grants) start.ArgumentList.Add(grant);
        // Inherited environment is not consent. Modify only the private child environment.
        start.Environment.Remove("YOMORI_PROGRAM_APPROVAL");
        if (CurrentConsent.Value is { } consent) start.Environment["YOMORI_PROGRAM_APPROVAL"] = consent.Take();
        start.Environment.Remove("YOMORI_WORKSPACE_MCP_PORT");
        start.Environment.Remove("YOMORI_WORKSPACE_MCP_TOKEN");
        if (mcp != null)
        {
            start.Environment["YOMORI_WORKSPACE_MCP_PORT"] = mcp.Port.ToString(CultureInfo.InvariantCulture);
            start.Environment["YOMORI_WORKSPACE_MCP_TOKEN"] = mcp.Token;
        }
        return start;
    }

    // Missing, denied, wrong entry type and reparse points must not collapse into File.Exists.
    private static bool CheckPath(string path, bool directory)
    {
        if (!Path.IsPathFullyQualified(path)) throw new UnauthorizedAccessException();
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
        if (parent != null && !CheckPath(parent, true)) return false;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.session.missing-file.a99d9888", handledRoute: true);
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.session.missing-folder.0e0c12e0", handledRoute: true);
            return false;
        }
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new UnauthorizedAccessException("后台组件或数据目录含不安全的路径。");
        return true;
    }

    private static void EnsureDirectory(string path)
    {
        if (CheckPath(path, true)) return;
        Directory.CreateDirectory(path);
        if (!CheckPath(path, true)) throw new DirectoryNotFoundException("无法创建前端状态目录。");
    }

    [DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool WaitNamedPipe(string name, uint timeout);
}
