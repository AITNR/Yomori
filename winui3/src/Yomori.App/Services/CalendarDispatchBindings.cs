using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Yomori.Models;

namespace Yomori.Services;

internal sealed class CalendarDispatchAttempt
{
    private readonly WeakReference<object> _session;

    internal CalendarDispatchAttempt(object session, CalendarDispatchBinding binding)
    {
        _session = new WeakReference<object>(session);
        Binding = binding;
    }

    internal CalendarDispatchBinding Binding { get; }

    internal bool IsFor(object session) =>
        _session.TryGetTarget(out var observed) && ReferenceEquals(observed, session);

    internal bool TryGetSession(out object session)
    {
        if (_session.TryGetTarget(out var observed))
        {
            session = observed;
            return true;
        }
        session = null!;
        return false;
    }
}

internal sealed class CalendarDispatchBindings
{
    private readonly object _sync = new();
    private ConditionalWeakTable<object, CalendarDispatchBinding> _bySession = new();
    private ConditionalWeakTable<object, CalendarDispatchAttempt> _attemptsBySession = new();
    private readonly List<WeakReference<CalendarDispatchAttempt>> _attempts = new();

    private void PruneAttemptsLocked()
    {
        for (var index = _attempts.Count - 1; index >= 0; index--)
        {
            if (!_attempts[index].TryGetTarget(out var attempt) ||
                !attempt.TryGetSession(out var session) ||
                !_attemptsBySession.TryGetValue(session, out var current) ||
                !ReferenceEquals(current, attempt))
                _attempts.RemoveAt(index);
        }
    }

    private CalendarDispatchAttempt? FindAttemptByTokenLocked(string normalizedToken)
    {
        PruneAttemptsLocked();
        CalendarDispatchAttempt? found = null;
        foreach (var reference in _attempts)
        {
            if (!reference.TryGetTarget(out var candidate) ||
                !string.Equals(candidate.Binding.Token, normalizedToken, StringComparison.Ordinal))
                continue;
            if (found is not null && !ReferenceEquals(found, candidate))
                return null;
            found = candidate;
        }
        return found;
    }

    internal bool TryRecordAttempt(object session, CalendarDispatchBinding binding)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(binding);
        lock (_sync)
        {
            PruneAttemptsLocked();
            if (_attemptsBySession.TryGetValue(session, out var existing))
                return existing.Binding == binding;
            if (FindAttemptByTokenLocked(binding.Token) is not null) return false;
            var attempt = new CalendarDispatchAttempt(session, binding);
            _attemptsBySession.Add(session, attempt);
            _attempts.Add(new WeakReference<CalendarDispatchAttempt>(attempt));
            return true;
        }
    }

    internal bool TryGetAttempt(object session, string batchId, string channelId, string token,
        out CalendarDispatchAttempt? attempt)
    {
        ArgumentNullException.ThrowIfNull(session);
        var normalizedBatch = (batchId ?? string.Empty).Trim();
        var normalizedChannel = (channelId ?? string.Empty).Trim();
        var normalizedToken = (token ?? string.Empty).Trim();
        attempt = null;
        if (normalizedBatch.Length == 0 || normalizedChannel.Length == 0 || normalizedToken.Length == 0)
            return false;
        lock (_sync)
        {
            PruneAttemptsLocked();
            var found = _attemptsBySession.TryGetValue(session, out var sessionAttempt)
                ? sessionAttempt
                : FindAttemptByTokenLocked(normalizedToken);
            if (found is null ||
                !string.Equals(found.Binding.Token, normalizedToken, StringComparison.Ordinal) ||
                !string.Equals(found.Binding.BatchId, normalizedBatch, StringComparison.Ordinal) ||
                !string.Equals(found.Binding.ChannelId, normalizedChannel, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_bySession.TryGetValue(session, out var bound) && bound != found.Binding)
                return false;
            attempt = found;
            return true;
        }
    }

    internal bool TryBind(object session, CalendarDispatchBinding binding)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(binding);
        lock (_sync)
        {
            if (_bySession.TryGetValue(session, out var existing))
                return existing == binding;
            _bySession.Add(session, binding);
            return true;
        }
    }

    internal bool TryResolve(object session, out CalendarDispatchBinding? binding)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_sync)
        {
            if (_bySession.TryGetValue(session, out var found))
            {
                binding = found;
                return true;
            }
            binding = null;
            return false;
        }
    }

    internal bool TryResolve(object session, string batchId, string channelId,
        out CalendarDispatchBinding? binding)
        => TryResolve(session, batchId, channelId, string.Empty, out binding);

    internal bool TryResolve(object session, string batchId, string channelId, string sessionId,
        out CalendarDispatchBinding? binding)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_sync)
        {
            if (!_bySession.TryGetValue(session, out var found))
            {
                binding = null;
                return false;
            }
            var matchesSession = string.IsNullOrWhiteSpace(sessionId) ||
                string.Equals(found.SessionId, sessionId.Trim(), StringComparison.Ordinal);
            if (matchesSession && found.Matches(batchId, channelId, found.SessionId))
            {
                binding = found;
                return true;
            }
            binding = null;
            return false;
        }
    }

    internal void Release(object session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_sync)
        {
            _bySession.Remove(session);
            _attemptsBySession.Remove(session);
            PruneAttemptsLocked();
        }
    }

    internal void ReleaseBatch(string batchId)
    {
        var normalizedBatch = (batchId ?? string.Empty).Trim();
        if (normalizedBatch.Length == 0) return;
        lock (_sync)
        {
            PruneAttemptsLocked();
            foreach (var reference in _attempts.ToArray())
            {
                if (!reference.TryGetTarget(out var attempt) ||
                    !string.Equals(attempt.Binding.BatchId, normalizedBatch, StringComparison.Ordinal) ||
                    !attempt.TryGetSession(out var session))
                    continue;
                if (_attemptsBySession.TryGetValue(session, out var currentAttempt) &&
                    ReferenceEquals(currentAttempt, attempt))
                    _attemptsBySession.Remove(session);
                if (_bySession.TryGetValue(session, out var bound) &&
                    string.Equals(bound.BatchId, normalizedBatch, StringComparison.Ordinal))
                    _bySession.Remove(session);
            }
            PruneAttemptsLocked();
        }
    }

    internal void Clear()
    {
        lock (_sync)
        {
            _bySession = new ConditionalWeakTable<object, CalendarDispatchBinding>();
            _attemptsBySession = new ConditionalWeakTable<object, CalendarDispatchAttempt>();
            _attempts.Clear();
        }
    }
}
