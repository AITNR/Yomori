using System.Text.Json;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// No directory supplied by the client is ever resolved here. Preview roots are separate
// from the application's AppPaths, even when launched from a portable installation.
public sealed partial class Workspace : IDisposable
{
    private readonly FileStream _lock;
    private readonly Dictionary<string, FileStream> _authorized = new(StringComparer.OrdinalIgnoreCase);
    public bool AllowReplay { get; init; }
    public bool AllowAgentReplay { get; init; }
    public string Root { get; }
    public string Scripts => Path.Combine(Root, "scripts");
    internal string Packages => Path.Combine(Scripts, "packages");
    private volatile Dictionary<string, string> _managed = new(StringComparer.OrdinalIgnoreCase);
    internal static string Key(string project, string folder, string path) =>
        $"{project} / {Path.GetFileName(path)} · {Yomori.Services.ScriptSetup.Digest(Path.GetRelativePath(folder, path))[..12]}";
    public string ProgramKey(string path) => _managed.FirstOrDefault(item => string.Equals(item.Value, path, StringComparison.OrdinalIgnoreCase)).Key
        ?? (Path.IsPathFullyQualified(path) && !string.Equals(Path.GetDirectoryName(path), Scripts, StringComparison.OrdinalIgnoreCase)
            ? ExternalProgramKey(path) : Path.GetFileName(path));
    private static string ExternalProgramKey(string path) => "external/" + ScriptSetup.Digest(path.ToUpperInvariant());
    public IEnumerable<string> Programs() => Directory.EnumerateFiles(Scripts, "*.exe")
        .Where(p => !File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)).Select(p => Path.GetFileName(p)!).Concat(_managed.Keys);
    internal void RefreshManaged()
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(Packages))
            foreach (var project in Yomori.Services.LaunchPresetStore.Library.Projects)
                foreach (var entry in WorkspacePackages.Installed(this, project))
                    entries.Add(Key(project.Id, Packages, entry.Path), entry.Path);
        _managed = entries;
    }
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
            RefreshManaged();
        }
        catch { _lock.Dispose(); throw; }
    }
    // Only pinned files from the verified launch manifest may be run. Enumeration is for the picker only.
    public void AuthorizeInstalledPrograms(IEnumerable<Yomori.Contracts.ProgramApproval> selected)
    {
        var pending = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (_authorized.Count != 0) throw new InvalidOperationException("须在启动前确认程序授权。");
            foreach (var approval in selected)
            {
                var image = OpenProgramImage(approval.Path);
                if (!pending.TryAdd(approval.Path, image)) { image.Dispose(); throw new InvalidDataException(); }
                if (ReadProgramIdentity(image) != approval) throw new InvalidDataException("程序已替换，请重新核对。");
            }
            foreach (var pair in pending) _authorized.Add(pair.Key, pair.Value);
            pending.Clear();
        }
        finally { foreach (var image in pending.Values) image.Dispose(); }
    }
    public static Yomori.Contracts.ProgramApproval InspectProgram(string path)
    {
        using var file = OpenProgramImage(path);
        return ReadProgramIdentity(file);
    }
    private static FileStream OpenProgramImage(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal) || path.Length > 1024 ||
            path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':') ||
            path.Any(char.IsControl) || new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
            throw new InvalidDataException("请核对本机程序路径。");
        for (var parent = new FileInfo(path).Directory; parent != null; parent = parent.Parent) CheckPath(parent.FullName);
        CheckPath(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }
    private static Yomori.Contracts.ProgramApproval ReadProgramIdentity(FileStream image)
    {
        var (volume, high, low) = Identity(image);
        return new(image.Name, $"{volume:X8}-{high:X8}{low:X8}", image.Length,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image)));
    }
    public string ApprovedPath(string? name)
    {
        var path = name != null && name.StartsWith("external/", StringComparison.Ordinal)
            ? _authorized.Keys.SingleOrDefault(p => ExternalProgramKey(p) == name) ?? throw new InvalidOperationException("请先核对外部程序授权。")
            : ProgramPath(name);
        if (!_authorized.TryGetValue(path, out var image))
            throw new InvalidOperationException("此程序未在本次启动时授权，请核对脚本后重启后端。");
        using var current = OpenProgramImage(path);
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
    public string LogKey(string path) => Path.IsPathFullyQualified(path) &&
        path.StartsWith(Scripts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        ? path[(Scripts.Length + 1)..].Replace('\\', '/') : Path.GetFileName(path);

    public string LogPath(string? name)
    {
        CheckPath(Scripts);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请填写 scripts 内已有的 .log 相对路径。");
        var path = Scripts;
        foreach (var part in name.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                System.Text.RegularExpressions.Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]) *(\.|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                throw new InvalidOperationException("日志路径含无效目录或文件名。");
            path = Path.Combine(path, part);
            CheckPath(path);
        }
        if (!File.Exists(path)) throw new InvalidOperationException("请先确认工作区日志文件存在。");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        _ = Identity(file);
        return path;
    }
    public string ProgramPath(string? name)
    {
        CheckPath(Scripts);
        if (name != null && _managed.TryGetValue(name, out var managed))
        {
            if (!Yomori.Services.ScriptSetup.LocalPath(managed) || !File.Exists(managed))
                throw new InvalidOperationException("已安装脚本已改变，请重新核对目录。");
            return managed;
        }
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
