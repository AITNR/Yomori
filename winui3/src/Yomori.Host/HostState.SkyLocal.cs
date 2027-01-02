using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    // One short-lived local selection, separate from MCP and all live-control grants.
    private sealed class LocalSkyRound(Command list, int peer, GraphicsSession surface, WorkspaceAgent agent,
        string generation, long adapter)
    {
        internal readonly Command List = list;
        internal readonly int Peer = peer;
        internal readonly GraphicsSession Surface = surface;
        internal readonly WorkspaceAgent Agent = agent;
        internal readonly string Generation = generation;
        internal readonly long Adapter = adapter;
        internal readonly long Started = Environment.TickCount64;
        internal WorkspaceAgent.LocalSelection[] Rows = [];
        internal WorkspaceAgent.LocalSelection? Selected;
        internal Guid Ticket;
        internal int Confirmed, Total;
        internal CancellationTokenSource? Active;
        internal Guid? Operation;
    }
    private LocalSkyRound? _localSky;

    private void CloseLocalSky(LocalSkyRound round)
    {
        if (!ReferenceEquals(_localSky, round)) return;
        _localSky = null;
        round.Active?.Cancel();
    }
    private void ExpireLocalSky()
    {
        if (_localSky is { } round && !LocalSkyCurrent(round)) CloseLocalSky(round);
    }
    private bool LocalSkyCurrent(LocalSkyRound round)
    {
        var c = round.List;
        var session = round.Surface;
        if (!ReferenceEquals(_localSky, round) || Environment.TickCount64 - round.Started is < 0 or >= 27000 ||
            round.Active?.IsCancellationRequested == true || round.Selected is { Current: false } || !SkyReady || !_allowGraphics ||
            !_config.SkyPreferences.Enabled || _inputOperation != round.Operation || _skyReview != null || _navigationStop != null ||
            _connectionRequest != null || _packages.Busy || _owner.ActiveBatch != null || WebInputFrozen || _webInput?.Occupied == true ||
            c.Version != _config.Version || c.Revision != _calendar.Revision || session.Target.Version != c.Version ||
            session.Target.Mode != "direct_gpu" || session.Target.Channel != c.Channel || !SkyEditor(round.Peer) ||
            !ManualInput.Focused(c.ViewerWindow ?? 0, round.Peer) || _viewers.GetValueOrDefault(c.Instance) != round.Peer ||
            _surfaces.GetValueOrDefault(c.Instance) != session || !InputSurfaceReady(session, c.Lease, c.Binding) ||
            !_gpu.TryGetValue(session.Target.Channel, out var gpu) || gpu.ActiveAdapter != round.Adapter ||
            !gpu.OwnsGeneration(round.Generation) || _agent?.All.SingleOrDefault(a => a.Channel == c.Channel) != round.Agent ||
            !round.Agent.SeparateSession || round.Agent.InspectionGeneration(session.Target) != round.Generation ||
            _config.AgentReadiness(round.Agent) != "ready" || round.Total != 0 && (!AllowInput || !_config.SkyPreferences.Control)) return false;
        try { return _config.Target(c.Channel, "direct_gpu") == session.Target; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    private async Task<Reply> LocalSkyAsync(Guid id, Command c, int peer, CancellationToken wait)
    {
        Reply Denied() => Failure(id, "stale", "sky", "本机窗口、画面或授权已变化。", "请检查直传画面、通道代理和输入锁，刷新窗口后重新预览。");
        if (!SkyLocalRequest.Valid(c) || !SkyEditor(peer)) return Denied();
        var code = Guid.ParseExact(c.Name!, "N");
        var round = _localSky;
        if (c.Scope == "cancel")
        {
            // Allow revocation *after* focus loss, scoped to the original peer and viewer only.
            if (round != null && round.Peer == peer && SkyLocalRequest.SameViewer(round.List, c)) CloseLocalSky(round);
            return new(id, Position);
        }
        if (c.Scope == "list")
        {
            if (!_surfaces.TryGetValue(c.Instance, out var surface) || !_gpu.TryGetValue(c.Channel!, out var gpu) ||
                gpu.ActiveAdapter == 0 || _agent?.All.SingleOrDefault(a => a.Channel == c.Channel) is not { } agent ||
                agent.InspectionGeneration(surface.Target) is not string generation || round?.Active != null ||
                !ManualInput.Focused(c.ViewerWindow ?? 0, peer) || _viewers.GetValueOrDefault(c.Instance) != peer ||
                !InputSurfaceReady(surface, c.Lease, c.Binding)) return Denied();
            if (round != null) CloseLocalSky(round);
            round = _localSky = new(c, peer, surface, agent, generation, gpu.ActiveAdapter);
        }
        if (round == null || round.Peer != peer || !SkyLocalRequest.SameViewer(round.List, c) || round.Active != null) return Denied();
        if (!LocalSkyCurrent(round) || !_inspecting.Add(c.Instance)) { CloseLocalSky(round); return Denied(); }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(wait);
        stop.CancelAfter(TimeSpan.FromSeconds(7));
        round.Active = stop;
        var token = stop.Token;
        bool keep = false;
        int initialStep = round.Confirmed;
        Entry? entry = null;
        bool step = SkyLocalRequest.IsStep(c.Scope);
        WorkspaceAgent.LocalSelection? selected = null;
        try
        {
            _config.CheckCurrent();
            if (step)
            {
                selected = round.Selected;
                if (!AllowInput || !_config.SkyPreferences.Control || selected is not { Verified: true, Current: true } ||
                    !SkyLocalRequest.MayAdvance(round.Ticket, Guid.ParseExact(c.Target!, "N"), round.Confirmed, round.Total, c.Scope) ||
                    _entries.ContainsKey(c.Operation) || _webInputOperations.Contains(c.Operation)) return Denied();
                round.Ticket = Guid.Empty;
                if (round.Confirmed == 0) round.Total = c.Scope == "one" ? 1 : 5;
                var pending = new Entry(new Command("sky-probe", c.Operation, Channel: c.Channel, Instance: c.Instance), "pending");
                Save(pending);
                entry = pending;
                _inputOperation = round.Operation = c.Operation;
            }
            else if (c.Scope == "preview")
            {
                if (round.Total != 0) return Denied();
                round.Ticket = Guid.Empty;
                selected = round.Rows.SingleOrDefault(row => row.Window.Id.ToString("N") == c.Target);
                if (selected is not { Current: true }) return Denied();
                round.Selected = selected;
            }
            bool checkProbe = AllowInput && _config.SkyPreferences.Control;
            byte[]? png = null;
            bool partial = false;
            WorkspaceAgent.LocalSelection[] rows = [];
            async Task<string> Authorize(Func<Task<string>> write)
            {
                Task<string> delivery;
                await _gate.WaitAsync(token);
                try
                {
                    using var pin = _config.PinCurrent();
                    if (!LocalSkyCurrent(round) || round.Operation != c.Operation || !AllowInput || !_config.SkyPreferences.Control)
                        throw new OperationCanceledException();
                    delivery = write();
                }
                finally { _gate.Release(); }
                return await delivery.WaitAsync(TimeSpan.FromSeconds(2));
            }
            _gate.Release();
            try
            {
                if (step)
                    png = await round.Agent.LocalStepAsync(selected!, round.Confirmed, round.Generation, round.Adapter,
                        round.Surface, c.Lease, c.ViewerWindow!.Value, peer, Authorize, token);
                else if (selected != null)
                    png = await round.Agent.LocalPreviewAsync(selected, round.Generation, round.Adapter, round.Surface.Target, checkProbe, token);
                else (rows, partial) = await round.Agent.LocalWindowsAsync(round.Generation, token);
            }
            finally { await _gate.WaitAsync(); }
            if (step) round.Confirmed++;
            if (!LocalSkyCurrent(round)) return Denied();
            _config.CheckCurrent();
            if (selected == null) round.Rows = rows;
            else if (selected.Verified && AllowInput && _config.SkyPreferences.Control && (!step || round.Confirmed < round.Total))
                round.Ticket = Guid.NewGuid();
            keep = !step || round.Ticket != Guid.Empty;
            var result = new SkyLocalResult(code, rows.Where(row => row.Current).Select(row => row.Window).ToArray(), partial,
                round.Ticket, round.Confirmed, selected?.Events ?? 0);
            return new(id, Position, ImageChunk: png, SkyLocal: result);
        }
        catch (Exception error)
        {
            Yomori.Services.FailureLog.Write("sky.local-window", code: error.HResult, localOnly: true);
            return entry != null && selected?.Pending == true
                ? Failure(id, "uncertain", "input-recovery", "测试输入或释放未确认。", "请核对原副会话，禁止补投。", true) : Denied();
        }
        finally
        {
            round.Active = null;
            _inspecting.Remove(c.Instance);
            if (entry != null)
            {
                bool uncertain = selected!.Pending;
                if (_inputOperation == c.Operation) _inputOperation = null;
                round.Operation = null;
                try
                {
                    Save(entry with { State = uncertain ? "uncertain" : round.Confirmed > initialStep ? "queued" : "rejected" });
                    Changed("sky-probe", c.Operation.ToString("N"));
                }
                catch { CloseLocalSky(round); Block(); throw; }
                if (uncertain) Block();
            }
            if (!keep) CloseLocalSky(round);
        }
    }
}
