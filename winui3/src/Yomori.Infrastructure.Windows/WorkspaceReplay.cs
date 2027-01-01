using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class Workspace
{
    internal static string ReplayLeaf(string? name, string extension)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name != name.Trim() || name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ||
            System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]) *\.",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new InvalidOperationException("回放只接受 scripts 根目录中的 JSON 文件和 PNG 模板。");
        return name;
    }
    internal sealed class ReplayFiles : IDisposable
    {
        private readonly Dictionary<string, FileStream> _locks = new(StringComparer.OrdinalIgnoreCase);
        internal string Script { get; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "agent-rust", "gui", "GuiReplay.ps1"));
        internal string Profile { get; }
        internal string Digest { get; }
        internal int Count { get; }
        internal ReplayFiles(Workspace workspace, string program, string file, string mode)
        {
            if ((!workspace.AllowReplay && !workspace.AllowAgentReplay) || mode is not ("annotated" or "template" or "uia")) throw new InvalidOperationException("未授权回放或定位方式无效。");
            Profile = Path.Combine(workspace.Scripts, ReplayLeaf(file, ".json"));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            FileStream Pin(string path, int limit)
            {
                if (_locks.TryGetValue(path, out var cached)) return cached;
                CheckPath(Path.GetDirectoryName(path)!);
                CheckPath(path);
                var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                _locks.Add(path, stream);
                _ = Identity(stream);
                if (stream.Length is 0 || stream.Length > limit || (total += stream.Length) > 32 * 1024 * 1024)
                    throw new InvalidOperationException("回放文件为空或超过大小限制。");
                hash.AppendData(SHA256.HashData(stream));
                stream.Position = 0;
                return stream;
            }
            try
            {
                using var reader = new StreamReader(Pin(Profile, 512 * 1024), new UTF8Encoding(false, true), true, 4096, true);
                using var doc = JsonDocument.Parse(reader.ReadToEnd());
                static void Unique(JsonElement value)
                {
                    if (value.ValueKind == JsonValueKind.Array)
                        foreach (var element in value.EnumerateArray()) Unique(element);
                    if (value.ValueKind != JsonValueKind.Object) return;
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var property in value.EnumerateObject())
                    {
                        if (!names.Add(property.Name)) throw new InvalidOperationException("回放文件存在重复字段。");
                        Unique(property.Value);
                    }
                }
                var root = doc.RootElement;
                Unique(root);
                var process = root.GetProperty("window").GetProperty("process").GetString();
                var controls = mode == "uia";
                var steps = root.GetProperty(controls ? "actions" : "steps");
                Count = steps.GetArrayLength();
                if (root.GetProperty("version").GetInt32() != (controls ? 1 : 2) || Count is < 1 or > 100 ||
                    !(string.Equals(process, Path.GetFileName(program), StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(process, Path.GetFileNameWithoutExtension(program), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("请选择与父程序同名且版本匹配的回放配置，最多 100 步。");
                int last = 0;
                foreach (var step in steps.EnumerateArray())
                {
                    int ms = step.TryGetProperty("ms", out var delay) ? delay.GetInt32() : 0;
                    if (step.GetProperty("kind").GetString() != (controls ? "click" : mode) || ms < last || ms > 110000)
                        throw new InvalidOperationException("请核对步骤类型和时间顺序，最长 110 秒。");
                    last = ms;
                    if (controls)
                    {
                        var path = step.GetProperty("path");
                        if (step.GetProperty("button").GetString() != "left" || path.GetArrayLength() is < 2 or > 30 ||
                            path[0].GetProperty("c").GetString() != "Window")
                            throw new InvalidOperationException("仅支持从窗口开始的 UIA 左键控件路径。");
                        foreach (var node in path.EnumerateArray())
                            if (string.IsNullOrWhiteSpace(node.GetProperty("c").GetString()) ||
                                node.GetProperty("n").GetString() is null || node.GetProperty("a").GetString() is null ||
                                node.GetProperty("i").GetInt32() is < 0 or > 10000)
                                throw new InvalidOperationException("控件路径无效，请重新录制。");
                        var target = path[path.GetArrayLength() - 1];
                        if (string.IsNullOrWhiteSpace(target.GetProperty("n").GetString()) &&
                            string.IsNullOrWhiteSpace(target.GetProperty("a").GetString()))
                            throw new InvalidOperationException("目标控件缺少名称和自动化标识。");
                    }
                    else if (mode == "template")
                        Pin(Path.Combine(workspace.Scripts, ReplayLeaf(step.GetProperty("imageFile").GetString(), ".png")), 8 * 1024 * 1024);
                    else if (step.GetProperty("xRel").GetDouble() is not (>= 0 and < 1) ||
                             step.GetProperty("yRel").GetDouble() is not (>= 0 and < 1))
                        throw new InvalidOperationException("请核对标注坐标。");
                }
                var gui = Path.GetDirectoryName(Script)!;
                CheckPath(Path.GetDirectoryName(gui)!);
                foreach (var name in new[] { "GuiReplay.ps1", "GuiLocatorMath.cs", "GuiTemplateMatch.cs" })
                    Pin(Path.Combine(gui, name), 1024 * 1024);
                Digest = Convert.ToHexString(hash.GetHashAndReset());
            }
            catch (Exception ex)
            {
                Dispose();
                if (ex is InvalidOperationException && ex.Source == typeof(Workspace).Assembly.GetName().Name) throw;
                throw new InvalidOperationException("无法读取回放文件。请核对格式、模板和随包回放组件。");
            }
        }
        public void Dispose() { foreach (var f in _locks.Values) f.Dispose(); }
    }
}

public sealed partial class LocalCalendar
{
    private sealed record ReplayGrant(string Task, long Version, string Child, string Program, string File, string Mode, string Digest, int Count, ReplayScope Scope);
    private sealed record ReplayScope(string Channel, string? Generation, string? Version, string Target);
    private ReplayScope ReplayTarget(string channel)
    {
        if (channel.Length == 0 && _workspace.AllowReplay && allowLocal) return new("", null, null, "本机");
        if (channel.Length == 0 || !_workspace.AllowAgentReplay || _agents == null)
            throw new InvalidOperationException("未授权该通道回放。");
        var agent = _agents.Require(channel);
        var target = config.Target(channel, ClientModes.DirectGpu);
        var generation = agent.Check(channel);
        if (target.InputLocked || config.AgentReadiness(agent) != "ready" || !agent.CanReplay(generation))
            throw new InvalidOperationException("请确认输入未锁定，通道为独立本机会话且已连接 Rust 3.2.34 或更高版本的工作区代理。");
        return new(channel, generation, config.Version, channel + " · " + agent.FinishTarget);
    }
    private readonly HashSet<ReplayGrant> _replays = [];
    private (Guid Token, int Peer, long At, long Revision, ReplayGrant Grant)? _offer;
    private ReplayGrant DescribeReplay(TaskDefinition item, SubtaskConfig child, string channel)
    {
        var program = _workspace.ApprovedPath(_workspace.ProgramKey(item.Task.ScriptPath));
        if (program != item.Task.ScriptPath) throw new InvalidOperationException("请重新核对本机父程序。");
        using var pinned = new Workspace.ReplayFiles(_workspace, program, child.ProfilePath, child.Locator);
        return new(item.Id, item.Version, child.Id, program, child.ProfilePath, child.Locator, pinned.Digest, pinned.Count, ReplayTarget(channel));
    }
    private long _replayRequest;
    public async Task<ArgumentView> ReplayAsync(Command c, int peer, Func<Action, Task> outsideGate)
    {
        var doc = Read();
        if (doc.Revision != c.Revision || c.Channel == null) throw new InvalidOperationException("请重新选择队列和父任务。");
        var item = doc.Library.SingleOrDefault(t => t.Id == c.Target && !t.Archived && t.Task.IsScriptTask)
            ?? throw new InvalidOperationException("父任务已改变。");
        item = ResolvePaths(doc, item, c.Channel);
        var child = item.Task.Subtasks.SingleOrDefault(s => s.Id == c.Child && s.Kind == SubtaskConfig.GuiClickKind)
            ?? throw new InvalidOperationException("回放子任务已改变。");
        var request = ++_replayRequest;
        if (c.Method == "grant-replay" && c.Enabled == false)
        {
            _offer = null;
            _replays.RemoveWhere(g => g.Task == item.Id && g.Child == child.Id && g.Scope.Channel == c.Channel);
            return new("", "", false);
        }
        var scope = ReplayTarget(c.Channel);
        if (c.Channel.Length != 0 && (item.Task.WaitMode != WaitModes.DirectProcess ||
            !child.Enabled || item.Task.Subtasks.Count(s => s.Enabled) != 1))
            throw new InvalidOperationException("通道回放仅支持直接等待父程序退出且只启用一个回放子任务。");
        var pending = _offer;
        if (pending?.Peer == peer) _offer = null;
        var program = _workspace.ApprovedPath(_workspace.ProgramKey(item.Task.ScriptPath));
        if (program != item.Task.ScriptPath) throw new InvalidOperationException("请重新核对本机父程序。");
        var file = child.ProfilePath;
        var mode = child.Locator;
        Workspace.ReplayFiles? files = null;
        try
        {
            await outsideGate(() => files = new Workspace.ReplayFiles(_workspace, program, file, mode));
            if (files == null || request != _replayRequest || Revision != doc.Revision || ReplayTarget(c.Channel) != scope ||
                _workspace.ApprovedPath(_workspace.ProgramKey(program)) != program)
                throw new InvalidOperationException("回放请求或任务已改变，请重新检查。");
            var grant = new ReplayGrant(item.Id, item.Version, child.Id, program, file, mode, files.Digest, files.Count, scope);
            return ConfirmReplay(c, peer, doc.Revision, grant, pending);
        }
        finally { files?.Dispose(); }
    }
    private ArgumentView ConfirmReplay(Command c, int peer, long revision, ReplayGrant grant,
        (Guid Token, int Peer, long At, long Revision, ReplayGrant Grant)? pending)
    {
        Guid? token = null;
        if (c.Method == "preview-replay")
        {
            token = Guid.NewGuid();
            _offer = (token.Value, peer, Environment.TickCount64, revision, grant);
        }
        else
        {
            if (c.Enabled != true || pending is not { } offer || offer.Peer != peer || offer.Token != c.Instance ||
                offer.Revision != revision || Environment.TickCount64 - offer.At >= 60000 || offer.Grant != grant)
                throw new InvalidOperationException("回放文件、任务或授权已改变，请重新确认。");
            _offer = null;
            _replays.RemoveWhere(g => g.Task == grant.Task && g.Child == grant.Child && g.Scope.Channel == grant.Scope.Channel);
            _replays.Add(grant);
        }
        return new(_workspace.ProgramKey(grant.Program), $"{grant.Scope.Target} · {grant.File} · {grant.Count} 步 · {grant.Digest[..12]}", _replays.Contains(grant), token);
    }
}
