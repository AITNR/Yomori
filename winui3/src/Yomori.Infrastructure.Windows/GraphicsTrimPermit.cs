using Yomori.Services;

namespace Yomori.Backend.Windows;

// A private, one-shot permission for this worker, independent of renewals and the bounded
// command queue. Cancellation and the worker compete for the same count. Nobody releases it.
internal sealed class GraphicsTrimPermit : IDisposable
{
    private Semaphore? _permission;
    private CancellationTokenRegistration _preference, _connection;
    internal Guid Id { get; } = Guid.NewGuid();
    private static string Name(Guid instance, Guid id) => $@"Local\Yomori.WorkingSet.{instance:N}.{id:N}";

    private GraphicsTrimPermit() { }

    internal static GraphicsTrimPermit? Create(Guid instance, CancellationToken preference, CancellationToken connection)
    {
        if (instance == Guid.Empty || !preference.CanBeCanceled || preference.IsCancellationRequested || connection.IsCancellationRequested)
            return null;
        var permit = new GraphicsTrimPermit();
        try
        {
            permit._permission = new Semaphore(1, 1, Name(instance, permit.Id), out bool created);
            if (!created)
            {
                permit._permission.Dispose(); // Never consume a pre-existing object's count.
                return null;
            }
            permit._preference = preference.Register(permit.Revoke);
            permit._connection = connection.Register(permit.Revoke);
            return permit;
        }
        catch (Exception)
        {
            permit.Dispose();
            FailureLog.Write("memory.trim-permit-create", localOnly: true);
            return null;
        }
    }

    private void Revoke()
    {
        using var permission = Interlocked.Exchange(ref _permission, null);
        if (permission == null) return;
        try { permission.WaitOne(0); }
        catch (Exception) { FailureLog.Write("memory.trim-permit-revoke", localOnly: true); }
    }

    public void Dispose()
    {
        Revoke();
        _connection.Dispose();
        _preference.Dispose();
    }

    // Only the worker opens the permission, and only when its own connection is due.
    internal static bool TryClaim(Guid instance, Guid id, Func<bool> current)
    {
        if (instance == Guid.Empty || id == Guid.Empty) return false;
        try
        {
            if (!Semaphore.TryOpenExisting(Name(instance, id), out var permission)) return false;
            using (permission) return current() && permission.WaitOne(0);
        }
        catch (Exception)
        {
            FailureLog.Write("memory.trim-permit-check", localOnly: true);
            return false;
        }
    }
}
