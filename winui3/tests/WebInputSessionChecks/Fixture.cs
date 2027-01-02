using System.Net;
using Yomori.Lan;
using Connection = Yomori.Lan.WebObservationSession.Connection;

// Real W4 connection, pairing store and desktop decisions. No sockets or desktop resources.
internal class Fixture : IWebInputHost, IWebInputApproval, IAsyncDisposable
{
    // The shared W4 fixture's separate input endpoint must never be used here.
    internal readonly SyntheticWindow Window = new() { InputUnknown = true };
    internal TestClock Clock => Window.Clock;
    internal WebObservationPrompt Source => Window.Prompt!;
    internal readonly WebObservationSession Observation;
    internal readonly Connection Connection;
    internal readonly WebInputSession Input;
    internal readonly LanInputApproval Desktop;
    internal WebInputTarget Target;
    internal WebInputTarget? VerifiedTarget;
    internal (WebInputTarget Target, Guid Operation)? Reservation;
    internal readonly List<(Guid Operation, bool Released)> Completed = [];
    internal readonly List<WebInputSignal> Signals = [];
    internal Func<Task<bool>>? Decision;
    internal Task<bool> Receipt = Task.FromResult(true);
    internal Action? OnInspect, OnVerify, OnVacate;
    internal int Vacated, Verified;
    internal bool FailRelease, FailVacate;
    internal CancellationToken Stopped;
    internal WebInputPrompt? Prompt;
    private ulong _sequence = 100;

    internal Fixture(bool enabled = true)
    {
        Target = new(Window.Target, "version", "host", "account", 7, Guid.NewGuid(), 12, 42, 101, 11, 102,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(1, 144, 0, 0, 320, 240, 0, 0, 320, 240));
        var endpoint = Window.Owner.Endpoint;
        Desktop = new(endpoint, Window.Pairing, Clock);
        Input = enabled ? new(this, this, Clock, enabled: true) : new(this, this, Clock);
        Observation = new(Window.Pairing, endpoint, Window, Window, Input.Lease, enabled: true, Clock);
        if (Input.Attach(Observation) != enabled || Input.Attach(Observation)) throw new Exception("attach");
        if (!Desktop.Bind(Input.StopAsync, true, true, true, verifyReleasedLocally: Input.VerifyReleasedLocallyAsync) ||
            !Local("input-enable").Accepted) throw new Exception("desktop bind");
        Connection = Bind(Window.ConnectionId);
    }

    internal Connection Bind(Guid id, string? cookie = null) => Observation.Bind(cookie ?? Window.Cookie, id,
        IPAddress.Parse("192.168.20.6"), Window.Disconnect.Token) ?? throw new Exception("bind");

    internal async Task OpenAsync(Connection? connection = null)
    {
        connection ??= Connection;
        if (await connection.RequestOfferAsync("visible", default) != "offer" ||
            !await connection.AcceptAnswerAsync("answer", default)) throw new Exception("W4");
        await Window.ReadingAsync();
    }

    internal async Task FrameAsync(uint rtp, bool acknowledge = true, Connection? connection = null)
    {
        await Window.PublishAsync(++_sequence, rtp);
        if (acknowledge) await (connection ?? Connection).AcknowledgeAsync(rtp, default);
    }

    internal LanControlPipe.InputResponse Local(string method, LanInputReview? review = null) =>
        Desktop.Handle(new(method, Input: review));
    internal LanInputStatus Status => Local("input-status").Status;
    internal Task<Guid?> Request(uint rtp, WebObservationPrompt? source = null, Connection? connection = null) =>
        Input.RequestAsync(connection ?? Connection, source ?? Source, rtp, new(WebInputMode.Key, 65, Shift: true));
    internal async Task<Guid> Approve(uint rtp)
    {
        await FrameAsync(rtp);
        var request = Request(rtp);
        if (!Local("input-approve", Status.Review).Accepted || await request is not { } operation)
            throw new Exception("W5 approval");
        return operation;
    }
    internal Task<bool> Send(Guid operation, long sequence, uint rtp, WebInputAction action) =>
        Input.SendAsync(Connection, operation, sequence, rtp, action);

    public Task<bool> ApproveAsync(WebInputPrompt prompt, CancellationToken stopped)
    {
        Stopped = stopped;
        Prompt = prompt;
        return Decision?.Invoke() ?? Desktop.ApproveAsync(prompt, stopped);
    }
    public void Complete(Guid operation, bool released)
    {
        Completed.Add((operation, released));
        Desktop.Complete(operation, released);
    }

    public object Gate { get; } = new();
    public WebInputProof? Inspect(WebObservationTarget source)
    {
        OnInspect?.Invoke();
        return source == Target.Source ? new(Target, true, true, true, true, true) : null;
    }
    public bool TryOccupy(WebInputTarget target, Guid operation)
    {
        if (!Monitor.IsEntered(Gate) || target != Target || Reservation != null) return false;
        Reservation = (target, operation);
        return true;
    }
    public bool Owns(WebInputTarget target, Guid operation) => Monitor.IsEntered(Gate) && Reservation == (target, operation);
    public void Vacate(WebInputTarget target, Guid operation)
    {
        if (!Owns(target, operation) || FailVacate) throw new IOException();
        Reservation = null;
        Vacated++;
        OnVacate?.Invoke();
    }
    public Task<bool> Submit(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal, int x, int y)
    {
        if (target != Target || !Owns(target, operation)) throw new Exception("wrong submit");
        Signals.Add(signal);
        return Receipt;
    }
    public bool ReleaseOriginal(WebInputTarget target, Guid operation, WebInputIntent intent, WebInputSignal signal, int x, int y)
    {
        if (!Owns(target, operation)) throw new Exception("wrong release");
        Signals.Add(signal);
        return !FailRelease;
    }
    public bool VerifiedReleasedLocally(WebInputTarget target, Guid operation)
    {
        Verified++;
        OnVerify?.Invoke();
        return Owns(target, operation) && target == VerifiedTarget;
    }

    public async ValueTask DisposeAsync()
    {
        Desktop.Close();
        Input.Dispose();
        await Connection.DisposeAsync();
        await Observation.DisposeAsync();
        await Window.DisposeAsync();
    }
}
