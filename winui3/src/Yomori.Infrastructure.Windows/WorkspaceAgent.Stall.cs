using System.Globalization;
using System.Text.Json;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgent
{
    // A graphics tick may offer evidence. Only the agent adapter can confirm the live attempt
    // and submit a single request. Do not retain the host lock while awaiting network I/O.
    public void CheckStall(PictureTask task, GraphicsSession session)
    {
        if (task.Guard is not { Sent: false } guard || task.Stop.IsCancellationRequested ||
            task.Observation != session.Observation || session.Target.Channel != Channel || session.Target.Mode != "embedded" ||
            !string.Equals(session.Target.User, _target.Account, StringComparison.OrdinalIgnoreCase)) return;
        var binding = task.Binding;
        var evidence = session.CurrentEvidence();
        if (binding == null && Environment.TickCount64 < Interlocked.Read(ref task.NextProbe)) return;
        if (binding != null && evidence?.Task != binding.Token) return;
        if (Interlocked.CompareExchange(ref task.Querying, 1, 0) != 0) return;
        _ = VerifyAsync();

        bool Current()
        {
            if (task.Stop.IsCancellationRequested || _closed.IsCancellationRequested || !session.LiveObservation(task.Observation) ||
                ConflictingTarget || !ReferenceEquals(CurrentPictureTask(task.Batch), task)) return false;
            var (_, status) = _server.ReadConditionalResult(task.Generation, task.Command);
            return status != null && PictureTaskStatus.Matches(status, task.Command, task.Generation, task.Total,
                task.Index, task.Name, _target.Account, Environment.MachineName) &&
                DateTimeOffset.TryParse(status.UpdatedAt, out var time) && (DateTimeOffset.UtcNow - time).Duration() <= TimeSpan.FromSeconds(5) &&
                (binding == null || session.CurrentEvidence() == evidence);
        }
        async Task VerifyAsync()
        {
            try
            {
                if (!Current()) return;
                if (binding == null)
                {
                    Interlocked.Exchange(ref task.NextProbe, Environment.TickCount64 + 1000);
                    var frame = await _server.CallMcpAsync(task.Generation, new() { Op = "task_stall_target", Key = task.Command,
                        Text = task.Index.ToString(CultureInfo.InvariantCulture) }, TimeSpan.FromSeconds(3), task.Stop, Current).ConfigureAwait(false);
                    if (Current()) task.Binding = guard.Bind(frame, Environment.TickCount64);
                    return;
                }
                if (evidence == null) return;
                var outcome = await guard.ConfirmAsync(binding, evidence, () => Environment.TickCount64, Current,
                    () => _server.CallMcpAsync(task.Generation, new() { Op = "task_stall_confirm", Key = task.Command,
                        Text = JsonSerializer.Serialize(new { index = task.Index, attemptId = binding.Attempt }) },
                        TimeSpan.FromSeconds(3), task.Stop, Current),
                    (request, valid) => _server.RequestTaskStallAsync(task.Generation, request, task.Stop, valid)).ConfigureAwait(false);
                if (outcome == "invalid_attempt") task.Binding = null;
                if (outcome == "unknown")
                {
                    Interlocked.Exchange(ref _stallUncertain, 1);
                    FailureLog.Write("workspace.stall-unknown", correlation: task.Command, localOnly: true);
                }
            }
            catch (OperationCanceledException) when (task.Stop.IsCancellationRequested || _closed.IsCancellationRequested) { }
            catch (Exception error) { FailureLog.Write("workspace.stall", code: error.HResult, correlation: task.Command, localOnly: true); }
            finally { Volatile.Write(ref task.Querying, 0); }
        }
    }
}
