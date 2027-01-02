using System.Text.Json;
using Yomori.Contracts;
using Yomori.Services;

// No references to the real Windows credential provider, local processes or workspace data.
namespace Yomori.Services
{
    internal static class RdpCredentialStore
    {
        internal static readonly List<(string Target, string? Value)> Calls = [];
        internal static readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);
        internal static bool Fail, Throw;
        internal static bool WriteSecret(string target, string user, string value)
        {
            if (Throw) throw new InvalidOperationException(value);
            if (Fail || user != "mirrorchyan-cdk") return false;
            Calls.Add((target, value));
            Values[target] = value;
            return true;
        }
        internal static bool DeleteSecret(string target)
        {
            Calls.Add((target, null));
            Values.Remove(target);
            return true;
        }
    }
}

namespace Yomori.Host
{
    internal sealed class Process : IDisposable
    {
        internal static DateTime Created = DateTime.UtcNow;
        internal static string Image = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Yomori.exe"));
        internal static bool Exited;
        internal static Process GetProcessById(int _) => new();
        internal Process MainModule => this;
        internal string FileName => Image;
        internal bool HasExited => Exited;
        internal DateTime StartTime => Created;
        public void Dispose() { }
    }

    internal sealed partial class HostState
    {
        private sealed class Clock : TimeProvider
        {
            public override long TimestampFrequency => 1000;
            public long Milliseconds;
            public override long GetTimestamp() => Milliseconds;
        }
        private sealed class Configuration : IDisposable
        {
            public string Version = "v1";
            public long Revision = 7;
            public bool Busy, Changed;
            public string Root = Path.Combine("test", Guid.NewGuid().ToString("N"));
            public IDisposable PinCurrent() => Changed ? throw new IOException() : this;
            public void Dispose() { }
        }
        private readonly Clock _clock = new();
        private readonly Configuration _config = new(), _workspace = new(), _calendar = new(), _packages = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Guid Epoch = Guid.NewGuid();
        private bool ShuttingDown, _maintenance, _blocked;
        private Guid? _repairOperation, _inputOperation, _active;
        private Cursor Position => new(Epoch, 0);
        private Reply Busy(Guid id) => Failure(id, "busy", "admission", "", "");
        private Reply Failure(Guid id, string code, string stage, string message, string action, bool uncertain = false) =>
            new(id, Position, new(code, stage, message, action, uncertain));

        public static async Task Main()
        {
            await new HostState().ExerciseAsync();
            await TwoWorkspacesAsync();
        }

