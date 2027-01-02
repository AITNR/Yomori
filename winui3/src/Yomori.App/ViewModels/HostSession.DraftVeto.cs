using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostSession
{
    // The first proof may be live at the Host before Current is published. Register the
    // verified source under the same lock as SetDraft and connection publication.
    private Snapshot? _countdownBasis;
    private long _countdownConnection;

    private Snapshot ObserveCountdowns(Snapshot view)
    {
        lock (_emergencySync)
        {
            // PublishConnection advances once on first attachment, reconnect or epoch change.
            _countdownConnection = _connection + (!Connected || Current?.Position.Epoch != view.Position.Epoch ? 1 : 0);
            view = _shutdown.Observe(view, _countdownConnection);
            view = _autoExit.Observe(view, _countdownConnection);
            _countdownBasis = view;
            return view;
        }
    }

    // Called with _emergencySync held. Never wait for the poll gate, a proof or the other veto.
    private void ProtectNewDraft()
    {
        if (_lifetime.IsCancellationRequested || _countdownBasis is not { } view) return;
        _shutdown.BeginVeto(this, view, _countdownConnection);
        _autoExit.BeginVeto(this, view, _countdownConnection);
    }

    private State PublishCountdowns(State next)
    {
        next = _autoExit.Merge(_shutdown.Merge(next, _connection), _connection);
        _countdownBasis = next.Online ? next.View : null;
        _countdownConnection = _connection;
        return next;
    }

    private void NotifyVeto() => _post(() => { if (Connected) Changed?.Invoke(); });

    private sealed partial class Countdown
    {
        private sealed class Veto(Snapshot basis, long connection, string batch)
        {
            internal readonly long Connection = connection;
            internal readonly string Batch = batch;
            internal readonly Cursor Position = basis.Position;
            private readonly int? _pid = basis.Profile?.Policy?.HostPid;
            private readonly DateTimeOffset? _started = basis.Profile?.Policy?.Started;
            internal bool? Accepted;

            internal bool Matches(Snapshot view, string? target) => target == Batch &&
                view.Position.Epoch == Position.Epoch && view.Position.Sequence >= Position.Sequence &&
                view.Profile?.Policy is { } current && _pid == current.HostPid && _started == current.Started;
        }

        private Veto? _veto;

        internal Snapshot Observe(Snapshot view, long connection)
        {
            lock (_sync)
            {
                _freshForRetry = _veto is not { Accepted: null };
                if (_veto is not { } veto) return view;
                var batch = Batch(view);
                if (veto.Connection != connection || !veto.Matches(view, batch))
                {
                    if (batch == null && veto.Connection == connection && veto.Matches(view, veto.Batch) && veto.Accepted != true)
                        veto.Accepted = false; // No plan is not proof that Windows did not receive it.
                    else _veto = null;
                }
                else if (veto.Accepted == true) return Remove(view);
                return view;
            }
        }

        internal void BeginVeto(HostSession session, Snapshot view, long connection)
        {
            var batch = Batch(view);
            if (string.IsNullOrWhiteSpace(batch)) return;
            lock (_sync)
            {
                // A clean snapshot can prove idle again after a lost receipt. A later
                // first edit must still be able to veto that newly observed plan.
                if (_target == (view.Position.Epoch, batch) && (!_freshForRetry || !Due(view))) return;
                Reserve(view.Position.Epoch, batch);
                var veto = new Veto(view, connection, batch);
                _veto = veto;
                _ = Task.Run(() => SendVetoAsync(session, veto));
            }
        }

        // Lock order is always _emergencySync then _sync. No lock spans pipe I/O.
        private bool CurrentVeto(HostSession session, Veto veto) => !session._lifetime.IsCancellationRequested &&
            _veto == veto && veto.Accepted == null && session._countdownConnection == veto.Connection &&
            session._countdownBasis is { } live && veto.Matches(live, Batch(live));

        private async Task SendVetoAsync(HostSession session, Veto veto)
        {
            bool accepted = false;
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(session._lifetime.Token);
                wait.CancelAfter(TimeSpan.FromMilliseconds(850));
                lock (session._emergencySync)
                lock (_sync)
                    if (!CurrentVeto(session, veto)) return;
                // HostClient pins the peer and checks the request ID. A cancel has no ObjectId.
                var reply = await session.Endpoint.SendAsync(Cancel(veto.Batch), veto.Position.Epoch, wait.Token)
                    .WaitAsync(wait.Token).ConfigureAwait(false);
                accepted = !wait.IsCancellationRequested && reply.Error == null && reply.Position.Epoch == veto.Position.Epoch &&
                    reply.Position.Sequence >= veto.Position.Sequence;
            }
            catch (Exception)
            {
                if (session.Connected && System.Threading.Volatile.Read(ref session._connection) == veto.Connection && session.Current?.Position.Epoch == veto.Position.Epoch)
                    FailureLog.Write("host-session.draft-veto", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                /* Lost or late receipts leave the action unconfirmed. */
            }

            lock (session._emergencySync)
            {
                lock (_sync)
                {
                    if (!CurrentVeto(session, veto)) return;
                    veto.Accepted = accepted;
                    if (accepted) _attempts = 3;
                }
                // An attachment in progress consumes the verdict in PublishCountdowns.
                if (!session.Connected || session._connection != veto.Connection || session.Current is not { } current ||
                    !veto.Matches(current, Batch(current))) return;
                session._state = Merge(session._state, session._connection);
            }
            session.NotifyVeto();
        }

        internal State Merge(State next, long connection)
        {
            lock (_sync)
            {
                if (_veto is not { } veto) return next;
                if (!next.Online)
                {
                    _veto = null;
                    return veto.Accepted == true || next.Message.Contains(Warning, StringComparison.Ordinal)
                        ? next : next with { Message = next.Message + Warning };
                }
                if (veto.Connection != connection || next.View is not { } view ||
                    !veto.Matches(view, Batch(view) ?? veto.Batch))
                {
                    _veto = null;
                    return next;
                }
                if (veto.Accepted == null && Batch(view) != null) return next;
                var message = veto.Accepted == true ? Success : Warning;
                return next with
                {
                    View = veto.Accepted == true ? Remove(view) : view,
                    Message = next.Message.Contains(message, StringComparison.Ordinal) ? next.Message : next.Message + message
                };
            }
        }
    }
}
