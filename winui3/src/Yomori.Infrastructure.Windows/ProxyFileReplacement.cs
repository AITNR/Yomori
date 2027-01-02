using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Backend.Windows;

// Keep both files pinned from the last identity check through the rename. Only the
// config replacement uses TxF. Never retry with an unpinned destination on failure.
internal sealed class ProxyFileReplacement : IDisposable
{
    private readonly SafeFileHandle _transaction;
    internal FileStream Source { get; }
    internal FileStream Target { get; }

    internal ProxyFileReplacement(string stage, string destination)
    {
        _transaction = CreateTransaction(0, 0, 0, 0, 0, 0, 0);
        try
        {
            if (_transaction.IsInvalid) throw NativeFailure();
            Source = Pin(stage, source: true);
            try { Target = Pin(destination, source: false); }
            catch { Source.Dispose(); throw; }
        }
        catch { _transaction.Dispose(); throw; }
    }

    private FileStream Pin(string path, bool source)
    {
        const uint read = 0x80000000, delete = 0x10000, existing = 3, openReparsePoint = 0x00200000;
        // The rename needs delete sharing on the target. TxF prevents competing
        // writes and deletes outside the transaction while allowing ordinary readers.
        var handle = CreateFileTransactedW(path, source ? read | delete : read,
            source ? FileShare.Read : FileShare.Read | FileShare.Delete,
            0, existing, openReparsePoint, 0, _transaction, 0, 0);
        try
        {
            if (handle.IsInvalid) throw NativeFailure();
            var stream = new FileStream(handle, FileAccess.Read);
            _ = Workspace.ProxyFileId(stream);
            return stream;
        }
        catch { handle.Dispose(); throw; }
    }

    internal void Commit()
    {
        if (!CommitTransaction(_transaction)) throw NativeFailure();
    }

    public void Dispose()
    {
        // Closing the last transaction handle without committing rolls back the rename.
        try { Target.Dispose(); }
        finally
        {
            try { Source.Dispose(); }
            finally { _transaction.Dispose(); }
        }
    }

    private static IOException NativeFailure() => new("Proxy file transaction failed.", Marshal.GetHRForLastWin32Error());

    [DllImport("ktmw32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateTransaction(nint attributes, nint unitOfWork, uint options,
        uint isolationLevel, uint isolationFlags, uint timeout, nint description);

    [DllImport("ktmw32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileTransactedW(string path, uint access, FileShare share,
        nint security, uint mode, uint flags, nint template, SafeFileHandle transaction, nint version, nint reserved);
}