        private static async Task TwoWorkspacesAsync()
        {
            var a = new HostState();
            var b = new HostState();
            int assertions = 0, refused = 0, writes = 0, deletes = 0;
            void Check(bool ok, string label)
            {
                if (!ok) throw new InvalidOperationException(label);
                assertions++;
            }
            static string Target(HostState host) => $"Yomori/HostWorkspaces/{Path.GetFileName(host._workspace.Root)}/MirrorChyan/CDK";
            string keyA = Target(a), keyB = Target(b);
            Check(a.Epoch != b.Epoch && keyA != keyB, "distinct identities");
            Check(a._config.Version == b._config.Version && a._calendar.Revision == b._calendar.Revision, "matched versions");
            string first = Guid.NewGuid().ToString("N"), second = Guid.NewGuid().ToString("N"),
                replacement = Guid.NewGuid().ToString("N"), restored = Guid.NewGuid().ToString("N");
            string[] markers = [first, second, replacement, restored];
            bool Redacted(string text) => !markers.Any(text.Contains);
            RdpCredentialStore.Calls.Clear();
            void State(string? expectedA, string? expectedB)
            {
                var values = RdpCredentialStore.Values;
                Check(values.GetValueOrDefault(keyA) == expectedA, "workspace A state");
                Check(values.GetValueOrDefault(keyB) == expectedB, "workspace B state");
                Check(values.Count == (expectedA == null ? 0 : 1) + (expectedB == null ? 0 : 1), "unexpected target");
            }
            async Task<Reply> Send(HostState host, Command cmd, string? code = null, Guid? epoch = null)
            {
                var request = new Request(Guid.NewGuid(), epoch ?? host.Epoch, cmd);
                Check(IsMirrorRequest(cmd) && Redacted(request.ToString()), "dispatch and formatted request");
                var wire = JsonSerializer.Deserialize<Request>(JsonSerializer.SerializeToUtf8Bytes(request))!;
                var before = RdpCredentialStore.Calls.Count;
                // Same peer, creation time, revision and version on both sides. Only workspace state differs.
                var reply = await host.MirrorCredentialAsync(wire, 8, default);
                Check(reply.Id == request.Id && reply.Position.Epoch == host.Epoch && reply.Error?.Code == code, "unexpected reply");
                Check(reply.Snapshot == null && reply.Changes == null && Redacted(JsonSerializer.Serialize(reply)), "reply redaction");
                bool applied = code == null && cmd.Method == "mirror-credential";
                Check(RdpCredentialStore.Calls.Count == before + (applied ? 1 : 0), "unexpected store access");
                if (applied)
                {
                    Check(RdpCredentialStore.Calls[^1] == (Target(host), cmd.MirrorCredential), "wrong target or value");
                    if (cmd.Enabled == true) writes++; else deletes++;
                }
                if (code != null) refused++;
                return reply;
            }
            async Task<Command> Ticket(HostState host, string? value)
            {
                var prompt = new Command("mirror-credential-prompt", Revision: host._calendar.Revision, Version: host._config.Version);
                var response = await Send(host, prompt);
                Check(Guid.TryParseExact(response.ObjectId, "N", out var ticket) && ticket != Guid.Empty, "invalid ticket");
                return prompt with { Method = "mirror-credential", Instance = ticket, Enabled = value != null, MirrorCredential = value };
            }
            State(null, null);
            var saveA = await Ticket(a, first);
            var saveB = await Ticket(b, second);
            Check(saveA.Instance != saveB.Instance, "shared prompt");
            await Send(b, saveA, "resync", a.Epoch);
            await Send(a, saveB, "resync", b.Epoch);
            await Send(b, saveA, "stale");
            await Send(a, saveB, "stale");
            State(null, null);
            await Send(a, saveA);
            State(first, null);
            await Send(b, saveB);
            State(first, second);
            await Send(a, saveA, "stale");
            await Send(b, saveB, "stale");
            State(first, second);
            var clearA = await Ticket(a, null);
            var changeB = await Ticket(b, replacement);
            await Send(b, clearA, "stale");
            await Send(a, changeB, "stale");
            State(first, second);
            await Send(b, changeB);
            State(first, replacement);
            await Send(a, clearA);
            State(null, replacement);
            var clearB = await Ticket(b, null);
            var rewriteA = await Ticket(a, restored);
            await Send(a, rewriteA);
            await Send(a, clearB, "stale");
            State(restored, replacement);
            await Send(b, clearB);
            State(restored, null);
            await Send(b, clearB, "stale");
            await Send(a, clearA, "stale");
            State(restored, null);
            await Send(a, await Ticket(a, null));
            State(null, null);
            Check(writes == 4 && deletes == 3 && refused == 11, "scenario counts");
            Console.WriteLine($"A15 two-workspace isolation passed: {assertions} assertions, {writes} saves, {deletes} clears, {refused} rejections");
            Console.WriteLine("Rejected 2 foreign epochs, 5 foreign tickets at the receiving epoch, 4 consumed tickets. Shared in-memory store is empty.");
        }

