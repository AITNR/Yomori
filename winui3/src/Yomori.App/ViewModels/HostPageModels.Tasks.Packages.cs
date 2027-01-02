using System.IO;
using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private sealed record TaskPackagePreview(TaskBasis Basis, Guid Operation, string Project, string? Selected);
    private TaskPackagePreview? _taskPackagePreview;

    private async Task CheckPackageProjectAsync(TaskBasis basis, string project, CancellationToken ct)
    {
        _taskPackagePreview = null;
        var offset = 0;
        while (true)
        {
            var catalog = CheckTaskReply(await _session.QueryAsync(new("catalog", Name: project, Offset: offset), ct));
            if (basis != TaskCurrentBasis() || catalog.Position.Epoch != basis.Epoch || catalog.Catalog is not { Length: > 0 } items)
                throw new InvalidOperationException("后台目录未找到所选脚本，请刷新适配目录。");
            if (items.Any(item => item.Id == project)) return;
            if (!catalog.More) throw new InvalidOperationException("后台目录未找到所选脚本。");
            offset = checked(offset + items.Length);
        }
    }

    async Task<string?> ITaskPage.InspectPackageAsync(string project, Func<IReadOnlyList<string>, Task<string?>> confirm,
        CancellationToken ct)
    {
        var basis = TaskCheck(TaskCurrentBasis().Revision);
        await CheckPackageProjectAsync(basis, project, ct);
        var command = new Command("package-inspect", Guid.NewGuid(), basis.Revision, project, Enabled: true, Version: basis.Version);
        var result = await RunPackageAsync(basis, command, null, ct);
        ct.ThrowIfCancellationRequested();
        if (result.Phase != "installed-check") throw new InvalidOperationException(result.Message);
        if (result.Programs is not { Length: > 0 } programs)
            throw new InvalidOperationException("后台管理的目录中没有这个脚本的入口。请手动选择脚本目录。");

        var entries = await ReadPackageEntriesAsync(result, ct);
        ct.ThrowIfCancellationRequested();
        if (entries.Length != programs.Length || TaskCheck(basis.Revision) != basis) throw TaskConflict();
        var path = await confirm(Array.AsReadOnly(entries));
        if (path == null) return null;
        ct.ThrowIfCancellationRequested();
        if (!entries.Contains(path, StringComparer.Ordinal) || TaskCheck(basis.Revision) != basis) throw TaskConflict();
        var current = await ReadPackageEntriesAsync(result, ct);
        ct.ThrowIfCancellationRequested();
        if (TaskCheck(basis.Revision) != basis || !entries.SequenceEqual(current, StringComparer.Ordinal)) throw TaskConflict();
        return path;
    }

    async Task<PackageView> ITaskPage.ManagePackageAsync(string project, string? selected, PackageView? preview,
        IProgress<PackageView> progress, CancellationToken ct)
    {
        var basis = TaskCheck(TaskCurrentBasis().Revision);
        if (preview == null) await CheckPackageProjectAsync(basis, project, ct);
        else if (preview.Phase != "preview" || preview.Project != project || Current?.Package?.Operation != preview.Operation ||
            _taskPackagePreview != new TaskPackagePreview(basis, preview.Operation, project, selected)) throw TaskConflict();
        var command = new Command(preview == null ? "package-check" : "package-install", Guid.NewGuid(), basis.Revision,
            project, Enabled: true, Version: basis.Version, Instance: preview?.Operation ?? Guid.Empty,
            TaskEdit: selected == null ? null : new("installed-entry", Source: selected));
        var result = await RunPackageAsync(basis, command, progress, ct);
        if (result.Phase == "preview") _taskPackagePreview = new(basis, command.Operation, project, selected);
        return result;
    }

    private async Task<PackageView> RunPackageAsync(TaskBasis basis, Command command, IProgress<PackageView>? progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _taskPackagePreview = null;
        _session.SetDraft("tasks.package", true);
        try
        {
            var reply = CheckTaskReply(await _session.SendForEpochAsync(command, basis.Epoch));
            while (true)
            {
                if (basis != TaskCurrentBasis() || reply.Position.Epoch != basis.Epoch || Current?.Package is not { } p ||
                    p.Operation != command.Operation || p.Project != command.Target) throw TaskConflict();
                progress?.Report(p);
                if (p.Phase is not ("checking" or "downloading") && !_session.HasPending) return p;
                if (p.Phase == "uncertain") throw new InvalidOperationException(p.Message);
                await Task.Delay(400, ct);
                await _session.RefreshAsync();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.tasks.package-cancel.3a2928e1", handledRoute: true);
            if (Current?.Package is { Phase: "checking" or "downloading" } p && p.Operation == command.Operation)
                CheckTaskReply(await _session.SendForEpochAsync(new("package-cancel", Instance: command.Operation, Enabled: true), basis.Epoch));
            throw;
        }
        finally { _session.SetDraft("tasks.package", false); }
    }

    Task<string[]> ITaskPage.PackageEntriesAsync(PackageView package) => ReadPackageEntriesAsync(package, CancellationToken.None);

    private async Task<string[]> ReadPackageEntriesAsync(PackageView package, CancellationToken ct)
    {
        var basis = TaskCurrentBasis();
        if (Current?.Package?.Operation != package.Operation || package.Project == null ||
            Current?.Package?.Project != package.Project || Current?.Package?.Phase != package.Phase) throw TaskConflict();
        var reply = CheckTaskReply(await _session.QueryAsync(new("task-editor", Revision: basis.Revision, Target: "package",
            Instance: package.Operation, Version: basis.Version), ct));
        if (reply.Position.Epoch != basis.Epoch || basis != TaskCurrentBasis() || reply.Revision != basis.Revision ||
            Current?.Package?.Operation != package.Operation || Current?.Package?.Project != package.Project ||
            Current?.Package?.Phase != package.Phase || reply.TaskEditor is not { Offset: 0 } payload ||
            payload.Version != basis.Version || payload.Total != payload.Bytes?.Length || payload.Digest != TaskEditorWire.Digest(payload.Bytes))
            throw TaskConflict();
        var entries = TaskEditorWire.Unpack<string[]>(payload.Bytes);
        if (entries.Any(p => string.IsNullOrWhiteSpace(p) || !Path.IsPathFullyQualified(p)))
            throw new InvalidDataException("后台没有返回有效安装入口。");
        return entries;
    }
}
