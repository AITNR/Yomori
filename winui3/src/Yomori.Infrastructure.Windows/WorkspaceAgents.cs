namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceAgents : IDisposable
{
    private readonly Dictionary<string, WorkspaceAgent> _byId = new(StringComparer.Ordinal);
    private readonly FileStream _manifest;
    public IEnumerable<WorkspaceAgent> All => _byId.Values;
    public WorkspaceAgent Require(string id) => _byId.TryGetValue(id, out var agent) ? agent :
        throw new InvalidOperationException("未启用指定的独立通道。");
    public bool AllowShots { get; }
    public bool AllowFinish { get; }
    public bool AllowRepair { get; }
    public bool AllowAutoConnect { get; }
    public WorkspaceAgents(Workspace workspace, bool allowShots = false, bool allowFinish = false, bool allowAutoConnect = false, bool allowRepair = false,
        IReadOnlyDictionary<string, string>? selectedTargets = null)
    {
        var path = Path.Combine(workspace.Root, "agent-targets.json");
        var legacy = Path.Combine(workspace.Root, "agent-target.json");
        AllowShots = allowShots;
        AllowFinish = allowFinish;
        AllowRepair = allowRepair;
        AllowAutoConnect = allowAutoConnect;
        var multiple = File.Exists(path);
        if (multiple && File.Exists(legacy)) throw new InvalidDataException("请仅保留一套通道配置。");
        var manifest = multiple ? path : legacy;
        Workspace.CheckPath(manifest);
        // Keep the selected manifest pinned like its channel keys until every listener stops.
        _manifest = File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (_manifest.Length > 65536) throw new InvalidDataException("独立通道配置过大。");
            WorkspaceAgent.Target[] targets = multiple ? Workspace.Load<WorkspaceAgent.Target[]>(path) :
                [Workspace.Load<WorkspaceAgent.Target>(legacy)];
            if (targets.Length is < 1 or > 32 || targets.Any(t => t == null) ||
                targets.Select(t => t.Channel).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length ||
                targets.Select(t => t.Session).Distinct().Count() != targets.Length ||
                targets.Select(t => t.Port).Distinct().Count() != targets.Length)
                throw new InvalidDataException("通道列表为空、数量过多，或通道名、目标会话、监听端口重复。");
            if (selectedTargets != null)
            {
                targets = targets.Where(t => selectedTargets.ContainsKey(t.Channel)).ToArray();
                if (allowShots || allowFinish || allowAutoConnect || allowRepair || targets.Length == 0 ||
                    targets.Length != selectedTargets.Count || targets.Any(t => TargetDigest(t, multiple) != selectedTargets[t.Channel]))
                    throw new InvalidDataException("所选计划的代理目标已改变。");
            }
            foreach (var target in targets) _byId.Add(target.Channel, new WorkspaceAgent(workspace, target, multiple));
        }
        catch { Dispose(); throw; }
    }
    public void Dispose()
    {
        foreach (var agent in All) agent.Dispose();
        _byId.Clear();
        _manifest.Dispose();
    }
}
