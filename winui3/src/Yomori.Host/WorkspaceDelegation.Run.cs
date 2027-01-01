namespace Yomori.Host;

internal sealed partial class WorkspaceDelegation
{
    private const string Pending = "pending_local_preview";

    // Only the original local viewer can see a preview or take an instruction. Keep
    // properties internal so neither JSON serialization nor diagnostics reveal the draft.
    internal sealed class Instruction(Guid operation, Guid request, string text, string strategy)
    {
        internal Guid Operation { get; } = operation;
        internal Guid Request { get; } = request;
        internal string Text { get; } = text;
        internal string Strategy { get; } = strategy;
        public override string ToString() => "Workspace delegation instruction";
    }

    private sealed class Run(Guid caller, Request start, Target target, long now)
    {
        internal Guid Caller { get; } = caller;
        internal Guid Operation { get; } = Guid.NewGuid();
        internal Guid StartRequest { get; } = start.Key;
        internal byte[] Fingerprint { get; } = start.Fingerprint();
        private volatile Target? _target = target;
        internal Target? Target => _target;
        internal long Started { get; } = now;
        private long _lastContact = now;
        internal long LastContact
        {
            get => Volatile.Read(ref _lastContact);
            set => Volatile.Write(ref _lastContact, value);
        }
        internal long Finished { get; private set; }
        internal bool Terminal { get; private set; }
        private volatile string _phase = Pending;
        internal string Phase => _phase;

        private readonly string _strategy = start.Strategy;
        private readonly HashSet<Guid> _used = [];
        private string? _draft = start.Text;
        private Guid _request = start.Key;
        private string _instruction = "none";
        private bool _localPause;
        private long _cursor = 1;
        private int _steps;

        internal Instruction? Preview() => Phase == Pending && _draft != null
            ? new(Operation, _request, _draft, _strategy) : null;

        internal bool Approve(string? controlMode)
        {
            if (Phase != Pending || controlMode != null && (controlMode is not ("absolute" or "relative") ||
                _strategy != "auto" && _strategy != controlMode)) return false;
            _phase = "running";
            _instruction = "queued";
            _cursor++;
            return true;
        }

        internal bool Queue(Request request)
        {
            if (Phase != "running" || _instruction is "queued" or "sending" || request.Key == StartRequest ||
                _used.Count >= 8 || !_used.Add(request.Key)) return false;
            _request = request.Key;
            _draft = request.Text;
            _instruction = "queued";
            _cursor++;
            return true;
        }

        internal Instruction? Take()
        {
            if (Phase != "running" || _instruction != "queued" || _draft == null) return null;
            var item = new Instruction(Operation, _request, _draft, _strategy);
            _draft = null;
            _instruction = "sending";
            _cursor++;
            return item;
        }

        internal bool Acknowledge(Guid request, bool sent)
        {
            if (Phase != "running" || _instruction != "sending" || _request != request) return false;
            _instruction = sent ? "sent" : "unknown";
            _cursor++;
            return true;
        }

        internal bool ReportSteps(int steps)
        {
            if (Phase != "running" || steps <= _steps || steps > 60) return false;
            _steps = steps;
            _cursor++;
            return true;
        }

        private void DropDraft()
        {
            _draft = null;
            if (_instruction == "queued") _instruction = "discarded";
            else if (_instruction == "sending") _instruction = "unknown";
        }

        internal bool Pause(bool local)
        {
            if (Phase != "running" && !(local && Phase == "paused" && !_localPause)) return false;
            DropDraft();
            _phase = "paused";
            _localPause = local;
            _cursor++;
            return true;
        }

        internal bool Resume(bool local)
        {
            if (Phase != "paused" || _localPause && !local) return false;
            _phase = "running";
            _localPause = false;
            _cursor++;
            return true;
        }

        internal void Finish(string phase, long now)
        {
            DropDraft();
            _target = null;
            _used.Clear();
            _phase = phase;
            Terminal = true;
            Finished = now;
            _cursor++;
        }

        internal object Snapshot() => new
        {
            operation = Operation.ToString("N"), cursor = _cursor, phase = Phase, terminal = Terminal, steps = _steps,
            instruction = _instruction, instructionId = _instruction == "none" ? "" : _request.ToString("N"),
            serviceConfirmed = false, effectVerified = false,
            evidence = Phase == "uncertain" ? "unknown" : _steps > 0 ? "released_and_new_frame" : "none",
            needsHuman = Terminal || Phase is Pending or "paused"
        };
    }
}
