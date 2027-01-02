using Yomori.Contracts;
using Yomori.Models;

namespace Yomori.ViewModels;

internal sealed record StepSelection(string TaskId, long Version, long Revision);

internal interface IStepPermissionPage
{
    Task<StepPermissionResult> ReviewStepAsync(StepSelection selection,
        Func<StepQueue[], StepOption[], Task<StepChoice?>> choose,
        Func<StepChoice, StepPreview, Task<bool>> confirm, Func<bool> onPage, CancellationToken leave);
}

internal sealed partial class HostPageModels : IStepPermissionPage
{
    async Task<StepPermissionResult> IStepPermissionPage.ReviewStepAsync(StepSelection selection,
        Func<StepQueue[], StepOption[], Task<StepChoice?>> choose,
        Func<StepChoice, StepPreview, Task<bool>> confirm, Func<bool> onPage, CancellationToken leave)
    {
        var interaction = _session.InteractionGeneration;
        using var review = CancellationTokenSource.CreateLinkedTokenSource(leave, _session.PermissionReview);
        var doc = _taskDocument;
        var id = selection.TaskId;
        Snapshot? ReadCurrent() => !review.IsCancellationRequested && interaction == _session.InteractionGeneration &&
            onPage() && TaskEditable && ReferenceEquals(doc, _taskDocument) &&
            selection.Revision == doc?.Revision ? Current : null;

        if (doc == null || string.IsNullOrWhiteSpace(id) || ReadCurrent() is not { } basis ||
            doc.Library.SingleOrDefault(t => t.Id == id) is not { Archived: false, Task: { IsScriptTask: true, IsLegacyMasTask: false } } saved ||
            basis.Tasks.SingleOrDefault(t => t.Id == id) is not { } task || task.Version != saved.Version ||
            selection.Version != saved.Version || basis.Revision != selection.Revision || task.Name != saved.Task.Name)
            return StepPermissionResult.Stale;

        var queues = StepQueues(doc, id);
        if (queues.Length == 0) return StepPermissionResult.NoQueues;
        var steps = new List<StepOption> { new(null, "主任务 · 启动参数") };
        var index = 0;
        foreach (var sub in saved.Task.Subtasks)
        {
            ++index;
            if (!sub.Enabled || string.IsNullOrWhiteSpace(sub.Id)) continue;
            var type = sub.Kind switch
            {
                SubtaskConfig.ScriptKind => "启动参数",
                SubtaskConfig.GuiClickKind => sub.Locator switch
                {
                    "annotated" => "坐标标注回放", "template" => "模板回放", "uia" => "UIA 控件回放", _ => null
                },
                _ => null
            };
            if (type != null) steps.Add(new(sub.Id, $"第 {index} 步 · {sub.Name} · {type} · 延时 {sub.DelaySeconds} 秒"));
        }
        var choice = await choose(queues, steps.ToArray());
        if (choice == null) return StepPermissionResult.Cancelled;
        if (ReadCurrent() == null || !queues.Any(q => ReferenceEquals(q, choice.Queue)) ||
            !steps.Any(s => ReferenceEquals(s, choice.Step))) return StepPermissionResult.Stale;

        // Bind to the saved task, never the default editor environment or a list index.
        var channel = choice.Queue.Channel;
        var subId = choice.Step.Child;
        var child = subId == null ? null : saved.Task.Subtasks.Single(s => s.Id == subId);
        if (child != null && (task.Children?.SingleOrDefault(c => c.Id == subId) is not { Enabled: true } details ||
            details.Kind != child.Kind || details.Name != child.Name || details.DelaySeconds != child.DelaySeconds ||
            child.Kind == SubtaskConfig.GuiClickKind && details.Locator != child.Locator)) return StepPermissionResult.Stale;
        var binding = doc.Bindings.SingleOrDefault(b => string.Equals(b.TaskId, id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(b.ChannelId, channel, StringComparison.OrdinalIgnoreCase));
        if (binding != null && (binding.WorkingDirectory != null || binding.TargetKey != TaskChannelTarget(channel)))
            return StepPermissionResult.Stale;
        var arguments = child == null ? (saved.Task.UseArgs ? saved.Task.Args : "") : child.Args;
        Task<Reply> Exchange(Command request) => request.Method == "read-arguments"
            ? _session.QueryAsync(request, review.Token)
            : _session.SendForEpochAsync(request, basis.Position.Epoch, review.Token);
        return await StepPermissionFlow.ReviewAsync(basis, task, choice, arguments, binding?.ScriptPath != null,
            ReadCurrent, Exchange, preview => confirm(choice, preview), reviewToken: review.Token);
    }

    private StepQueue[] StepQueues(CalendarDocument doc, string id)
    {
        var references = new Dictionary<string, List<StepUse>>(StringComparer.Ordinal);
        void Collect(string key, List<CalendarSlot> slots)
        {
            for (int i = 0; i < slots.Count; ++i)
                foreach (var queue in slots[i].Queues)
                    for (int j = 0; j < queue.Entries.Count; ++j)
                    {
                        var entry = queue.Entries[j];
                        if (entry.TaskId != id) continue;
                        if (!references.TryGetValue(queue.ChannelId, out var uses)) references[queue.ChannelId] = uses = [];
                        uses.Add(new(key, i + 1, slots[i].Time, j + 1, queue.Enabled && entry.Enabled));
                    }
        }
        Collect("daily", doc.Daily);
        foreach (var (key, slots) in doc.Week) Collect("w" + key, slots);
        foreach (var (key, slots) in doc.Days) Collect(key, slots);
        return references.Select(pair => new StepQueue(pair.Key,
            pair.Key.Length == 0 ? "本机" : $"{TaskChannelName(pair.Key)} · {pair.Key}", pair.Value.ToArray())).ToArray();
    }
}
