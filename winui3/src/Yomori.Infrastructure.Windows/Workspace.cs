using System.Text.Json;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// No directory supplied by the client is ever resolved here. Preview roots are separate
// from the application's AppPaths, even when launched from a portable installation.
public sealed class Workspace : IDisposable
{
    private readonly FileStream _lock;
    private readonly Dictionary<string, FileStream> _authorized = new(StringComparer.OrdinalIgnoreCase);
    public string Root { get; }
    public string Scripts => Path.Combine(Root, "scripts");
    public string Operations => Path.Combine(Root, "operations");
    public Workspace(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("工作区无效。");
        var parent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(parent)) throw new InvalidOperationException("无法定位当前用户数据目录。");
        foreach (string part in new[] { "Yomori", "HostWorkspaces", id.ToString("N") })
        {
            parent = Directory.CreateDirectory(Path.Combine(parent, part)).FullName;
            CheckPath(parent);
        }
        Root = parent;
        var path = Path.Combine(Root, ".host.lock");
        CheckPath(path);
        _lock = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            foreach (string dir in new[] { Scripts, Operations, Path.Combine(Root, "logs") })
            {
                Directory.CreateDirectory(dir);
                CheckPath(dir);
            }
            foreach (var file in Directory.EnumerateFileSystemEntries(Root)) CheckPath(file);
            FailureLog.Configure(Path.Combine(Root, "logs"), Path.Combine(Root, "logs"));
        }
        catch { _lock.Dispose(); throw; }
    }
    // Hold the images approved at startup against replacement until shutdown. New files
    // may be edited into the plan, but require another explicit launch before execution.
    public void AuthorizeInstalledPrograms()
    {
        CheckPath(Scripts);
        foreach (var file in Directory.EnumerateFiles(Scripts, "*.exe"))
        {
            CheckPath(file);
            var image = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!_authorized.TryAdd(file, image)) image.Dispose();
        }
    }
    public string ApprovedPath(string? name)
    {
        var path = ProgramPath(name);
        if (!_authorized.TryGetValue(path, out var image))
            throw new InvalidOperationException("此程序未在本次启动时授权，请核对脚本后重启后端。");
        using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Identity(image) != Identity(current)) throw new InvalidOperationException("任务程序已改变，请核对后重启后端。");
        return path;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        out FileInformation result);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    private static (uint, uint, uint) Identity(FileStream file)
    {
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var info) || info.Links != 1)
            throw new InvalidOperationException("无法核实独立程序文件身份或存在硬链接。");
        return (info.Volume, info.IndexHigh, info.IndexLow);
    }
    public static void CheckPath(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("工作区不允许重解析点。");
    }
    public string LogPath(string? name)
    {
        CheckPath(Scripts);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) != -1 || !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请填写 scripts 内的单个 .log 文件名。");
        var path = Path.Combine(Scripts, name);
        CheckPath(path);
        if (!File.Exists(path)) throw new InvalidOperationException("请先确认工作区日志文件存在。");
        return path;
    }
    public string ProgramPath(string? name)
    {
        CheckPath(Scripts);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) != -1 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择工作区 scripts 目录内的可执行文件。");
        var path = Path.Combine(Scripts, name);
        CheckPath(path);
        if (!File.Exists(path)) throw new InvalidOperationException("工作区未找到指定脚本，请重新检查目录。");
        return path;
    }
    public static T Load<T>(string path) where T : class
    {
        CheckPath(path);
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("记录内容为空。");
    }
    public static void Save<T>(string path, T value)
    {
        CheckPath(path);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public void Dispose()
    {
        foreach (var image in _authorized.Values) image.Dispose();
        _lock.Dispose();
    }
}
