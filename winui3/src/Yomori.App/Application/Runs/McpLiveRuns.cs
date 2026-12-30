using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Models;

namespace Yomori.UseCases.Runs;

// MCP execution controls are in-flight operations only. Never look up a configured queue by task name.
internal sealed class McpLiveRuns(Func<IReadOnlyList<RdpChannel>> channels, Func<RunEvidence?> evidence,
    Func<bool> running, Func<bool> pending, Func<string?, bool, bool> stop)
{
    internal RunEvidence? Evidence => evidence();
    internal (string? Id, string? Error) Resolve(string query) => McpChannelQuery.Resolve(channels(), query);
    internal (bool Requested, bool IsRunning) Stop(string? channel, bool scriptOnly)
    {
        var accepted = (running() || pending()) && stop(channel, scriptOnly);
        return (accepted, running());
    }
}

// A configured channel and a runtime projection have different types but the same explicit lookup order.
internal static class McpChannelQuery
{
    internal static (string? Id, string? Error) Resolve(IReadOnlyList<RdpChannel> channels, string query)
    {
        var q = query.Trim();
        var all = channels.Where(c => c is not null).ToArray();
        if (all.Length == 0) return (null, "当前未配置任何远程通道");
        var match = McpChannelQuery.Match(all, q, c => c.Id, c => c.DisplayName, c => c.User);
        return match is null ? (null, $"找不到通道「{q}」（可选：{string.Join("、", all.Select(c => c.DisplayName))}）")
            : (match.Id, null);
    }

    internal static T? Match<T>(IReadOnlyList<T> all, string query, Func<T, string> id,
        Func<T, string> name, Func<T, string> user) where T : class =>
        all.FirstOrDefault(c => string.Equals(id(c), query, StringComparison.OrdinalIgnoreCase))
        ?? all.FirstOrDefault(c => string.Equals(name(c), query, StringComparison.OrdinalIgnoreCase))
        ?? all.FirstOrDefault(c => string.Equals(user(c), query, StringComparison.OrdinalIgnoreCase));
}
