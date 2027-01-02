using Yomori.Lan;
using Yomori.Transport;

namespace Yomori.WebBridge;

// Owned by a single observation pipe loop. There is no queue of gestures. Only the
// authenticated W4 owner can supply a prompt, consume a frame or stop this operation.
internal sealed class ObservationInputFlow(WebInputSession input, WebObservationSession.Connection owner, Guid binding)
{
    private Task<(Guid? Operation, bool Released)>? _decision;
    private Task<bool>? _receipt, _released;
    private Guid _operation;
    private long _request, _step;
    private bool _cancelled, _frozen;

    // A terminal action can complete the lease synchronously before SendAsync returns.
    // Always publish its receipt before the corresponding release notification.
    internal Task? Notification => (Task?)_decision ?? _receipt ?? _released;

    internal bool Accept(ObservationMessage command)
    {
        if (!command.InputCommand || owner.Invalidated || command.Binding != binding) return false;
        switch (command.Type)
        {
            case "inputRequest" when Notification == null && !_frozen && owner.ApprovedPrompt is { } original:
                var mode = command.Value switch
                {
                    "left" => WebInputMode.Left, "right" => WebInputMode.Right,
                    "key" => WebInputMode.Key, "relative" => WebInputMode.Relative,
                    _ => throw new InvalidDataException()
                };
                _request = command.Sequence;
                _step = 0;
                _operation = default;
                _cancelled = false;
                _decision = input.RequestWithResultAsync(owner, original, command.Timestamp!.Value,
                    new(mode, command.Key!.Value, command.Shift!.Value));
                return true;
            case "inputAction" when !_cancelled && _decision == null && _receipt == null && _released != null &&
                command.Operation == _operation && command.Step == _step + 1:
                var action = command.Value switch
                {
                    "tap" => WebInputAction.Tap, "begin" => WebInputAction.Begin,
                    "update" => WebInputAction.Update, "end" => WebInputAction.End,
                    "relative" => WebInputAction.Relative, _ => throw new InvalidDataException()
                };
                _receipt = input.SendAsync(owner, _operation, ++_step, command.Timestamp!.Value,
                    action, command.X!.Value, command.Y!.Value);
                return true;
            case "inputStop" when _request != 0:
                // A browser cancellation can cross an already published local stop. Only
                // acknowledge that late command, never manufacture a second terminal event.
                if (Notification == null || _cancelled) return true;
                _cancelled = true;
                // Stop invalidates the owner now. The attempt itself supplies the final
                // disposition, including a refusal that never acquired any reservation.
                _ = input.StopAsync(owner);
                return true;
            default: return false;
        }
    }

    internal async Task<ObservationMessage> TakeAsync()
    {
        if (_decision != null)
        {
            var (approved, releasedBeforeApproval) = await _decision.ConfigureAwait(false);
            _decision = null;
            if (approved is { } operation)
            {
                _operation = operation;
                _released = input.WhenStoppedAsync(owner, operation);
                if (!_cancelled && !_released.IsCompleted)
                    return new(binding, _request, "inputApproved", Operation: operation);
            }
            else _released = Task.FromResult(releasedBeforeApproval);
            return new(binding, _request, "inputDenied");
        }
        if (_receipt != null)
        {
            var ok = await _receipt.ConfigureAwait(false);
            _receipt = null;
            if (!ok && !_released!.IsCompleted) _ = input.StopAsync(owner);
            return new(binding, _request, "inputResult", Operation: _operation, Step: _step, Ok: ok);
        }
        var released = await _released!.ConfigureAwait(false);
        _released = null;
        _frozen = !released;
        return new(binding, _request, "inputStopped", Released: released);
    }

    internal async Task CloseAsync()
    {
        if (Notification == null) return;
        await input.StopAsync(owner).ConfigureAwait(false);
        if (_decision != null) await _decision.ConfigureAwait(false);
        if (_receipt != null) await _receipt.ConfigureAwait(false);
    }
}
