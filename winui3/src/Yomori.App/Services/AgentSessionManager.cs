using System;
using System.Collections.Generic;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// Compatibility entry point for channel sessions. The single per-manager registry owns
/// all endpoint bindings, leases, replacements and close fences; the gateway factory
/// creates real listeners only inside that registry's existing transaction.
/// </summary>
public sealed class AgentSessionManager : IDisposable
{
    private readonly ChannelSessionRegistry _registry;

    public AgentSessionManager(Action<string> log) => _registry = new ChannelSessionRegistry(log);

    internal event Action<string?>? TimelineArtifactsChanged
    {
        add => _registry.TimelineArtifactsChanged += value;
        remove => _registry.TimelineArtifactsChanged -= value;
    }

    internal static string EndpointKey(string host, string slug, int port) =>
        ChannelSessionRegistry.EndpointKey(host, slug, port);

    public void StartListeners(IEnumerable<RdpChannel> channels) => _registry.StartListeners(channels);
    internal AgentSessionGateway? FindExisting(RdpChannel channel) => _registry.FindExisting(channel);
    public AgentSessionGateway? GetOrCreate(RdpChannel channel, bool waitForClose = true) =>
        _registry.GetOrCreate(channel, waitForClose);

    internal AgentSessionLease? TryAcquireLease(RdpChannel channel, AgentSessionGateway expectedGateway) =>
        _registry.TryAcquireLease(channel, expectedGateway);

    internal void ReconcileBindings(IEnumerable<RdpChannel> configured, RdpChannel settingsChannel) =>
        _registry.ReconcileBindings(configured, settingsChannel);

    internal bool UnbindChannel(string? channelId, string? expectedKey = null) =>
        _registry.UnbindChannel(channelId, expectedKey);

    public bool RefreshKey(RdpChannel channel, string password) => _registry.RefreshKey(channel, password);
    public bool IsOnline(RdpChannel channel) => _registry.IsOnline(channel);
    internal bool IsBusyForDailyPlan(RdpChannel channel) => _registry.IsBusyForDailyPlan(channel);
    public string LastPhaseOf(string? user) => _registry.LastPhaseOf(user);
    public AgentSessionServer? TryGetServer(RdpChannel? channel) => _registry.TryGetServer(channel);
    public void Dispose() => _registry.Dispose();
}
