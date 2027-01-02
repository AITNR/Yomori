using System.Text.Json;
using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private sealed record PendingPrograms(ProgramOffer Offer, int Peer, long Started, long Issued, long Revision, string Version);
    private sealed record ProgramManifest(string Root, Guid Id, DateTimeOffset Expires, long Revision, string Version,
        bool Local, bool Agent, ProgramApproval[] Images);
    private PendingPrograms? _programOffer;
    private string? _verifiedPrograms;
    private int _approvedProgramCount;
    private string ProgramManifestPath => Path.Combine(_workspace.Root, "next-launch.programs.protected");

    private IEnumerable<string> CandidatePrograms()
    {
        var doc = _calendar.Read();
        foreach (var item in doc.Library.Where(x => !x.Archived))
        {
            yield return item.Task.ScriptPath;
            foreach (var sub in item.Task.Subtasks) yield return sub.ScriptPath;
        }
        foreach (var binding in doc.Bindings)
            if (binding.ScriptPath != null && doc.Library.Any(t => !t.Archived && t.Id == binding.TaskId) &&
                binding.TargetKey == _config.BindingTarget(binding.ChannelId)) yield return binding.ScriptPath;
        foreach (var name in _workspace.Programs()) yield return _workspace.ProgramPath(name);
    }

    private Reply OfferPrograms(Guid id, int peer, long started, CancellationToken wait)
    {
        var images = new List<ProgramApproval>();
        var revision = _calendar.Revision;
        int unavailable = 0;
        foreach (var path in CandidatePrograms().Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            wait.ThrowIfCancellationRequested();
            if (images.Count >= 256) { unavailable++; continue; }
            try { images.Add(Workspace.InspectProgram(path)); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            { unavailable++; }
        }
        var offer = new ProgramOffer(Guid.NewGuid(), images.ToArray(), unavailable);
        var payload = JsonSerializer.Serialize(offer);
        if (payload.Length > Protocol.MaxBytes / 4 || revision != _calendar.Revision) throw new InvalidDataException();
        _programOffer = new(offer, peer, started, _clock.GetTimestamp(), revision, _config.Version);
        return new(id, Position, ObjectId: payload);
    }

    private Reply ConfirmPrograms(Guid id, Command c, int peer, long started, CancellationToken wait)
    {
        var pending = _programOffer;
        if (pending == null || pending.Peer != peer || pending.Started != started || pending.Offer.Ticket != c.Instance)
            throw new InvalidOperationException();
        _programOffer = null;
        if (c.Revision != pending.Revision || c.Version != pending.Version ||
            _clock.GetElapsedTime(pending.Issued) >= TimeSpan.FromMinutes(3)) throw new InvalidOperationException();
        var pick = JsonSerializer.Deserialize<ProgramSelection>(c.Name!) ?? throw new InvalidDataException();
        if (!pick.Local && !pick.Agent || pick.Indices == null || pick.Indices.Length > pending.Offer.Programs.Length ||
            pick.Indices.Distinct().Count() != pick.Indices.Length || pick.Indices.Any(i => i < 0 || i >= pending.Offer.Programs.Length))
            throw new InvalidDataException();
        var images = pick.Indices.Select(i => pending.Offer.Programs[i]).ToArray();
        foreach (var image in images)
        {
            wait.ThrowIfCancellationRequested();
            if (Workspace.InspectProgram(image.Path) != image) throw new InvalidDataException();
        }
        wait.ThrowIfCancellationRequested();
        var manifest = new ProgramManifest(_workspace.Root, c.Instance, _clock.GetUtcNow().AddMinutes(1),
            c.Revision, pending.Version, pick.Local, pick.Agent, images);
        MigrationStorage.Seal(ProgramManifestPath, manifest);
        return new(id, Position, ObjectId: c.Instance.ToString("N"));
    }

    private void RestoreProgramApprovals(bool local, bool agent, string? launchApproval = null)
    {
        try
        {
            if (!Guid.TryParseExact(launchApproval, "N", out var ticket) || ticket == Guid.Empty) return;
            var path = ProgramManifestPath;
            var manifest = MigrationStorage.Read<ProgramManifest>(path);
            if (manifest == null || manifest.Id != ticket) return;
            // Consume before admitting a single executable. No grant survives another restart.
            File.Delete(path);
            var now = _clock.GetUtcNow();
            if (manifest.Root != _workspace.Root || manifest.Local != local || manifest.Agent != agent ||
                manifest.Expires <= now || manifest.Expires > now.AddMinutes(1) || manifest.Id == Guid.Empty ||
                manifest.Revision != _calendar.Revision || manifest.Version != _config.Version || manifest.Images == null) return;
            var candidates = CandidatePrograms().ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (manifest.Images.Any(image => !candidates.Contains(image.Path))) return;
            _workspace.AuthorizeInstalledPrograms(manifest.Images);
            _approvedProgramCount = manifest.Images.Length;
            _verifiedPrograms = manifest.Id.ToString("N");
        }
        catch (Exception) { _warning = "无法核实启动程序，执行授权未恢复。请在设置中重新核对。"; }
    }
}
