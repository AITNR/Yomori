using System.Diagnostics;
using Yomori.Lan;
using Yomori.Web;

// Test-only decoration of the real Web observation service. The wrapper stays in the
// isolated Web process. The paired harness sends each stamp once, in order. Only report
// local receive and completion ticks of that exact call on a live pipe to the test Bridge.
// No stamp or absolute tick is sent to the browser or archived.
internal static class PairedPipeDiagnostics
{
    private static int _calls;
    private sealed record Completion(uint Stamp, long ReceivedAt, long At);
    private static Completion? _lastCompleted;

    internal static object Snapshot(uint stamp)
    {
        var last = Volatile.Read(ref _lastCompleted);
        if (last?.Stamp != stamp) last = null;
        return new
        {
            pipeAcknowledgeCalls = Volatile.Read(ref _calls),
            receivedAt = last?.ReceivedAt ?? 0,
            completedAt = last?.At ?? 0
        };
    }

    internal static IObservationService Wrap(IObservationService service) => new Service(service);

    private sealed class Service(IObservationService inner) : IObservationService
    {
        public async ValueTask<IObservationConnection?> BindAsync(string cookie, Guid connectionId,
            System.Net.IPAddress peerAddress, CancellationToken disconnected)
        {
            var connection = await inner.BindAsync(cookie, connectionId, peerAddress, disconnected).ConfigureAwait(false);
            return connection == null ? null : new Connection(connection);
        }
    }

    private sealed class Connection(IObservationConnection inner) : IObservationConnection
    {
        public DeviceGrant Grant => inner.Grant;
        public CancellationToken Stopped => inner.Stopped;
        public IObservationInput? Input => inner.Input;
        public Task<string?> RequestOfferAsync(string channelId, CancellationToken ct) => inner.RequestOfferAsync(channelId, ct);
        public Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken ct) => inner.AcceptAnswerAsync(answerSdp, ct);
        public Task<bool> PrepareMaskedAnswerAsync(string answerSdp, CancellationToken ct) => inner.PrepareMaskedAnswerAsync(answerSdp, ct);
        public Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken ct) => inner.ConfirmMaskedPortAsync(port, ct);
        public Task<bool> HeartbeatAsync(CancellationToken ct) => inner.HeartbeatAsync(ct);

        public async Task AcknowledgeAsync(uint rtpTimestamp, long receivedAt, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            await inner.AcknowledgeAsync(rtpTimestamp, receivedAt, ct).ConfigureAwait(false);
            if (!Stopped.IsCancellationRequested && !ct.IsCancellationRequested)
                Volatile.Write(ref _lastCompleted, new Completion(rtpTimestamp, receivedAt, Stopwatch.GetTimestamp()));
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
