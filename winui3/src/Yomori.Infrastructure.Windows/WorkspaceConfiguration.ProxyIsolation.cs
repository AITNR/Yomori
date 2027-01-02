using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Services;
using Evidence = Yomori.Backend.Windows.ProxySettingsJournal.Evidence;
using Pause = Yomori.Backend.Windows.ProxySettingsJournal.Pause;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceConfiguration
{
    // A broken receipt or a substituted archive is not a second opportunity to approve
    // the current network settings. Only an intact pair permits a fresh reset.
    private FileStream VerifyProxyArchive(FileStream receipt, ProxyApproval? approval)
    {
        var pause = Pause.Read(receipt, _id);
        if (ProxySettingsJournal.Exists(ProxyMarker) || approval != null &&
            (approval.Receipt != pause || approval.Marker != Evidence.Capture(receipt))) throw new IOException();
        var file = PinProxyFile(pause.Archive(ProxyPause));
        try
        {
            if (Evidence.Capture(file) != pause.Original) throw new IOException();
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private string InspectPausedProxy()
    {
        using var receipt = PinProxyFile(ProxyPause);
        if (ProxySettingsJournal.Exists(ProxyMarker))
        {
            using var marker = PinProxyFile(ProxyMarker);
            VerifyInterruptedIsolation(Pause.Read(receipt, _id), marker);
            return "resume-isolation";
        }
        using var archive = VerifyProxyArchive(receipt, null);
        return "isolated";
    }

    private void VerifyInterruptedIsolation(Pause receipt, FileStream marker)
    {
        if (receipt.Original != Evidence.Capture(marker) || ProxySettingsJournal.Exists(receipt.Archive(ProxyPause)))
            throw new IOException();
    }

    private string IsolationReason(FileStream marker, FileStream pin)
    {
        try { return ProxyEvidence(ProxySettingsJournal.Read(marker, _id), pin); }
        catch (Exception error) when (error is JsonException or CryptographicException or InvalidDataException)
        { return "invalid"; }
    }

    public ProxyApproval PrepareProxyIsolation(Guid ticket, bool reset)
    {
        using var pin = PinProxyFile(_manager.ConfigPath);
        var approval = ObserveProxy(ticket, pin);
        if (ChannelRemovalFiles.Pending(_manager.ConfigPath)) throw new IOException();
        if (reset)
        {
            if (approval.Config.Digest != Version) throw new IOException();
            using var receipt = PinProxyFile(ProxyPause);
            using var archive = VerifyProxyArchive(receipt, null);
            approval.Action = "isolated";
            approval.Marker = Evidence.Capture(receipt);
            approval.Receipt = Pause.Read(receipt, _id);
            return approval;
        }
        using var marker = PinProxyFile(ProxyMarker);
        approval.Marker = Evidence.Capture(marker);
        if (ProxySettingsJournal.Exists(ProxyPause))
        {
            using var receipt = PinProxyFile(ProxyPause);
            approval.Receipt = Pause.Read(receipt, _id);
            VerifyInterruptedIsolation(approval.Receipt, marker);
            approval.Action = "resume-isolation";
        }
        else
        {
            if (_proxyPaused) throw new IOException();
            approval.Action = IsolationReason(marker, pin);
            if (approval.Action is not ("conflict" or "invalid")) throw new IOException();
        }
        return approval;
    }

    public void IsolateProxy(ProxyApproval approval, string reason)
    {
        if (approval.Ticket == Guid.Empty || approval.Action != reason ||
            reason is not ("conflict" or "invalid" or "resume-isolation")) throw new InvalidOperationException();
        using var settingsLock = HoldProxyLock();
        using var pin = PinProxyFile(_manager.ConfigPath);
        using (var marker = ProxySettingsJournal.Open(ProxyMarker, writable: true))
        {
            var original = Evidence.Capture(marker);
            if (original != approval.Marker) throw new IOException();
            VerifyProxyObservation(approval, pin);
            if (approval.Receipt == null)
            {
                if (_proxyPaused || ProxySettingsJournal.Exists(ProxyPause) || IsolationReason(marker, pin) != reason)
                    throw new IOException();
                RevokeProxyNetwork();
                new Pause(_id, approval.Ticket, "", original).Publish(ProxyPause);
            }
            _proxyPaused = true;
            RevokeProxyNetwork();
            using var receipt = PinProxyFile(ProxyPause);
            var saved = Pause.Read(receipt, _id);
            if (approval.Receipt != null ? saved != approval.Receipt : saved.Isolation != approval.Ticket)
                throw new IOException();
            VerifyInterruptedIsolation(saved, marker);
            VerifyProxyObservation(approval, pin);
            ProxySettingsJournal.Rename(marker, saved.Archive(ProxyPause));
        }
        if (InspectPausedProxy() != "isolated") throw new IOException();
        _proxyPending = false;
    }
}
