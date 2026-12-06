using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Yomori.Services;

namespace Yomori.Views.Controls;

public static class ScriptProjectIcons
{
    private static readonly string IconDirectory = Path.Combine(AppContext.BaseDirectory, "Assets", "ScriptIcons");
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? ForProject(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) ||
            !projectId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;

        if (!Cache.TryGetValue(projectId, out var icon))
        {
            var path = Path.Combine(IconDirectory, projectId.ToLowerInvariant() + ".png");
            icon = File.Exists(path) ? new BitmapImage(new Uri(path, UriKind.Absolute)) : null;
            Cache.Add(projectId, icon);
        }
        return icon;
    }

    public static ImageSource? ForQueue(string? projectId, string? name, string? scriptPath)
    {
        if (projectId is not null) return ForProject(projectId);

        // 老任务没有项目 ID，只在名称或入口文件能唯一对应时展示项目图标。
        // 保持为显示用途，无需探测本地或远端安装目录。
        var projects = LaunchPresetStore.Library.Projects;
        var nameMatches = projects.Where(project => project.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (nameMatches.Length == 1) return ForProject(nameMatches[0].Id);

        var entry = Path.GetFileName(scriptPath?.Trim().Trim('"'));
        if (string.IsNullOrEmpty(entry)) return null;
        var entryMatches = projects.Where(project => project.Entries.Contains(entry, StringComparer.OrdinalIgnoreCase)).Take(2).ToArray();
        return entryMatches.Length == 1 ? ForProject(entryMatches[0].Id) : null;
    }
}
