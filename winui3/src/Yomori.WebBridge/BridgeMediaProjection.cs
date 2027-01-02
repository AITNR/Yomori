using Yomori.Lan;
using Yomori.Transport;

namespace Yomori.WebBridge;

// Attach only request availability to already-authorized replies. No Host commands, window
// inspection or signaling bindings. The desktop still decides every individual request.
internal sealed class BridgeMediaProjection(LanEndpointOptions endpoint, IPairingSessionStore sessions,
    LanObservationApproval observations, LanInputApproval inputs, Func<bool> observationReady, Func<bool> inputReady)
{
    internal BridgeResponse Project(BridgeRequest request, BridgeResponse response)
    {
        // Only this projection can populate the optional field, never a read or task result.
        if (response.Media != null) response = response with { Media = null };
        if ((request.Method, response.Status) is not (("status", "paired") or ("snapshot" or "changes", "ok")) ||
            request.Id != response.Id || request.Token == null || request.TaskInput != null || request.Operation != Guid.Empty ||
            request.Epoch != Guid.Empty && request.Epoch != endpoint.Epoch ||
            response.Grant is not { } grant || grant.Workspace != endpoint.Workspace ||
            !grant.Channels.Any(ObservationWire.Channel) || !observationReady() || !observations.Available)
            return response;

        // Use only the two fixed local status operations. Never relay an operation, a review
        // or a target supplied by Web, and never serialize the desktop's review metadata.
        var observation = observations.Handle(new("observation-status"));
        if (observation is not { Accepted: true, Status.Enabled: true } ||
            observation.Status.Phase is not (LanObservationPhase.Idle or LanObservationPhase.Pending or LanObservationPhase.Approved))
            return response;
        var review = observation.Status.Review;
        if (review != null && (review.DeviceId != grant.DeviceId || review.Workspace != endpoint.Workspace ||
            review.Epoch != endpoint.Epoch || !ObservationWire.Channel(review.Channel) ||
            !grant.Channels.Contains(review.Channel, StringComparer.Ordinal))) return response;

        var input = inputReady() && inputs.Available && InputEnabled(review);
        // The channel list and device must still belong to this very cookie after both reads.
        if (sessions.Authorize(request.Token) is not { } current || !current.Revoked.CanBeCanceled || current.Revoked.IsCancellationRequested ||
            current.Workspace != grant.Workspace || current.DeviceId != grant.DeviceId || current.ExpiresAt != grant.ExpiresAt ||
            !current.Channels.SequenceEqual(grant.Channels, StringComparer.Ordinal))
            return new(request.Id, "unauthorized");
        return response with { Media = new(endpoint.Epoch, current.DeviceId, review?.Channel, input) };
    }

    private bool InputEnabled(LanObservationReview? observation)
    {
        var input = inputs.Handle(new("input-status"));
        if (input is not { Accepted: true, Status.Enabled: true }) return false;
        if (input.Status.Phase == LanInputPhase.Idle) return true;
        // A normal stop still needs the original connection to deliver its release receipt.
        // Disabled, unverified and mismatched owners never qualify, even during teardown.
        return input.Status.Phase is LanInputPhase.Pending or LanInputPhase.Approved or LanInputPhase.Stopping &&
            input.Status.Review is { } review && observation != null && review.DeviceId == observation.DeviceId &&
            review.Workspace == observation.Workspace && review.Epoch == observation.Epoch &&
            review.ConnectionId == observation.ConnectionId && review.Channel == observation.Channel &&
            review.TargetGeneration == observation.TargetGeneration;
    }
}
