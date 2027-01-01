using System.Diagnostics;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // Never retain a Command here. The prompt is the only state kept between the two pipe calls.
    private sealed record MirrorPrompt(Guid Ticket, int Peer, long Created, long Started, long Revision, string Version);
    private MirrorPrompt? _mirrorPrompt;

    private static bool IsMirrorRequest(Command? command) => command is { MirrorCredential: not null }
        or { Method: "mirror-credential-prompt" or "mirror-credential" };

    private static void RejectMirrorIntent(Command intent)
    {
        if (IsMirrorRequest(intent)) throw new InvalidDataException("工作区凭据不能进入操作记录。");
    }

    private async Task<Reply> MirrorCredentialAsync(Request request, int peer, CancellationToken wait)
    {
        await _gate.WaitAsync(wait);
        try
        {
            var id = request.Id;
            var c = request.Command;
            Reply Denied() => Failure(id, "denied", "mirror-credential", "无法确认此工作区的凭据操作。", "请重新接入并核对。");
            Reply Stale() => Failure(id, "stale", "mirror-credential", "确认已过期或工作区已变化。", "请刷新后重新确认。");
            // Compare complete records so that new optional fields are denied by default.
            var prompt = new Command("mirror-credential-prompt", Revision: c.Revision, Version: c.Version);
            bool update = c.Enabled.HasValue && c == new Command("mirror-credential", Revision: c.Revision, Version: c.Version,
                Instance: c.Instance, Enabled: c.Enabled, MirrorCredential: c.MirrorCredential);
            if (id == Guid.Empty || peer <= 0 || (c != prompt && !update)) return Denied();
            if (request.Epoch != Epoch) return Failure(id, "resync", "identity", "后端已重启。", "请重新接入。");
            if (ShuttingDown) return Failure(id, "closing", "admission", "后端正在退出。", "请稍后重连。");
            if (_maintenance || _blocked || _repairOperation.HasValue || _inputOperation.HasValue ||
                _active.HasValue || _packages.Busy) return Busy(id);

            // LocalPipe has already verified the user, integrity, session and paired build. Only
            // the UI (not the command-line client) can obtain or redeem the one-use confirmation.
            using var frontend = Process.GetProcessById(peer);
            var image = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Yomori.exe"));
            if (!string.Equals(frontend.MainModule?.FileName, image, StringComparison.OrdinalIgnoreCase) || frontend.HasExited)
                return Denied();
            long created = frontend.StartTime.ToFileTimeUtc();
            if (c.Version != _config.Version || c.Revision != _calendar.Revision) return Stale();
            using var pin = _config.PinCurrent();
            if (c == prompt)
            {
                var ticket = Guid.NewGuid();
                _mirrorPrompt = new(ticket, peer, created, _clock.GetTimestamp(), c.Revision, _config.Version);
                return new(id, Position, ObjectId: ticket.ToString("N"));
            }
            if (_mirrorPrompt is not { } approval || approval.Ticket != c.Instance || approval.Peer != peer ||
                approval.Created != created) return Stale();
            _mirrorPrompt = null;
            if (approval.Version != c.Version || approval.Revision != c.Revision ||
                _clock.GetElapsedTime(approval.Started) >= TimeSpan.FromSeconds(60)) return Stale();

            // CredWrite accepts at most 2560 bytes. Never treat an empty or truncated save as a delete.
            var value = c.MirrorCredential;
            bool save = c.Enabled == true;
            if (save ? string.IsNullOrWhiteSpace(value) || value.Length > 1280 || value.Any(char.IsControl)
                     : value != null) return Denied();
            var workspace = Guid.ParseExact(Path.GetFileName(_workspace.Root), "N");
            if (workspace == Guid.Empty || frontend.HasExited) return Denied();
            var target = $"Yomori/HostWorkspaces/{workspace:N}/MirrorChyan/CDK";
            wait.ThrowIfCancellationRequested();
            bool saved = save ? RdpCredentialStore.WriteSecret(target, "mirrorchyan-cdk", value!.Trim())
                              : RdpCredentialStore.DeleteSecret(target);
            if (!saved) return Failure(id, "storage", "mirror-credential", "工作区凭据未更新。", "请检查 Windows 凭据管理器权限。");
            return new(id, Position);
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // An exception from the credential provider must never be included in diagnostics or a reply.
            return Failure(request.Id, "storage", "mirror-credential", "无法确认工作区凭据状态。", "请重新核对工作区和系统权限。", true);
        }
        finally { _gate.Release(); }
    }
}
