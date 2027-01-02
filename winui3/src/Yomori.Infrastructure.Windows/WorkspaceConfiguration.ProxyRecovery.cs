using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceConfiguration
{
    // Both crash recovery and in-process compensation use exactly the same predicates. Never
    // write, clear or replay a Windows secret here, even when the previous credential is missing.
    private bool PriorMatches(ProxySettingsJournal journal) => ReadProxyProof(journal.Key, journal.Ticket) ==
        (journal.PriorRevision, journal.PriorProof);

    private string ProxyEvidence(ProxySettingsJournal journal, FileStream pin, bool cleared = false)
    {
        var current = Capture();
        if (current.Bytes == null || ChannelRemovalFiles.Pending(_manager.ConfigPath)) return "conflict";
        var actual = ReadProxyProof(journal.Key, journal.Ticket);
        bool prior = actual == (journal.PriorRevision, journal.PriorProof);
        if (current.Digest == journal.After && Workspace.ProxyFileId(pin) == journal.PublishedId)
        {
            // Missing after a crash is not proof that our deletion succeeded. Only the
            // live call which actually deleted an existing entry can attest to that.
            if (actual.Proof == journal.DesiredProof)
                return actual.Revision == 0 && journal.PriorRevision != 0 && !cleared ? "conflict" : "applied";
            if (!prior) return "conflict";
            // Verify the inverse edit even on the read-only path before offering a rollback.
            _ = OriginalProxyBytes(journal, current);
            return "rollback";
        }
        return current.Digest == journal.Before && prior ? "unchanged" : "conflict";
    }

    private static LegacyQueueSource OriginalProxyBytes(ProxySettingsJournal journal, LegacyQueueSource published)
    {
        var original = new LegacyQueueSource(published.Path, ReplaceProxyToken(published.Bytes!,
            journal.Offset, journal.Length, journal.OriginalToken));
        if (published.Digest != journal.After || original.Digest != journal.Before) throw new InvalidDataException();
        return original;
    }

    // For settings-usage: no lock-file creation, config loading, marker cleanup or credential write.
    public string InspectProxyRecovery(out Guid ticket)
    {
        ticket = Guid.Empty;
        try
        {
            if (ProxySettingsJournal.Exists(ProxyPause))
            {
                try { return InspectPausedProxy(); }
                catch { return "pause-unavailable"; }
            }
            if (_proxyPaused) return "pause-unavailable";
            if (!ProxySettingsJournal.Exists(ProxyMarker)) return _proxyPending ? "missing" : "clean";
            using var marker = ProxySettingsJournal.Open(ProxyMarker, writable: false);
            var journal = ProxySettingsJournal.Read(marker, _id);
            using var pin = PinProxyFile(_manager.ConfigPath);
            var result = ProxyEvidence(journal, pin);
            if (result is "applied" or "unchanged" or "rollback") ticket = journal.Ticket;
            return result;
        }
        catch (Exception failure) when (failure is JsonException or CryptographicException or InvalidDataException)
        { return "invalid"; }
        catch { return "unavailable"; }
    }

    // Run before any upgrade/default creation. If evidence is unavailable, use the existing
    // readable config for the settings UI only. Block edits and every proxy consumer until resolved.
    private void RecoverProxyOnOpen()
    {
        try
        {
            if (ProxySettingsJournal.Exists(ProxyPause))
            {
                _proxyPaused = true;
                _proxyPending = true; // Use LoadExisting even if the active marker has already moved.
                return;
            }
            if (!ProxySettingsJournal.Exists(ProxyMarker)) return;
            _proxyPending = true;
            using var settingsLock = HoldProxyLock();
            ResolveProxy(null, null, reload: false);
        }
        catch
        {
            _proxyPending = true;
            FailureLog.Write("settings.proxy-recovery.pending", localOnly: true);
        }
    }

    public string ConfirmProxyRecovery(Guid ticket, string expected)
    {
        if (ticket == Guid.Empty || expected is not ("applied" or "unchanged" or "rollback"))
            throw new InvalidOperationException();
        using var settingsLock = HoldProxyLock();
        return ResolveProxy(ticket, expected, reload: true);
    }

    private string ResolveProxy(Guid? ticket, string? expected, bool reload, bool cleared = false)
    {
        if (_proxyPaused || ProxySettingsJournal.Exists(ProxyPause)) throw new IOException();
        RevokeProxyNetwork();
        string result;
        using (var marker = ProxySettingsJournal.Open(ProxyMarker, writable: true))
        {
            var journal = ProxySettingsJournal.Read(marker, _id);
            if (ticket.HasValue && journal.Ticket != ticket) throw new InvalidDataException();
            using (var pin = PinProxyFile(_manager.ConfigPath)) result = ProxyEvidence(journal, pin, cleared);
            if (result == "conflict" || expected != null && result != expected) throw new IOException();
            string? restoredId = null;
            if (result == "rollback")
            {
                var published = Capture();
                var original = OriginalProxyBytes(journal, published);
                var path = _manager.ConfigPath;
                var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var id = StageProxy(stage, original.Bytes!);
                try
                {
                    using var replacement = new ProxyFileReplacement(stage, path);
                    var staged = replacement.Source;
                    var pin = replacement.Target;
                    if (ProxySettingsJournal.Evidence.Capture(staged) != new ProxySettingsJournal.Evidence(id, journal.Before) ||
                        ProxySettingsJournal.Evidence.Capture(pin) != new ProxySettingsJournal.Evidence(journal.PublishedId, journal.After) ||
                        !published.IsCurrent() ||
                        ChannelRemovalFiles.Pending(path) || ProxySettingsJournal.Exists(ProxyPause) || !PriorMatches(journal))
                        throw new IOException();
                    ProxySettingsJournal.Rename(staged, path, replacePinnedConfig: true);
                    replacement.Commit();
                    restoredId = id;
                }
                finally { DiscardProxyStage(stage, id); }
            }
            using var verified = PinProxyFile(_manager.ConfigPath);
            if (restoredId != null && Workspace.ProxyFileId(verified) != restoredId) throw new IOException();
            if (reload) Reload();
            else _ = _manager.LoadExisting();
            var final = result == "rollback" ? "unchanged" : result;
            if (ProxyEvidence(journal, verified, cleared) != final || reload && Version != Capture().Digest ||
                ProxySettingsJournal.Exists(ProxyPause))
                throw new IOException();
            ProxySettingsJournal.Complete(marker);
        }
        if (ProxySettingsJournal.Exists(ProxyMarker)) throw new IOException();
        _proxyPending = false;
        return result;
    }
}
