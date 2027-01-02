using System.IO;
using System.Text;
using Yomori.Contracts;

namespace Yomori.ViewModels;

internal sealed partial class HostSession
{
    // This is a lookup key, never a replay queue. No command, arguments, credential or input
    // data is stored. Marking acknowledged receipts separately prevents retry after a bad refresh.
    internal sealed record Pending(Guid Operation, Guid Epoch, bool Accepted);

    internal sealed class PendingStore(string localRoot, Guid workspace)
    {
        private string DirectoryPath => Path.Combine(localRoot, "Yomori", "FrontendSessions", workspace.ToString("N"));
        private string IndexPath => Path.Combine(DirectoryPath, "pending");

        internal Pending? Read()
        {
            if (!CheckPath(IndexPath, false)) return null;
            using var file = new FileStream(IndexPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> data = stackalloc byte[65];
            if (file.Length != data.Length) throw Corrupt();
            file.ReadExactly(data);
            if (data[0] is not (0 or 1) ||
                !Guid.TryParseExact(Encoding.ASCII.GetString(data[1..33]), "N", out var operation) || operation == Guid.Empty ||
                !Guid.TryParseExact(Encoding.ASCII.GetString(data[33..]), "N", out var epoch) || epoch == Guid.Empty)
                throw Corrupt();
            return new(operation, epoch, data[0] == 1);
        }

        private static InvalidDataException Corrupt() => new("未决操作索引损坏，无法安全提交。请核对后台诊断记录。");

        internal void Save(Pending pending)
        {
            EnsureDirectory(DirectoryPath);
            var path = IndexPath;
            var temp = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.WriteByte(pending.Accepted ? (byte)1 : (byte)0);
                file.Write(Encoding.ASCII.GetBytes(pending.Operation.ToString("N")));
                file.Write(Encoding.ASCII.GetBytes(pending.Epoch.ToString("N")));
                file.Flush(flushToDisk: true);
            }
            try
            {
                if (pending.Accepted && Read()?.Operation != pending.Operation) throw Corrupt();
                File.Move(temp, path, overwrite: pending.Accepted);
            }
            finally { File.Delete(temp); }
        }

        internal void Clear(Guid operation)
        {
            if (Read()?.Operation != operation) throw Corrupt();
            File.Delete(IndexPath);
        }

        internal FileStream AcquireLaunchLock()
        {
            EnsureDirectory(DirectoryPath);
            var path = Path.Combine(DirectoryPath, "launch.lock");
            CheckPath(path, false);
            return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
    }

    private void ClearPending()
    {
        if (_pending == null) return;
        Endpoint.Journal.Clear(_pending.Operation);
        _pending = null;
    }

    internal Task<Reply> QueryPendingAsync(CancellationToken ct = default) => SerializedAsync(async token =>
    {
        LoadPending();
        var operation = PendingOperation ?? throw new InvalidOperationException("没有待核实的操作。");
        var view = await RefreshCoreAsync(token);
        return await QueryOperationAsync(operation, view.Position.Epoch, token);
    }, ct);

    private async Task<Reply> QueryOperationAsync(Guid operation, Guid epoch, CancellationToken token)
    {
        var result = await ExchangeAsync(new("operation", operation), epoch, token);
        if (_pending?.Operation == operation)
        {
            // Unknown may mean the original write is still in flight. Only a positive record
            // or a definitive terminal rejection can release the local admission block.
            if (result.Error == null || result.Error is { MayHaveApplied: false, Code: "rejected" or "interrupted" } ||
                result.Error is { MayHaveApplied: false, Code: "denied" or "unknown" } && Connected &&
                await RecordedRejectionAsync(operation, epoch, token))
            {
                ClearPending();
                await RefreshCoreAsync(token, epoch);
            }
            else if (Connected) Publish(_state with { Message = result.Error.Message + " " + result.Error.Action });
        }
        return result;
    }

    private async Task<bool> RecordedRejectionAsync(Guid operation, Guid epoch, CancellationToken token)
    {
        // Some provider failures are intentionally redacted as denied. Do not treat an
        // admission denial or a missing record as evidence that the original intent failed.
        for (int offset = 0; ; offset = checked(offset + Protocol.PageSize))
        {
            var page = await ExchangeAsync(new("diagnostics", Offset: offset), epoch, token);
            if (page.Error != null || page.Operations is not { Length: > 0 } rows) return false;
            if (rows.FirstOrDefault(row => row.Id == operation) is { } record)
                return record.State is "rejected" or "acknowledged";
            if (!page.More || rows.Length != Protocol.PageSize) return false;
        }
    }
}