        private async Task ExerciseAsync()
        {
            int assertions = 0;
            void Check(bool passed, string label)
            {
                if (!passed) throw new InvalidOperationException(label);
                assertions++;
            }
            string marker = "fixture-" + Guid.NewGuid().ToString("N");
            var prompt = new Command("mirror-credential-prompt", Revision: _calendar.Revision, Version: _config.Version);
            async Task<Reply> Submit(Command command, string? code, int peer = 8, Guid? epoch = null, Guid? id = null)
            {
                int before = RdpCredentialStore.Calls.Count;
                var request = new Request(id ?? Guid.NewGuid(), epoch ?? Epoch, command);
                Check(IsMirrorRequest(command), "early interception");
                bool refused = false;
                try { RejectMirrorIntent(command); } catch (InvalidDataException) { refused = true; }
                Check(refused, "journal boundary");
                Check(!request.ToString().Contains(marker), "formatted request");
                var wire = JsonSerializer.Deserialize<Request>(JsonSerializer.SerializeToUtf8Bytes(request))!;
                var reply = await MirrorCredentialAsync(wire, peer, default);
                Check(reply.Id == request.Id && reply.Error?.Code == code, "reply " + code);
                Check(reply.Snapshot == null && reply.Changes == null && !JsonSerializer.Serialize(reply).Contains(marker), "reply redaction");
                Check(before == RdpCredentialStore.Calls.Count || (code == null && command.Method == "mirror-credential"), "unexpected write");
                return reply;
            }
            async Task<Command> Prepare()
            {
                var reply = await Submit(prompt, null);
                return prompt with { Method = "mirror-credential", Instance = Guid.ParseExact(reply.ObjectId!, "N"),
                    Enabled = true, MirrorCredential = marker };
            }
            var ordinary = new Command("profile", Guid.NewGuid());
            RejectMirrorIntent(ordinary);
            Check(!IsMirrorRequest(ordinary) && !JsonSerializer.Serialize(ordinary).Contains("MirrorCredential"), "ordinary command");
            foreach (var method in new[] { "profile", "manual-input", "start", "snapshot", "repair-agent", "mirror-credential-prompt" })
                await Submit(ordinary with { Method = method, MirrorCredential = marker }, "denied");
            await Submit(prompt, "denied", peer: 0);
            await Submit(prompt, "denied", id: Guid.Empty);
            await Submit(prompt, "resync", epoch: Guid.NewGuid());
            string paired = Process.Image;
            Process.Image = Path.Combine(AppContext.BaseDirectory, "Yomori.exe");
            await Submit(prompt, "denied");
            Process.Image = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "client", "Yomori.Control.exe"));
            await Submit(prompt, "denied");
            Process.Image = paired;
            Process.Exited = true;
            await Submit(prompt, "denied");
            Process.Exited = false;
            var save = await Prepare();
            await Submit(save, "resync", epoch: Guid.NewGuid());
            await Submit(save, "stale", peer: 9);
            Process.Created = Process.Created.AddSeconds(1);
            await Submit(save, "stale");
            save = await Prepare();
            _clock.Milliseconds += 60000;
            await Submit(save, "stale");
            save = await Prepare();
            var newer = await Prepare();
            await Submit(save, "stale");
            await Submit(newer with { Name = marker }, "denied");
            await Submit(newer with { Operation = Guid.NewGuid() }, "denied");
            await Submit(newer with { LiveControl = new("fixture", 1, 1, false, 0, 0) }, "denied");
            await Submit(newer with { Enabled = false }, "denied");
            foreach (var invalid in new string?[] { null, "", "  ", "line\nbreak", new string('x', 1281) })
                await Submit((await Prepare()) with { MirrorCredential = invalid }, "denied");
            save = await Prepare();
            _config.Version = "v2";
            await Submit(save, "stale");
            await Submit(save with { Version = "v2" }, "stale");
            _config.Version = "v1";
            save = await Prepare();
            _calendar.Revision++;
            await Submit(save, "stale");
            _calendar.Revision--;
            _config.Changed = true;
            await Submit(save, "storage");
            _config.Changed = false;
            ShuttingDown = true;
            await Submit(save, "closing");
            ShuttingDown = false;
            foreach (var toggle in new Action<bool>[] { x => _maintenance = x, x => _blocked = x,
                x => _active = x ? Guid.NewGuid() : null, x => _repairOperation = x ? Guid.NewGuid() : null,
                x => _inputOperation = x ? Guid.NewGuid() : null, x => _packages.Busy = x })
            {
                toggle(true);
                await Submit(save, "busy");
                toggle(false);
            }
            RdpCredentialStore.Fail = true;
            save = await Prepare();
            await Submit(save, "storage");
            await Submit(save, "stale");
            RdpCredentialStore.Fail = false;
            RdpCredentialStore.Throw = true;
            save = await Prepare();
            await Submit(save, "storage");
            await Submit(save, "stale");
            RdpCredentialStore.Throw = false;
            save = await Prepare();
            await Submit(save, null);
            await Submit(save, "stale");
            var clear = (await Prepare()) with { Enabled = false, MirrorCredential = null };
            await Submit(clear, null);
            await Submit(clear, "stale");
            string target = $"Yomori/HostWorkspaces/{Path.GetFileName(_workspace.Root)}/MirrorChyan/CDK";
            Check(RdpCredentialStore.Calls.SequenceEqual(new (string, string?)[] { (target, marker), (target, null) }), "isolated save and clear");
            Console.WriteLine($"Workspace Mirror checks passed: {assertions}");
        }
    }
}
