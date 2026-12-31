using Microsoft.Win32;

namespace Yomori.Backend.Windows;

// A workspace never adopts the production startup command or the privileges of the
// current session. On the next sign-in the tray is available for explicit authorization.
public sealed class WorkspaceStartup(Guid id)
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _name = $"Yomori.Workspace.{id:N}";
    private readonly string _command = $"\"{Environment.ProcessPath}\" --workspace {id:N} --tray";
    private string Inspect(RegistryKey? key)
    {
        var existing = key?.GetValue(_name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (existing == null) return "off";
        return existing is string text && key!.GetValueKind(_name) == RegistryValueKind.String &&
            string.Equals(text, _command, StringComparison.OrdinalIgnoreCase) ? "on" : "conflict";
    }
    public string Status()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return Inspect(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return "unavailable"; }
    }
    public void Set(bool enable, string? expected)
    {
        if (expected is not ("on" or "off") || (enable && _command.Length > 260))
            throw new InvalidOperationException("启动项不可修改，请核对程序路径及现有启动项。");
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (Inspect(key) != expected) throw new InvalidOperationException("启动项已改变，未覆盖，请刷新后核对。");
        if (enable) key.SetValue(_name, _command, RegistryValueKind.String);
        else if (expected == "on") key.DeleteValue(_name);
        if (Inspect(key) != (enable ? "on" : "off")) throw new IOException("启动项写入后未能核实。");
    }
}
