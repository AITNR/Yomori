using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal enum TaskPolicyResult { Cancelled, Saved, Granted, Unknown }

internal interface ITaskPolicyPage
{
    Task<TaskPolicyResult> ReviewPolicyAsync(TaskPolicySelection selection,
        Func<TaskPolicyPreview, Task<TaskPolicyChoice?>> choose, Func<TaskPolicyChoice, TaskPolicyPreview, Task<bool>> confirm,
        Func<bool> currentPage, CancellationToken leave);
}

internal sealed partial class HostPageModels : ITaskPolicyPage
{
    async Task<TaskPolicyResult> ITaskPolicyPage.ReviewPolicyAsync(TaskPolicySelection selection,
        Func<TaskPolicyPreview, Task<TaskPolicyChoice?>> choose, Func<TaskPolicyChoice, TaskPolicyPreview, Task<bool>> confirm,
        Func<bool> currentPage, CancellationToken leave)
    {
        var basis = TaskCheck(selection.Revision);
        var doc = _taskDocument!;
        var interaction = _session.InteractionGeneration;
        using var review = CancellationTokenSource.CreateLinkedTokenSource(leave, _session.PermissionReview);
        var original = Current!;
        if (original.Tasks.SingleOrDefault(t => t.Id == selection.Id) is not { } task || task.Version != selection.Version ||
            doc.Library.SingleOrDefault(t => t.Id == task.Id) is not { Archived: false, Task: { IsScriptTask: true, IsLegacyMasTask: false } } saved ||
            saved.Version != task.Version || saved.Task.Name != task.Name || original.Profile?.Policy is not { } policy)
            throw TaskConflict();

        Snapshot Check()
        {
            if (review.IsCancellationRequested || _session.InteractionGeneration != interaction || !currentPage() ||
                !ReferenceEquals(doc, _taskDocument) || TaskCheck(selection.Revision) != basis ||
                Current is not { Unresolved: null, Profile.Policy: { Pending: 0 } live } view ||
                live.HostPid != policy.HostPid || live.Started != policy.Started ||
                view.Tasks.SingleOrDefault(t => t.Id == task.Id) is not { } row ||
                (row with { Children = null }) != (task with { Children = null }) ||
                !(row.Children ?? []).SequenceEqual(task.Children ?? [])) throw TaskConflict();
            return view;
        }

        async Task<Reply> ReadAsync(Command request)
        {
            Check();
            var reply = CheckTaskReply(await _session.SendForEpochAsync(request, basis.Epoch, review.Token));
            if (reply.Position.Epoch != basis.Epoch) throw TaskConflict();
            Check();
            return reply;
        }

        async Task<TaskPolicyBinding?> BindAsync()
        {
            if (selection.Channel is not { } channel) return null;
            var read = await ReadAsync(new("read-task-paths", Target: task.Id, Channel: channel,
                Revision: basis.Revision, Version: basis.Version));
            return TaskPolicyFlow.Bind(Check(), task, selection, read.Paths ?? throw TaskConflict());
        }

        async Task<string[]> ProgramsAsync()
        {
            var programs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var offset = 0; ; offset = checked(offset + Protocol.PageSize))
            {
                var page = await ReadAsync(new("scripts", Offset: offset));
                if (page.Scripts is not { } rows || rows.Length > Protocol.PageSize || page.More && rows.Length != Protocol.PageSize)
                    throw TaskConflict();
                foreach (var name in rows)
                    if (TaskPolicyFlow.ProgramName(name) && !programs.Add(name)) throw TaskConflict();
                if (!page.More) return programs.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            }
        }

