using System.Text.Json;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Models;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private sealed record PlanManifest(int Schema, Guid Id, string Root, string Install, string Version, long Revision,
        string CalendarDigest, PlanChoice[] Plans, ProgramApproval[] Programs, Dictionary<string, string> Targets);
    private sealed record PendingPlans(PlanApprovalOffer Offer, PlanManifest Basis, int Peer, long Started, long Issued);
    private PendingPlans? _pendingPlans;
    private PlanManifest? _activePlans;
    private WorkspaceAgents? _planAgents;
    private bool _planResources;
    private bool HasActivePlanApproval => _activePlans != null;
    private string PlanFile => Path.Combine(_workspace.Root, "scheduled-plans.protected");
    private const string PlanChanged = "长期计划授权已暂停。请在设置中重新核对计划、通道和程序，错过的时段不会补跑。";
    private const string PlanDisabled = "长期计划授权已关闭。未获得本次执行授权时，自动计划暂停。";
    private const string PlanPending = "长期计划授权已保存，当前未生效。请空闲时退出全部，再正常打开界面核对。";

    // Runtime claims change Runs without changing what a future slot may execute.
    private static string PlanDigest(CalendarDocument doc) => MigrationStorage.Fingerprint(new
    {
        doc.SchemaVersion, doc.Revision, doc.CalendarMode, doc.Migrated, doc.Daily, doc.Week, doc.Days, doc.Library, doc.Bindings
    });

    private static IEnumerable<(string Scope, CalendarSlot Slot)> TimedPlans(CalendarDocument doc)
    {
        foreach (var slot in doc.Daily) yield return ("daily", slot);
        foreach (var (day, slots) in doc.Week.OrderBy(p => p.Key))
            foreach (var slot in slots) yield return ($"week-{day}", slot);
        foreach (var (day, slots) in doc.Days.OrderBy(p => p.Key, StringComparer.Ordinal))
            foreach (var slot in slots) yield return (day, slot);
    }

    private static string PlanPayload<T>(T value)
    {
        var payload = JsonSerializer.Serialize(value);
        if (payload.Length > Protocol.MaxBytes / 4) throw new InvalidDataException();
        return payload;
    }

    private Reply OfferPlans(Guid id, int peer, long started, CancellationToken wait)
    {
        var doc = _calendar.Read();
        if (!doc.CalendarMode || _config.WizardPending) throw new InvalidOperationException();
        var plans = new List<PlanChoice>();
        var images = new List<ProgramApproval>();
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        int unavailable = 0;
        foreach (var (scope, slot) in TimedPlans(doc))
        {
            if (slot.Time == null) continue;
            wait.ThrowIfCancellationRequested();
            try
            {
                if (slot.Id.Length > 128 || slot.Id.Any(char.IsControl) || plans.Count >= 256 || LocalCalendar.Rule(doc, scope)!.Count(s => s.Id == slot.Id) != 1)
                    throw new InvalidDataException();
                var queues = _calendar.InspectScheduledQueues(doc, slot);
                var paths = queues.SelectMany(q => q.Paths).Distinct(StringComparer.Ordinal).Where(p => !indices.ContainsKey(p)).ToArray();
                if (paths.Length + images.Count > 256) throw new InvalidDataException();
                var extra = new List<ProgramApproval>();
                foreach (var path in paths)
                {
                    wait.ThrowIfCancellationRequested();
                    var image = Workspace.InspectProgram(path);
                    if (image.Path != path) throw new InvalidDataException();
                    extra.Add(image);
                }
                foreach (var queue in queues)
                {
                    if (targets.TryGetValue(queue.Channel, out var digest) && digest != queue.TargetDigest) throw new InvalidDataException();
                    targets[queue.Channel] = queue.TargetDigest;
                }
                foreach (var image in extra) { indices.Add(image.Path, images.Count); images.Add(image); }
                plans.Add(new(scope, slot.Id, slot.Time, queues.Select(q => new PlanQueueChoice(q.Channel, q.Label,
                    q.Tasks, q.Paths.Select(p => indices[p]).ToArray())).ToArray()));
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or
                ArgumentException or InvalidDataException or JsonException) { unavailable++; }
        }
        var offer = new PlanApprovalOffer(Guid.NewGuid(), plans.ToArray(), images.ToArray(), unavailable);
        var payload = PlanPayload(offer);
        var basis = new PlanManifest(1, offer.Ticket, _workspace.Root, AppContext.BaseDirectory, _config.Version, doc.Revision,
            PlanDigest(doc), offer.Plans, offer.Programs, targets);
        if (basis.CalendarDigest != PlanDigest(_calendar.Read())) throw new InvalidDataException();
        _pendingPlans = new(offer, basis, peer, started, _clock.GetTimestamp());
        return new(id, Position, ObjectId: payload);
    }

    private PlanManifest SelectPlans(Command c, int peer, long started, CancellationToken wait)
    {
        var pending = _pendingPlans;
        if (pending == null || pending.Peer != peer || pending.Started != started || pending.Offer.Ticket != c.Instance)
            throw new InvalidOperationException();
        _pendingPlans = null;
        var basis = pending.Basis;
        if (basis.Version != c.Version || basis.Revision != c.Revision ||
            _clock.GetElapsedTime(pending.Issued) >= TimeSpan.FromMinutes(3)) throw new InvalidOperationException();
        var pick = JsonSerializer.Deserialize<PlanApprovalSelection>(c.Name!) ?? throw new InvalidDataException();
        if (!pick.Matches(pending.Offer)) throw new InvalidDataException();
        var programs = pick.Programs.Order().ToArray();
        var plans = pick.Plans.Order().Select(index => basis.Plans[index] with
        {
            Queues = basis.Plans[index].Queues.Select(q => q with
            { Programs = q.Programs.Select(i => Array.IndexOf(programs, i)).ToArray() }).ToArray()
        }).ToArray();
        var grant = basis with
        {
            Plans = plans, Programs = programs.Select(i => basis.Programs[i]).ToArray(),
            Targets = pick.Channels.ToDictionary(channel => channel, channel => basis.Targets[channel], StringComparer.Ordinal)
        };
        VerifyPlans(grant, _calendar.Read());
        foreach (var image in grant.Programs)
        {
            wait.ThrowIfCancellationRequested();
            if (Workspace.InspectProgram(image.Path) != image) throw new InvalidDataException();
        }
        if (grant.CalendarDigest != PlanDigest(_calendar.Read()) || _clock.GetElapsedTime(pending.Issued) >= TimeSpan.FromMinutes(3))
            throw new InvalidDataException();
        return grant;
    }

    private void VerifyPlans(PlanManifest grant, CalendarDocument doc)
    {
        if (grant.Schema != 1 || grant.Id == Guid.Empty || grant.Root != _workspace.Root || grant.Install != AppContext.BaseDirectory ||
            !doc.CalendarMode || _config.WizardPending || grant.Version != _config.Version || grant.Revision != doc.Revision ||
            grant.CalendarDigest != PlanDigest(doc) || grant.Plans.Length is < 1 or > 256 || grant.Programs.Length is < 1 or > 256 ||
            grant.Plans.Select(p => (p.Scope, p.Slot)).Distinct().Count() != grant.Plans.Length) throw new InvalidDataException();
        var channels = new HashSet<string>(StringComparer.Ordinal);
        var used = new HashSet<int>();
        foreach (var plan in grant.Plans)
        {
            var slot = LocalCalendar.Rule(doc, plan.Scope)!.Single(s => s.Id == plan.Slot);
            var actual = _calendar.InspectScheduledQueues(doc, slot);
            if (plan.Time != slot.Time || actual.Length != plan.Queues.Length) throw new InvalidDataException();
            foreach (var (row, queue) in actual.Zip(plan.Queues))
            {
                if (row.Channel != queue.Channel || row.Label != queue.Label || grant.Targets[row.Channel] != row.TargetDigest ||
                    !row.Tasks.SequenceEqual(queue.Tasks) || !row.Paths.SequenceEqual(queue.Programs.Select(i => grant.Programs[i].Path)))
                    throw new InvalidDataException();
                channels.Add(row.Channel);
                used.UnionWith(queue.Programs);
            }
        }
        if (!channels.SetEquals(grant.Targets.Keys) || used.Count != grant.Programs.Length) throw new InvalidDataException();
    }
}
