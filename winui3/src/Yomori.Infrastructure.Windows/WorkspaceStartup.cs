using Microsoft.Win32;

namespace Yomori.Backend.Windows;

// A workspace never adopts the production startup command or the privileges of the
// current session. On the next sign-in the tray is available for explicit authorization.
public sealed class WorkspaceStartup(Guid id)
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _name = $"Yomori.Workspace.{id:N}";
    private readonly string _command = $"\"{Environment.ProcessPath}\" --workspace {id:N} --tray";
    // Preserve the exact original spelling. A missing value is different from an
    // unreadable value or one owned by a different installation.
    private string? ReadOwned(RegistryKey? key)
    {
        if (key == null || !key.GetValueNames().Contains(_name, StringComparer.OrdinalIgnoreCase)) return null;
        if (key.GetValueKind(_name) != RegistryValueKind.String ||
            key.GetValue(_name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string text ||
            !string.Equals(text, _command, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("同名启动项内容不匹配，未覆盖。请核对程序路径及现有启动项。");
        return text;
    }

    public string Status()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return ReadOwned(key) == null ? "off" : "on";
        }
        catch (InvalidOperationException) { return "conflict"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return "unavailable"; }
    }

    private void Write(RegistryKey key, string? value)
    {
        if (value == null) key.DeleteValue(_name);
        else key.SetValue(_name, value, RegistryValueKind.String);
    }

    private void RestoreChecked(RegistryKey key, string? previous, string? intended, bool writeReturned)
    {
        var current = ReadOwned(key);
        if (current == previous) return;
        // HKCU Run has no compare-and-swap. Do not compensate an ambiguous write
        // or overwrite a value changed by another writer since our write.
        if (!writeReturned || current != intended) throw new IOException("启动项已变化，未覆盖。");
        Write(key, previous);
        if (ReadOwned(key) != previous) throw new IOException("启动项恢复未获确认。");
    }

    public void Set(bool enable, string? expected)
    {
        if (expected is not ("on" or "off") || (enable && _command.Length > 260))
            throw new InvalidOperationException("启动项不可修改，请核对程序路径及现有启动项。");
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        var previous = ReadOwned(key);
        if ((previous != null) != (expected == "on")) throw new InvalidOperationException("启动项已改变，未覆盖，请刷新后核对。");
        if (enable == (previous != null)) return;
        var intended = enable ? _command : null;
        bool writeReturned = false;
        try
        {
            Write(key, intended);
            writeReturned = true;
            if (ReadOwned(key) != intended) throw new IOException("启动项写入后未能核实。");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            try { RestoreChecked(key, previous, intended, writeReturned); }
            catch (Exception restoreError)
            {
                // Only a verified rejection may be journaled as such by HostState.Write.
                throw new IOException("启动项状态待核实，请检查登录启动项。", restoreError);
            }
            throw new InvalidOperationException("启动项修改失败，已核实仍为原值。", error);
        }
    }
}
