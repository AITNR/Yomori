using System.Security.Cryptography;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspacePackages
{
    private static string EntryDigest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static ScriptSetup.Entry[] SelectedEntries(Workspace root, LaunchProject project, string? selected)
    {
        if (selected == null) return Installed(root, project);
        if (!ScriptSetup.LocalPath(selected) || !File.Exists(selected) ||
            !string.Equals(ScriptPackageService.InstalledEntryPath(selected), selected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择本机已安装的脚本入口。");
        var folder = Path.GetDirectoryName(selected)!;
        var managed = ScriptSetup.Folder(root.Packages, project);
        if (Under(folder, managed))
        {
            var existing = Installed(root, project);
            if (existing.Length != 1 || !string.Equals(existing[0].Path, selected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("安装入口已改变或不唯一。");
            return existing;
        }
        var app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var hostData = Path.GetDirectoryName(root.Root)!;
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var sensitive = new[] { user, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) };
        if (Path.GetDirectoryName(folder) == null || Under(folder, windows) || Under(folder, app) || Under(folder, hostData) ||
            Under(app, folder) || Under(hostData, folder) || sensitive.Any(s => s.Length != 0 && Under(s, folder)) ||
            File.Exists(Path.Combine(folder, "Yomori.exe")))
            throw new InvalidOperationException("不能在系统、用户根目录或主程序目录更新脚本。");
        var entries = ScriptSetup.Entries(LaunchPresetStore.Library, project, root.Packages, [selected])
            .Where(e => !e.Managed && string.Equals(selected, e.Path, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length != 1 || !ScriptPackageService.FindEntries(project, folder, false, library: LaunchPresetStore.Library)
                .Where(p => string.Equals(Path.GetFileName(p), Path.GetFileName(selected), StringComparison.OrdinalIgnoreCase))
                .SequenceEqual([selected], StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("无法唯一核对当前目录的脚本入口。");
        return entries;
    }

    private static bool Under(string path, string parent) => parent.Length != 0 &&
        (string.Equals(path, parent, StringComparison.OrdinalIgnoreCase) ||
         path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
}
