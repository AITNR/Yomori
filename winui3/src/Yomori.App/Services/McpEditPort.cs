using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.UseCases.Editing;

namespace Yomori.Services;

internal delegate bool McpCommit(Action apply, Action rollback, bool channelsChanged = false);
internal delegate bool McpRemove(RdpChannel channel, out int count);

// UI-owner thread only. Handler sees projected settings, not AppConfig or an arbitrary write callback.
internal sealed class McpEditPort(Func<AppConfig> config,
    Func<bool> canEdit, McpCommit commit, Action<bool> display, Action appearance,
    Func<bool> removalBusy, McpRemove remove)
{
    internal bool CanEdit => canEdit();
    internal string ClientMode => config().Rdp.ClientMode;
    // Preserve identity for owner-thread validation; never expose the mutable list itself.
    internal IReadOnlyList<RdpChannel> Channels => config().Rdp.Channels.ToArray();
    internal bool RemovalBusy => removalBusy();
    internal bool Remove(RdpChannel channel, out int count) => remove(channel, out count);
    internal (bool Enabled, int Port, bool Video, int Fps) Listener
    {
        get
        {
            var c = config();
            return (c.McpEnabled, c.McpPort, c.McpWindowVideoEnabled, c.McpWindowVideoFps);
        }
    }
    internal McpConfiguration.Options Options => McpConfiguration.Options.Capture(config());
    internal McpConfiguration.Appearance Appearance => McpConfiguration.Appearance.Capture(config());
    internal McpConfiguration.Layout Layout => McpConfiguration.Layout.Capture(config().Window);
    internal McpConfiguration.Notifications Notifications => McpConfiguration.Notifications.Capture(config().Rdp);

    internal bool Save(McpConfiguration.Options before, McpConfiguration.Options after)
    {
        var target = config();
        return commit(() => after.ApplyTo(target), () => before.ApplyTo(target));
    }
    internal bool Save(McpConfiguration.Appearance before, McpConfiguration.Appearance after)
    {
        var target = config();
        return commit(() => after.ApplyTo(target), () => before.ApplyTo(target));
    }
    internal bool Save(McpConfiguration.Layout before, McpConfiguration.Layout after)
    {
        var target = config().Window;
        return commit(() => after.ApplyTo(target), () => before.ApplyTo(target));
    }
    internal bool Save(McpConfiguration.Notifications before, McpConfiguration.Notifications after)
    {
        var target = config().Rdp;
        return commit(() => after.ApplyTo(target), () => before.ApplyTo(target));
    }
    internal bool Add(RdpChannel channel)
    {
        var list = config().Rdp.Channels;
        return commit(() => list.Add(channel), () => list.Remove(channel), channelsChanged: true);
    }
    internal bool Save(RdpChannel channel, McpConfiguration.Channel before, McpConfiguration.Channel after) =>
        commit(() => after.ApplyTo(channel), () => before.ApplyTo(channel), channelsChanged: true);
    internal void RefreshDisplay(bool changed) => display(changed);
    internal void RefreshAppearance() => appearance();
}

internal sealed class McpScriptPort(Func<AppConfig> config, Func<string?> blocker,
    McpCommit commit)
{
    internal string? Blocker => blocker();
    internal bool Mirror => config().PreferMirrorChyanForScripts;
    internal UpdateNetworkSettings Network => UpdateNetworkSettings.FromConfig(config());
    internal Dictionary<string, List<string>>? Entries
    {
        get
        {
            var source = config().LocalScriptEntries;
            return source?.ToDictionary(pair => pair.Key, pair => new List<string>(pair.Value), source.Comparer);
        }
    }
    internal bool Register(Dictionary<string, List<string>>? before, Dictionary<string, List<string>> updated)
    {
        var target = config();
        var current = target.LocalScriptEntries;
        if ((before is null) != (current is null) || before?.Count != current?.Count ||
            (before is not null && before.Any(pair => !current!.TryGetValue(pair.Key, out var paths) ||
                !paths.SequenceEqual(pair.Value)))) return false;
        return commit(() => target.LocalScriptEntries = updated, () => target.LocalScriptEntries = current);
    }
}

internal sealed record McpCalendarAdmission(string Message, string[] Accepted, string[] Unconfirmed);

internal sealed class McpCalendarPort(Func<CalendarStore> store, Func<bool> active, Action refresh,
    Func<DateOnly, string, long, string?, CalendarExecutionScope, IReadOnlyList<int>?, CancellationToken, Task<McpCalendarAdmission>>? start = null,
    Func<CalendarDocument, CalendarSlot, DateOnly, string?, string>? preview = null, Func<bool>? writable = null, Func<string, string>? targetKey = null)
{
    internal Task<McpCalendarAdmission> Start(DateOnly day, string slot, long revision, string? channel, CalendarExecutionScope scope,
        IReadOnlyList<int>? steps, CancellationToken cancel) =>
        start?.Invoke(day, slot, revision, channel, scope, steps, cancel) ?? Task.FromResult(new McpCalendarAdmission("没有可用的编排执行宿主，未启动。", [], []));
    internal string Preview(CalendarDocument doc, CalendarSlot slot, DateOnly day, string? channel) =>
        preview?.Invoke(doc, slot, day, channel) ?? "未连接执行宿主";
    internal bool Active => active();
    internal string TargetKey(string channelId) => targetKey?.Invoke(channelId) ?? "";
    internal bool Editable => writable?.Invoke() == true;
    internal CalendarDocument Read() => store().Read();
    internal bool Save(CalendarDocument next, long revision)
    {
        if (!store().Save(next, revision)) return false;
        try { refresh(); }
        catch (Exception error) { FailureLog.Write("mcp.calendar-refresh", error); }
        return true;
    }
}
