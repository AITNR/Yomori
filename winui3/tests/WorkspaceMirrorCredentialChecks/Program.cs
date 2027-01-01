using System.Text.Json;
using Yomori.Contracts;
using Yomori.Services;

// No references to the real Windows credential provider, local processes or workspace data.
namespace Yomori.Services
{
    internal static class RdpCredentialStore
    {
        internal static readonly List<(string Target, string? Value)> Calls = [];
        internal static bool Fail, Throw;
        internal static bool WriteSecret(string target, string user, string value)
        {
            if (Throw) throw new InvalidOperationException(value);
            if (Fail || user != "mirrorchyan-cdk") return false;
            Calls.Add((target, value));
            return true;
        }
        internal static bool DeleteSecret(string target)
        {
            Calls.Add((target, null));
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

        public static async Task Main() => await new HostState().ExerciseAsync();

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
