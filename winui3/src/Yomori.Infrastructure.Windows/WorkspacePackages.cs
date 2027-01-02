using System.Security.Cryptography;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// All project, source, directory and filename choices are made from the installed catalog.
// Network work is independent of the host command gate and survives a viewer disconnect.
public sealed partial class WorkspacePackages(Workspace workspace, WorkspaceConfiguration config) : IDisposable
{
    private sealed record Preview(Guid Id, string Version, LaunchProject Project, ScriptSetup.Entry? Installed,
        ScriptPackageTransfer.Candidate Candidate, long Created, string? Selected, string? Digest);
    private Preview? _preview;
    private sealed record UpdatePreview(Guid Id, string Config, string Version, string Url, long Created);
    private UpdatePreview? _update;
    private CancellationTokenSource? _cancel;
    private Task? _worker;
    private volatile PackageView? _view;
    public PackageView? View => _view;
    public bool Busy => _worker != null;
    public bool Finished => _worker?.IsCompleted == true;
    public void Collect()
    {
        if (!Finished) return;
        _worker!.GetAwaiter().GetResult();
        _worker = null;
        _cancel?.Dispose();
        _cancel = null;
    }
    public static CatalogItem[] Catalog(string? query)
    {
        var text = query?.Trim() ?? "";
        return LaunchPresetStore.Library.Projects.Where(p => new[] { p.Id, p.Name, p.Game }.Concat(p.Entries)
            .Any(value => value.Contains(text, StringComparison.OrdinalIgnoreCase)))
            .Select(p => new CatalogItem(p.Id, p.Name, p.Game, ScriptPackageService.GetSource(p) != null,
                p.MirrorChyanRid.Length > 0, p.Entries.ToArray())).ToArray();
    }
    internal static ScriptSetup.Entry[] Installed(Workspace root, LaunchProject project)
    {
        var folder = ScriptSetup.Folder(root.Packages, project);
        if (!Directory.Exists(folder)) return [];
        if (!ScriptSetup.LocalPath(folder)) throw new InvalidOperationException("脚本目录无效。");
        CheckTree(folder);
        return ScriptSetup.Entries(LaunchPresetStore.Library, project, root.Packages, []).ToArray();
    }
    private static void CheckTree(string folder)
    {
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.TryPop(out var sub))
            foreach (var entry in Directory.EnumerateFileSystemEntries(sub))
            {
                Workspace.CheckPath(entry);
                if (Directory.Exists(entry)) pending.Push(entry);
            }
    }
    public void Cancel(Guid id)
    {
        if (_view?.Operation != id || !Busy) throw new InvalidOperationException("该传输已结束。");
        _cancel!.Cancel();
    }
    public void Start(Command command, bool canReplace)
    {
        if (Busy || command.Enabled != true) throw new InvalidOperationException("请确认操作并等待前一项完成。");
        config.CheckCurrent();
        var install = command.Method == "package-install";
        var downloadUpdate = command.Method == "update-download";
        var update = _update;
        if (downloadUpdate && (update == null || command.Target != null || update.Id != command.Instance ||
            update.Config != config.Version || Environment.TickCount64 - update.Created > 600000))
            throw new InvalidOperationException("更新信息已过期，请重新检查应用更新。");
        var project = command.Method is "update-check" or "update-download" ? null : LaunchPresetStore.Library.Projects.SingleOrDefault(p => p.Id == command.Target)
            ?? throw new InvalidOperationException("请选择目录中的脚本。");
        var preview = _preview;
        var selected = command.TaskEdit?.Source;
        if (command.TaskEdit != null && !TaskEditorWire.ValidEnvelope(command)) throw new InvalidOperationException("脚本来源未确认。");
        if (install && (preview == null || selected != preview.Selected || command.Instance != preview.Id || preview.Project != project ||
            command.Version != preview.Version || Environment.TickCount64 - preview.Created > 600000))
            throw new InvalidOperationException("安装预览已过期，请重新检查版本。");
        if (install && !canReplace) throw new InvalidOperationException("请在未授权本机执行和代理派发的后台中安装或更新，完成后重新核对并授权程序。");
        var network = config.Network;
        var mirror = config.ScriptMirror;
        var channel = config.UpdateChannel;
        _preview = null;
        _update = null;
        _cancel = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        var token = _cancel.Token;
        var basis = new PackageView(command.Operation, project?.Id, "checking", install ? "正在准备下载" : "正在检查版本");
        _view = basis;
        _worker = Task.Run(async () =>
        {
            bool published = false;
            try
            {
                if (project == null)
                {
                    if (downloadUpdate)
                    {
                        await DownloadUpdateAsync(update!, network, basis, token);
                        return;
                    }
                    var result = await UpdateService.CheckAsync(channel, network, token);
                    token.ThrowIfCancellationRequested();
                    if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Latest is { SetupUrl: { } url } latest &&
                        MirrorChyanUpdate.MatchInstaller(url, MirrorChyanUpdate.InstallerName(latest.Version)) is { } matched &&
                        matched.Channel == UpdateChannels.Normalize(channel) && matched.Version == latest.Version)
                        _update = new(command.Operation, command.Version!, latest.Version, url, Environment.TickCount64);
                    _view = basis with { Phase = _update != null ? "update-ready" : result.Status == UpdateCheckStatus.Failed ? "failed" : "checked",
                        Message = result.Message, Version = result.Latest?.Version, Installed = UpdateService.CurrentVersion };
                    return;
                }
                var entries = SelectedEntries(workspace, project, selected);
                var installed = entries.FirstOrDefault();
                var programs = entries.Where(e => e.Managed).Select(e => Workspace.Key(project.Id, workspace.Packages, e.Path)).ToArray();
                if (command.Method == "package-inspect")
                {
                    _view = basis with { Phase = "installed-check", Installed = installed?.Version, Programs = programs,
                        Message = installed == null ? "未找到工作区安装入口。" : "已找到工作区安装入口。" };
                    return;
                }
                if (!install)
                {
                    var candidate = await ScriptPackageTransfer.ResolveAsync(project, network, mirror, installed?.Path, token);
                    token.ThrowIfCancellationRequested();
                    var result = basis with { Installed = installed?.Version, Version = candidate?.Package.Version,
                        Source = candidate?.Source, Programs = programs, Phase = "checked" };
                    if (candidate == null) { _view = result with { Message = "未找到匹配的下载，请检查网络或手动添加。" }; return; }
                    if (installed != null)
                    {
                        var prior = ScriptInstalledVersion.Read(project, installed.Path);
                        var release = ScriptInstalledVersion.NormalizeRelease(project, candidate.Package.Version);
                        if (prior is not { CanCompare: true } || release == null || entries.Length > 1)
                        { _view = result with { Message = "现有入口或版本无法唯一核实，未覆盖。" }; return; }
                        if (UpdateService.CompareVersions(release, prior.Value) <= 0)
                        { _view = result with { Message = "已安装版本无需更新。" }; return; }
                    }
                    _preview = new(command.Operation, command.Version!, project, installed, candidate, Environment.TickCount64,
                        selected, installed == null ? null : EntryDigest(installed.Path));
                    _view = result with { Phase = "preview", Message = installed == null ? "可下载，等待确认。" : "可在原目录更新，等待确认。" };
                    return;
                }
                bool Valid()
                {
                    config.CheckCurrent();
                    var current = SelectedEntries(workspace, project, selected);
                    return !token.IsCancellationRequested && config.Version == preview!.Version &&
                        (preview.Installed == null ? current.Length == 0 : current.Length == 1 && current[0].Id == preview.Installed.Id &&
                            EntryDigest(current[0].Path) == preview.Digest);
                }
                if (!Valid()) throw new InvalidOperationException("安装目标已改变。");
                var delivery = await ScriptPackageTransfer.DeliveryAsync(preview!.Candidate, project, network, token);
                if (delivery == null) { _view = basis with { Phase = "failed", Message = "下载授权或版本已改变，请核对工作区 Mirror 酱凭据并重新检查。" }; return; }
                var (package, hash) = delivery.Value;
                if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                    (preview.Candidate.MirrorPlatform != null && hash == null)) throw new InvalidDataException("无效的交付信息。");
                var download = basis with { Phase = "downloading", Version = package.Version, Source = preview.Candidate.Source, Message = "下载与校验中" };
                _view = download;
                var progress = new ProgressSink(p => _view = download with { Percent = (int)Math.Clamp(p * 100, 0, 100) });
                var resultCode = await ScriptPackageInstall.StageAsync(LaunchPresetStore.Library, project, workspace.Packages,
                    package, installed?.Path, hash,
                    async file => (await ScriptPackageTransfer.DownloadAsync(package, file, network, hash, progress, token,
                        command.Operation.ToString("N"), preview.Candidate.MirrorPlatform != null)).Ok,
                    () => Task.FromResult(Valid()), token, command.Operation.ToString("N"), preview.Candidate.MirrorPlatform != null,
                    recheckInstalled: path => path == preview.Installed?.Path && Valid());
                published = resultCode is "installed" or "updated";
                if (published) workspace.RefreshManaged();
                var done = published;
                _view = download with { Phase = done ? resultCode : resultCode == "manual_required" ? "manual" : "failed",
                    Programs = done ? SelectedEntries(workspace, project, selected).Where(e => e.Managed).Select(e => Workspace.Key(project.Id, workspace.Packages, e.Path)).ToArray() : programs,
                    Message = resultCode switch
                    {
                        "installed" => "安装完成。请核对程序并重新启动后台授权执行。",
                        "updated" => "已在原目录更新。请核对程序并重新启动后台授权执行。",
                        "manual_required" => "安装文件已存入 scripts\\packages\\Installers，请核实后手动安装。",
                        "hash_mismatch" => "文件摘要不匹配，未安装。", "stale" => "目标已改变，未安装。",
                        _ => "未安装，请核对下载来源、包格式和本机权限。"
                    } };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            { _view = basis with { Phase = "cancelled", Message = "已取消或超时，请核对实际安装状态。" }; }
            catch (Exception error)
            {
                FailureLog.Write("workspace.package", error, command.Operation.ToString("N"), localOnly: true);
                if (published)
                {
                    _view = basis with { Phase = "uncertain", Message = "脚本文件已写入，但刷新目录失败。请检查已安装版本和任务路径，勿重复安装。" };
                    return;
                }
                _view = basis with { Phase = error is ScriptPackageService.UpdateRollbackException ? "uncertain" : "failed",
                    Message = error is ScriptPackageService.UpdateRollbackException ? "更新回滚未完成，请保留暂存目录并核对原文件。" : "操作失败，请核对网络、目录和工作区日志。" };
            }
        });
    }
    private sealed record DownloadReceipt(Guid Operation, Guid Preview, string Version, long Length, string Digest);
    private string ReceiptPath(Guid operation) => Path.Combine(workspace.Root, "updates", operation.ToString("N") + ".receipt");
    public PackageView RecoverDownload(Command intent)
    {
        var id = intent.Operation;
        var interrupted = new PackageView(id, null, "cancelled", "下载中断，未确认完整安装包。请重新检查更新。");
        try
        {
            var folder = Path.Combine(workspace.Root, "updates");
            Workspace.CheckPath(folder);
            var path = ReceiptPath(id);
            Workspace.CheckPath(path);
            if (intent.Enabled != true || intent.Instance == Guid.Empty || !File.Exists(path) || new FileInfo(path).Length > 4096 ||
                File.Exists(Path.Combine(folder, id.ToString("N") + ".download"))) return interrupted;
            var receipt = Workspace.Load<DownloadReceipt>(path);
            if (receipt.Operation != id || receipt.Preview != intent.Instance || receipt.Version is not { Length: > 0 and <= 64 } version ||
                version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-'))) return interrupted;
            var file = MirrorChyanUpdate.InstallerName(version);
            var url = MirrorChyanUpdate.InstallerUrl("v" + version, version);
            var beta = MirrorChyanUpdate.InstallerUrl("test-build", version);
            if (MirrorChyanUpdate.MatchInstaller(url, file) == null && MirrorChyanUpdate.MatchInstaller(beta, file) == null) return interrupted;
            var target = Path.Combine(folder, file);
            Workspace.CheckPath(target);
            using var stream = File.OpenRead(target);
            if (stream.Length != receipt.Length || !ScriptPackageService.IsWindowsExecutable(target) ||
                Convert.ToHexString(SHA256.HashData(stream)) != receipt.Digest) return interrupted;
            return new PackageView(id, null, "downloaded", $"已核对中断前保存的 updates/{file}，未自动安装。", version,
                UpdateService.CurrentVersion, Percent: 100);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            FailureLog.Write("workspace.update-recovery", error, id.ToString("N"), localOnly: true);
            return interrupted;
        }
    }
    public void ForgetDownload(Guid operation)
    {
        try
        {
            var path = ReceiptPath(operation);
            Workspace.CheckPath(Path.GetDirectoryName(path)!);
            Workspace.CheckPath(path);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { FailureLog.Write("workspace.update-receipt", error, operation.ToString("N"), localOnly: true); }
    }
    private async Task DownloadUpdateAsync(UpdatePreview preview, UpdateNetworkSettings network, PackageView basis, CancellationToken token)
    {
        var directory = Path.Combine(workspace.Root, "updates");
        Workspace.CheckPath(directory);
        Directory.CreateDirectory(directory);
        var file = MirrorChyanUpdate.InstallerName(preview.Version);
        var target = Path.Combine(directory, file);
        Workspace.CheckPath(target);
        var operation = basis.Operation.ToString("N");
        var part = Path.Combine(directory, operation + ".download");
        Workspace.CheckPath(part);
        var progress = basis with { Phase = "downloading", Version = preview.Version, Installed = UpdateService.CurrentVersion };
        async Task<bool> Fetch(string url, string source, CancellationToken ct, string? hash = null)
        {
            var attempt = progress with { Message = "正在下载应用更新 · " + source, Source = source };
            _view = attempt;
            var report = new ProgressSink(value => _view = attempt with { Percent = (int)Math.Clamp(value * 100, 0, 100) });
            var result = await UpdateService.DownloadAsync(url, part, network, report, ct,
                expectedSha256: hash, correlation: operation, readIdleTimeout: TimeSpan.FromSeconds(45));
            return result.Ok;
        }
        try
        {
            bool downloaded = false;
            if (MirrorChyanUpdate.ReadCdk() is { Length: > 0 } cdk)
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(TimeSpan.FromMinutes(5));
                try
                {
                    var (mirror, _) = await MirrorChyanUpdate.QueryAsync(network, config.UpdateChannel, cdk, budget.Token, operation);
                    if (mirror is { Url: { } url, Sha256: { } hash } && mirror.Version == preview.Version)
                        downloaded = await Fetch(url, "Mirror 酱", budget.Token, hash) && ScriptPackageService.IsWindowsExecutable(part);
                }
                catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
                { FailureLog.Write("workspace.update-mirror-timeout", correlation: operation, level: FailureLog.Level.Warning); }
            }
            token.ThrowIfCancellationRequested();
            if (!downloaded) downloaded = await Fetch(preview.Url, "GitHub", token);
            token.ThrowIfCancellationRequested();
            if (!downloaded || !ScriptPackageService.IsWindowsExecutable(part))
                throw new InvalidDataException("未取得可用的更新安装包。");
            config.CheckCurrent();
            if (config.Version != preview.Config) throw new InvalidOperationException("请重新检查更新。");
            Workspace.CheckPath(directory);
            Workspace.CheckPath(target);
            Workspace.CheckPath(part);
            await using (var staged = File.OpenRead(part))
            {
                var digest = Convert.ToHexString(await SHA256.HashDataAsync(staged, token));
                Workspace.Save(ReceiptPath(basis.Operation), new DownloadReceipt(basis.Operation, preview.Id, preview.Version, staged.Length, digest));
            }
            config.CheckCurrent();
            token.ThrowIfCancellationRequested();
            File.Move(part, target, overwrite: true);
            _view = progress with { Phase = "downloaded", Percent = 100,
                Message = $"安装包已保存到工作区 updates/{file}。请核对后退出全部工作区，再手动安装。" };
        }
        finally
        {
            if (File.Exists(part)) File.Delete(part);
        }
    }
    private sealed class ProgressSink(Action<double> update) : IProgress<double>
    {
        void IProgress<double>.Report(double value) => update(value);
    }
    public void Dispose()
    {
        _cancel?.Cancel();
        _worker?.GetAwaiter().GetResult();
        _cancel?.Dispose();
    }
}
