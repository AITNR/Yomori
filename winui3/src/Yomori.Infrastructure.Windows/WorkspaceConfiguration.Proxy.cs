using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed class ProxyRecoveryRequiredException : InvalidOperationException
{
    internal ProxyRecoveryRequiredException() : base("代理设置待核对，请在设置的网络代理处核对上次更改。") { }
}

public sealed partial class WorkspaceConfiguration
{
    private string ProxyMarker => ProxySettingsJournal.PathFor(_manager.ConfigPath);
    private string ProxyTarget => $"Yomori/HostWorkspaces/{_id:N}/Update/ProxyPassword";
    private volatile bool _proxyPending;
    private volatile bool _proxyPaused;
    private string ProxyPause => _manager.ConfigPath + ".proxy.paused";
    private UpdateService.HostNetwork? _proxyNetwork;

    private void RevokeProxyNetwork() => Interlocked.Exchange(ref _proxyNetwork, null)?.Revoke();

    // The prompt retains a keyed comparison, never the previous password. A replacement with
    // identical text still changes LastWritten. No approval survives the Host epoch.
    public sealed class ProxyApproval
    {
        internal ProxyApproval(Guid ticket) { Ticket = ticket; }
        internal Guid Ticket { get; }
        internal byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);
        internal long Revision { get; set; }
        internal string Proof { get; set; } = "";
        internal ProxySettingsJournal.Evidence Config { get; set; } = null!;
        internal ProxySettingsJournal.Evidence? Marker { get; set; }
        internal ProxySettingsJournal.Pause? Receipt { get; set; }
        internal string? Action { get; set; }
    }

    private static string ProxyProof(byte[] key, string user, string password, string stamp)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        foreach (var text in new[] { user, password, stamp })
        {
            hash.AppendData(BitConverter.GetBytes(text.Length));
            hash.AppendData(MemoryMarshal.AsBytes(text.AsSpan()));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private (long Revision, string Proof) ReadProxyProof(byte[] key, Guid ticket)
    {
        var (status, password, user) = RdpCredentialStore.ReadStampedSecret(ProxyTarget,
            ticket.ToString("N"), out long written, out string? stamp);
        if (status == CredentialReadStatus.Missing) return (0, "");
        if (status != CredentialReadStatus.Found || written <= 0 || string.IsNullOrWhiteSpace(user) ||
            string.IsNullOrWhiteSpace(password)) throw new IOException();
        return (written, ProxyProof(key, user, password, stamp ?? ""));
    }

    public ProxyApproval PrepareProxyEdit(Guid ticket)
    {
        RequireProxyReady();
        using var pin = PinCurrent();
        return ObserveProxy(ticket, pin);
    }

    private ProxyApproval ObserveProxy(Guid ticket, FileStream pin)
    {
        var approval = new ProxyApproval(ticket) { Config = ProxySettingsJournal.Evidence.Capture(pin) };
        (approval.Revision, approval.Proof) = ReadProxyProof(approval.Key, ticket);
        return approval;
    }

    public bool ProxyRecoveryPending
    {
        get
        {
            try { return _proxyPending || ProxySettingsJournal.Exists(ProxyMarker) ||
                    _proxyPaused || ProxySettingsJournal.Exists(ProxyPause); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
            { return true; }
        }
    }

    private bool ActiveProxyMarker()
    {
        try { return ProxySettingsJournal.Exists(ProxyMarker); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { throw new ProxyRecoveryRequiredException(); }
    }

    private void RequireProxyReady()
    {
        if (ProxyRecoveryPending) throw new ProxyRecoveryRequiredException();
    }

    private FileStream HoldProxyLock()
    {
        Workspace.CheckPath(_manager.ConfigPath + ".write.lock");
        var file = ChannelRemovalFiles.LockSettings(_manager.ConfigPath);
        try
        {
            _ = Workspace.ProxyFileId(file);
            if (ChannelRemovalFiles.Pending(_manager.ConfigPath)) throw new IOException();
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private static FileStream PinProxyFile(string path) => ProxySettingsJournal.Open(path, writable: false);

    private void VerifyProxyObservation(ProxyApproval approval, FileStream pin)
    {
        if (ProxySettingsJournal.Evidence.Capture(pin) != approval.Config ||
            ReadProxyProof(approval.Key, approval.Ticket) != (approval.Revision, approval.Proof)) throw new IOException();
    }

    private static string StageProxy(string path, byte[] bytes)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var id = Workspace.ProxyFileId(output);
        output.Write(bytes);
        output.Flush(true);
        return id;
    }

    // If the name has been reused, leave the new occupant alone.
    private static void DiscardProxyStage(string path, string id)
    {
        try
        {
            if (!ProxySettingsJournal.Exists(path)) return;
            using var stage = ProxySettingsJournal.Open(path, writable: true);
            if (Workspace.ProxyFileId(stage) == id) ProxySettingsJournal.Complete(stage);
        }
        catch { FailureLog.Write("settings.proxy-stage.pending", localOnly: true); }
    }

    // Replace only the top-level value. Keep comments, BOM, spelling, ordering and unknown
    // fields byte-for-byte. A previously absent property is inserted just after the '{'.
    private static (int Offset, byte[] Old, byte[] New) ProxyEdit(LegacyQueueSource source, string stored)
    {
        var root = source.ParseObject();
        if (LegacyQueueRetirement.HasLegacy(root)) throw new InvalidDataException();
        var bytes = source.Bytes!;
        int bom = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        var reader = new Utf8JsonReader(bytes.AsSpan(bom), new JsonReaderOptions
            { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException();
        var insert = checked(bom + (int)reader.BytesConsumed);
        while (reader.Read())
        {
            if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName ||
                !string.Equals(reader.GetString(), "update_proxy_url", StringComparison.OrdinalIgnoreCase)) continue;
            if (!reader.Read() || reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null))
                throw new InvalidDataException();
            var old = reader.GetString();
            if (!string.IsNullOrWhiteSpace(old) && (!UpdateProxyModes.TryParse(old, out var prior) || prior.Password.Length != 0))
                throw new InvalidDataException(); // Do not journal a legacy inline password.
            int start = checked(bom + (int)reader.TokenStartIndex), end = checked(bom + (int)reader.BytesConsumed);
            if (end - start > 16384) throw new InvalidDataException();
            return (start, bytes[start..end], JsonSerializer.SerializeToUtf8Bytes(stored));
        }
        return (insert, [], System.Text.Encoding.UTF8.GetBytes("\"update_proxy_url\":" +
            JsonSerializer.Serialize(stored) + (root.Count == 0 ? "" : ",")));
    }

    private static byte[] ReplaceProxyToken(byte[] source, int start, int length, byte[] token)
    {
        if (start < 0 || length < 0 || start > source.Length - length) throw new InvalidDataException();
        var next = new byte[checked(source.Length - length + token.Length)];
        source.AsSpan(0, start).CopyTo(next);
        token.CopyTo(next, start);
        source.AsSpan(start + length).CopyTo(next.AsSpan(start + token.Length));
        return next;
    }

    private bool PublishProxy(ProxyAddress? address, string correlation, ProxyApproval approval)
    {
        var stored = address?.StoredText ?? "";
        var password = address?.Password ?? "";
        if (approval.Ticket == Guid.Empty || (address?.HasUser == true) != (password.Length != 0) ||
            password != password.Trim() || password.Any(char.IsControl)) return false;
        using var settingsLock = HoldProxyLock();
        var reset = approval.Action == "isolated";
        if (approval.Action != null && !reset) return false;
        if (!reset) RequireProxyReady();
        using var pause = reset ? ProxySettingsJournal.Open(ProxyPause, writable: true) : null;
        using var archive = pause == null ? null : VerifyProxyArchive(pause, approval);
        var original = Capture();
        if (original.Digest != Version || ReadProxyProof(approval.Key, approval.Ticket) != (approval.Revision, approval.Proof))
            return false;
        var edit = ProxyEdit(original, stored);
        var config = _manager.ConfigPath;
        var published = new LegacyQueueSource(config, ReplaceProxyToken(original.Bytes!, edit.Offset, edit.Old.Length, edit.New));
        string stamp = "Yomori.Proxy." + approval.Ticket.ToString("N");
        string desired = password.Length == 0 ? "" : ProxyProof(approval.Key, address!.Value.User, password, stamp);
        var stage = config + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var publishedId = StageProxy(stage, published.Bytes!);
        try
        {
            var journal = new ProxySettingsJournal(1, _id, approval.Ticket, "", publishedId,
                Version, published.Digest!, edit.Offset, edit.New.Length, edit.Old, approval.Key,
                approval.Revision, approval.Proof, desired);
            // Reset is a new, explicitly approved operation. Its durable pause is already in
            // place. A crash must leave it paused, never create an auto-recoverable write.
            RevokeProxyNetwork();
            if (!reset)
            {
                journal.Publish(ProxyMarker);
                _proxyPending = true;
            }
            bool cleared = false;
            try
            {
                using var marker = reset ? null : ProxySettingsJournal.Open(ProxyMarker, writable: false);
                var saved = marker == null ? journal : ProxySettingsJournal.Read(marker, _id);
                if (saved.Ticket != approval.Ticket || saved.PublishedId != publishedId || saved.After != published.Digest ||
                    saved.Before != Version || saved.DesiredProof != desired || saved.PriorProof != approval.Proof)
                    throw new InvalidDataException();
                using (var replacement = new ProxyFileReplacement(stage, config))
                {
                    var staged = replacement.Source;
                    var before = replacement.Target;
                    if (ProxySettingsJournal.Evidence.Capture(staged) != new ProxySettingsJournal.Evidence(publishedId, published.Digest!) ||
                        approval.Config.Digest != original.Digest || !original.IsCurrent() ||
                        reset && ProxySettingsJournal.Exists(ProxyMarker)) throw new IOException();
                    VerifyProxyObservation(approval, before);
                    ProxySettingsJournal.Rename(staged, config, replacePinnedConfig: true);
                    replacement.Commit();
                }
                using var pin = PinProxyFile(config);
                if (Workspace.ProxyFileId(pin) != publishedId || !published.IsCurrent()) throw new IOException();
                Reload();
                if (Version != published.Digest || _value.UpdateProxyUrl != stored ||
                    reset && ProxySettingsJournal.Exists(ProxyMarker) || !PriorMatches(saved)) throw new IOException();
                if (desired.Length != 0)
                {
                    if (!RdpCredentialStore.WriteStampedSecret(ProxyTarget, address!.Value.User, password, correlation, stamp))
                        throw new IOException();
                }
                else if (approval.Revision != 0)
                {
                    if (!RdpCredentialStore.DeleteSecret(ProxyTarget, correlation, requireExisting: true)) throw new IOException();
                    cleared = true;
                }
                if (pause != null)
                {
                    if (ProxyEvidence(saved, pin, cleared) != "applied" || ProxySettingsJournal.Exists(ProxyMarker))
                        throw new IOException();
                    ProxySettingsJournal.Complete(pause);
                    pause.Dispose();
                    if (ProxySettingsJournal.Exists(ProxyPause) || ProxySettingsJournal.Exists(ProxyMarker)) throw new IOException();
                    _proxyPaused = false;
                    _proxyPending = false;
                    return true;
                }
            }
            catch when (!reset)
            {
                // Even an API failure may follow a successful publication. Resolve by evidence once.
                return ResolveProxy(approval.Ticket, null, reload: true) == "applied";
            }
            return ResolveProxy(approval.Ticket, null, reload: true, cleared: cleared) == "applied";
        }
        finally { DiscardProxyStage(stage, publishedId); }
    }
}