        Check();
        await _session.RefreshAsync(review.Token);
        Check();
        var binding = await BindAsync();
        string[] programs = selection.Action is TaskPolicyAction.Wait or TaskPolicyAction.Game ? await ProgramsAsync() : [];
        var preview = new TaskPolicyPreview(binding?.Script ?? task.Executable ?? "", binding?.Destination,
            programs.Where(p => !string.Equals(p, binding?.Script, StringComparison.OrdinalIgnoreCase)).ToArray());
        var choice = await choose(preview);
        if (choice == null) return TaskPolicyResult.Cancelled;
        Check();
        var command = TaskPolicyFlow.Build(task, selection, basis.Version, choice, binding, programs);
        if (command.Method is "wait-mode" or "task-picture" && Applied(saved.Task, command))
            return TaskPolicyResult.Cancelled;
        if (!await confirm(choice, preview)) return TaskPolicyResult.Cancelled;
        Check();
        await _session.RefreshAsync(review.Token);
        Check();
        if (command.Method == "task-game" || choice.Mode == "process_name")
        {
            if (command.Executable is not { } target || !(await ProgramsAsync()).Contains(target, StringComparer.Ordinal)) throw TaskConflict();
        }
        if (await BindAsync() != binding) throw TaskConflict();
        Check();
        // TaskWriteAsync sends once via the operation journal and reads the authoritative task document.
        // A second channel may authorize the same saved settings without changing the revision.
        var unchanged = command.Method switch
        {
            "task-game" => saved.Task.UsesScriptExitCleanup && saved.Task.GameProcess == command.Executable,
            "task-stall" => task.PictureEnabled && task.PictureForceStop && task.PictureSeconds == command.Seconds,
            _ => false
        };
        try
        {
            var reply = await TaskWriteAsync(basis, command);
            if (reply.ObjectId != task.Id || reply.Revision != basis.Revision + (unchanged ? 0 : 1) ||
                _taskDocument?.Library.SingleOrDefault(t => t.Id == task.Id) is not { Archived: false } item ||
                item.Version != task.Version + (unchanged ? 0 : 1) || !Applied(item.Task, command) ||
                _session.InteractionGeneration != interaction || review.IsCancellationRequested) return TaskPolicyResult.Unknown;
            if (binding == null) return TaskPolicyResult.Saved;
            var paths = await _session.SendForEpochAsync(new("read-task-paths", Target: task.Id, Channel: selection.Channel,
                Revision: reply.Revision.Value, Version: basis.Version), basis.Epoch, review.Token);
            if (paths.Error != null || paths.Position.Epoch != basis.Epoch || paths.Paths == null ||
                Current is not { } after || after.Position.Epoch != basis.Epoch || after.Revision != reply.Revision ||
                after.Profile?.Version != basis.Version || _session.InteractionGeneration != interaction || review.IsCancellationRequested ||
                after.Tasks.SingleOrDefault(t => t.Id == task.Id) is not { } updated || updated.Version != item.Version ||
                TaskPolicyFlow.Bind(after, updated, selection, paths.Paths) != binding) return TaskPolicyResult.Unknown;
            return TaskPolicyResult.Granted;
        }
        catch (Exception error)
        {
            if (!review.IsCancellationRequested && error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true } &&
                TaskOnline && _session.InteractionGeneration == interaction && Current?.Position.Epoch == basis.Epoch)
                FailureLog.Write("tasks.review-policy", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return TaskPolicyResult.Unknown;
        }
    }

    private static bool Applied(Yomori.Models.TaskConfig task, Command command) => command.Method switch
    {
        "task-stall" => task.PreviewStallEnabled && task.PreviewStallForceStop && task.PreviewStallSeconds == command.Seconds,
        "task-game" => task.UsesScriptExitCleanup && task.GameProcess == command.Executable,
        "remove-watchdog" => !task.EnableWatchdog,
        "task-picture" => !task.PreviewStallForceStop && task.PreviewStallEnabled == command.Enabled &&
            (command.Enabled != true || task.PreviewStallSeconds == command.Seconds),
        "wait-mode" or "wait-keep-game" or "replace-monitor" or "replace-monitor-keep" =>
            task.WaitMode == command.Name && task.WaitProcessName == (command.Executable ?? "") &&
            task.ProcessKeywords.Count == 0 && task.WindowKeywords.Count == 0 && task.WindowProcessKeyword == null &&
            (command.Method is not ("wait-keep-game" or "replace-monitor-keep") || !task.CloseGameOnScriptExit),
        _ => false
    };
}
