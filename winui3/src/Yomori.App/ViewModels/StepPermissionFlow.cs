using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal enum StepPermissionResult { Cancelled, Stale, Denied, NoQueues, NoArguments, Unknown, Granted, Revoked }
internal sealed record StepUse(string Rule, int Slot, string? Time, int Position, bool Enabled);
internal sealed record StepQueue(string Channel, string Label, StepUse[] Uses);
internal sealed record StepOption(string? Child, string Label);
internal sealed record StepChoice(StepQueue Queue, StepOption Step);
// The UI receives neither argument text nor the replay ticket.
internal sealed record StepPreview(string Program, bool Approved, string? ReplaySummary);

internal static class StepPermissionFlow
{
    internal static async Task<StepPermissionResult> ReviewAsync(
        Snapshot basis, TaskInfo task, StepChoice choice, string? savedArguments, bool programOverridden,
        Func<Snapshot?> current, Func<Command, Task<Reply>> exchange, Func<StepPreview, Task<bool>> confirm,
        Func<long>? clock = null, CancellationToken reviewToken = default)
    {
        var sent = false;
        try
        {
            var channel = choice.Queue.Channel;
            var childId = choice.Step.Child;
            var child = childId == null ? null : task.Children?.SingleOrDefault(s => s.Id == childId);
            var replay = child?.Kind == "gui_click";
            if (string.IsNullOrWhiteSpace(task.Id) || choice.Queue.Uses.Length == 0 ||
                childId != null && (string.IsNullOrWhiteSpace(childId) || child is not { Enabled: true, Kind: "script" or "gui_click" }) ||
                replay && child!.Locator is not ("annotated" or "template" or "uia") ||
                basis.Profile?.Policy is not { } policy || basis.Position.Epoch == Guid.Empty ||
                string.IsNullOrWhiteSpace(basis.Profile.Version)) return StepPermissionResult.Stale;

            var remote = channel.Length != 0;
            var endpoint = remote ? basis.Profile.Channels.SingleOrDefault(c => c.Id == channel) : null;
            var agent = remote ? basis.Agents?.SingleOrDefault(a => a.Channel == channel) : null;
            if (remote && endpoint == null) return StepPermissionResult.Stale;
            var runnable = !policy.WizardPending && (remote ? policy.AgentEnabled && endpoint!.Enabled :
                basis.CanRunLocal && basis.Profile.Local);
            if (replay && (!runnable || (remote ? !policy.AgentReplay || endpoint!.InputLocked ||
                    agent is not { Online: true, Readiness: "ready" } || task.WaitMode != "direct_process" ||
                    task.Children!.Count(s => s.Enabled) != 1 : !policy.Replay))) return StepPermissionResult.Denied;

            bool StillCurrent()
            {
                if (current() is not { Active: null, Maintenance: false, Unresolved: null, Profile.Policy: { Pending: 0 } live } view ||
                    view.Position.Epoch != basis.Position.Epoch || view.Revision != basis.Revision ||
                    view.Profile.Version != basis.Profile.Version || view.CanRunLocal != basis.CanRunLocal ||
                    view.Profile.Local != basis.Profile.Local || live.HostPid != policy.HostPid || live.Started != policy.Started ||
                    live.WizardPending != policy.WizardPending || live.AgentEnabled != policy.AgentEnabled ||
                    live.Replay != policy.Replay || live.AgentReplay != policy.AgentReplay ||
                    remote && (view.Profile.Channels.SingleOrDefault(c => c.Id == channel) != endpoint ||
                        view.Agents?.SingleOrDefault(a => a.Channel == channel) != agent)) return false;
                var parent = view.Tasks.SingleOrDefault(t => t.Id == task.Id);
                return parent != null && parent.Version == task.Version && parent.Name == task.Name &&
                    parent.Enabled == task.Enabled && parent.WaitMode == task.WaitMode && parent.Executable == task.Executable &&
                    (parent.Children ?? []).SequenceEqual(task.Children ?? []);
            }

            var request = new Command(replay ? "preview-replay" : "read-arguments", Revision: basis.Revision,
                Target: task.Id, Child: childId, Channel: channel, Version: basis.Profile.Version);
            if (!StillCurrent()) return StepPermissionResult.Stale;
            clock ??= () => Environment.TickCount64;
            var started = clock();
            var read = await exchange(request);
            if (!StillCurrent() || read.Position.Epoch != basis.Position.Epoch) return StepPermissionResult.Stale;
            if (read.Error != null || read.Arguments is not { } offer || string.IsNullOrWhiteSpace(offer.Program))
                return StepPermissionResult.Denied;
            if (child is { Kind: "script" } ? offer.Program != child.Executable :
                !programOverridden && offer.Program != task.Executable) return StepPermissionResult.Stale;

            string? summary = null;
            if (replay)
            {
                if (offer.Confirmation is not Guid ticket || ticket == Guid.Empty ||
                    !ValidReplay(offer.Text, channel, child!.Executable)) return StepPermissionResult.Stale;
                summary = offer.Text;
            }
            else
            {
                if (offer.Confirmation != null || offer.Text != savedArguments) return StepPermissionResult.Stale;
                if (string.IsNullOrWhiteSpace(offer.Text)) return StepPermissionResult.NoArguments;
                if (!offer.Approved && !runnable) return StepPermissionResult.Denied;
            }
            if (!await confirm(new(offer.Program, offer.Approved, summary))) return StepPermissionResult.Cancelled;
            if (!StillCurrent() || replay && clock() - started >= 60_000) return StepPermissionResult.Stale;

            var enable = !offer.Approved;
            var change = replay
                ? request with { Method = "grant-replay", Enabled = enable, Instance = offer.Confirmation!.Value }
                : request with { Method = "grant-arguments", Enabled = enable, Name = offer.Text, Executable = offer.Program };
            sent = true;
            var reply = await exchange(change);
            if (!StillCurrent() || reply.Position.Epoch != basis.Position.Epoch || reply.Error?.MayHaveApplied == true)
                return StepPermissionResult.Unknown;
            if (reply.Error != null) return StepPermissionResult.Denied;
            // Host returns an empty program and summary for replay revocation.
            if (reply.Arguments is not { Confirmation: null } receipt || receipt.Approved != enable ||
                (replay && !enable ? receipt.Program != "" || receipt.Text != "" :
                    receipt.Program != offer.Program || receipt.Text != offer.Text)) return StepPermissionResult.Unknown;
            return enable ? StepPermissionResult.Granted : StepPermissionResult.Revoked;
        }
        catch (Exception error)
        {
            if (sent && !reviewToken.IsCancellationRequested && error is not OperationCanceledException)
                FailureLog.Write("step-permission.unconfirmed", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            // Transport exceptions must not reach the generic task-page failure log.
            return sent ? StepPermissionResult.Unknown : StepPermissionResult.Stale;
        }
    }

    private static bool ValidReplay(string text, string channel, string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl) ||
            !text.StartsWith((channel.Length == 0 ? "本机" : channel) + " · ", StringComparison.Ordinal)) return false;
        var parts = text.Split(" · ");
        return parts.Length >= 4 && parts[^1].Length == 12 && parts[^1].All(Uri.IsHexDigit) &&
            parts[^2].EndsWith(" 步", StringComparison.Ordinal) && int.TryParse(parts[^2][..^2], out var count) &&
            count is >= 1 and <= 100 && text.EndsWith($" · {file} · {parts[^2]} · {parts[^1]}", StringComparison.Ordinal);
    }
}
